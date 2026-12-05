package org.selfhosted.devcon.host

import android.util.Log
import android.view.KeyEvent
import org.selfhosted.devcon.DevConApp
import org.selfhosted.devcon.net.HttpException
import org.selfhosted.devcon.net.Response
import org.selfhosted.devcon.net.WsConn
import org.selfhosted.devcon.screen.AdbManager
import org.selfhosted.devcon.screen.ScrcpySession
import org.json.JSONObject
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean

/**
 * /v1/screen (§5): relays scrcpy video/control over the authenticated WebSocket.
 * Host → client binary: [type][payload] (0x01 config JSON, 0x02 video, 0x03 clipboard).
 * Client → host text JSON with normalised coordinates.
 * `/v1/screen` mirrors the main display: one such viewer at a time (a new one replaces the old one).
 * `/v1/screen?app=<package>` starts a separate scrcpy session on a NEW virtual display running that app; several of
 * those can run side by side (one per app; a second viewer of the same app replaces the first), at most
 * [MAX_SESSIONS] sessions in total. Each viewer's input goes to its own session (and so its own display).
 */
object ScreenRelay {
    private const val TAG = "DevCon/Screen"
    const val MAX_SESSIONS = 4
    /** Video frames allowed to wait for the network before we drop them and ask for a fresh key frame (~130 ms at 60 fps). */
    private const val MAX_QUEUED_VIDEO = 8
    private val PACKAGE = Regex("^[A-Za-z][A-Za-z0-9_]*(\\.[A-Za-z0-9_]+)+$")

    private class Viewer(val ws: WsConn, val token: String, val app: String?) {
        @Volatile var session: ScrcpySession? = null
        val queue = LinkedBlockingQueue<ByteArray>(64)
        @Volatile var waitKey = false
        @Volatile var maxSize = 1600
        @Volatile var bitrate = 8_000_000
        @Volatile var fps = 60
        @Volatile var lastKeyRequest = 0L
    }

    private val viewers = CopyOnWriteArrayList<Viewer>()

    fun open(call: Call): Response {
        val q = call.req.query
        var maxSize = q["maxSize"]?.toIntOrNull()?.coerceIn(320, 4096) ?: 1920
        var bitrate = q["bitrate"]?.toIntOrNull()?.coerceIn(250_000, 50_000_000) ?: 8_000_000
        var fps = q["fps"]?.toIntOrNull()?.coerceIn(5, 120) ?: 60
        val app = q["app"]?.trim()?.takeIf { it.isNotEmpty() }
        if (app != null && (app.length > 255 || !PACKAGE.matches(app))) throw HttpException(400, "bad_request", "Invalid app package name")
        // switches Wireless debugging on for the session (if DevCon manages it) and connects to this phone's adbd
        val ready = AdbManager.startForScreen(call.ctx, 10_000)
        // safety net: if this request never becomes a viewer, Wireless debugging still goes back off
        AdbManager.offWhenIdle(call.ctx, 60_000) { isIdle() }
        if (!ready) {
            throw HttpException(503, "unsupported", if (!DevConApp.prefs.adbPaired) "Screen control is not set up on the phone yet. On the phone: DevCon → Setup → Screen control, then Developer options → Wireless debugging → Pair device with pairing code, and type the code into DevCon." else "Screen sharing is not available: ${AdbManager.lastError ?: "Wireless debugging is not connected (the phone must be on Wi-Fi)"}")
        }
        return WsConn.upgrade(call.req) { ws ->
            // Video is many small writes: never let Nagle hold a frame back waiting for an ACK.
            try { ws.socket.tcpNoDelay = true } catch (_: Exception) {}
            val v = Viewer(ws, call.session.token, app)
            v.maxSize = maxSize; v.bitrate = bitrate; v.fps = fps
            synchronized(viewers) {
                // main mirror: single viewer; app window: one viewer per app
                viewers.filter { it.app == app }.forEach { old -> stop(old, "another viewer connected") }
                if (viewers.size >= MAX_SESSIONS) {
                    try { ws.sendText(JSONObject().put("error", "Too many screens are open on this phone (at most $MAX_SESSIONS). Close one first.").put("code", "busy").toString()) } catch (_: Exception) {}
                    ws.close(1013)
                    if (viewers.isEmpty()) AdbManager.offWhenIdle(DevConApp.instance, 5_000) { isIdle() }
                    return@upgrade
                }
                viewers.add(v)
            }
            val sender = Thread({ sendLoop(v) }, "devcon-screen-send").apply { isDaemon = true; start() }
            try {
                v.session = startSession(v, maxSize, bitrate, fps)
                while (!ws.closed) {
                    val m = ws.read() ?: break
                    if (!Auth.isAlive(v.token)) break
                    Auth.touch(v.token)
                    if (!m.text) continue
                    val o = try { JSONObject(m.string()) } catch (e: Exception) { continue }
                    if (o.optString("t") == "config") {
                        maxSize = o.optInt("maxSize", maxSize).coerceIn(320, 4096)
                        bitrate = o.optInt("bitrate", bitrate).coerceIn(250_000, 50_000_000)
                        fps = o.optInt("fps", fps).coerceIn(5, 120)
                        v.maxSize = maxSize; v.bitrate = bitrate; v.fps = fps
                        v.session?.let { s -> v.session = null; s.close("reconfigure") }
                        v.session = startSession(v, maxSize, bitrate, fps)
                        continue
                    }
                    if (o.optString("t") == "keyframe") { requestKey(v); continue }
                    v.session?.let { handleInput(it, o) }
                }
            } catch (e: Exception) {
                Log.i(TAG, "viewer ended: $e")
                try { ws.sendText(JSONObject().put("error", e.message ?: "screen error").put("code", if (app != null) "app_failed" else "unsupported").toString()) } catch (_: Exception) {}
            } finally {
                stop(v, "viewer left")
                sender.interrupt()
            }
        }
    }

    private fun startSession(v: Viewer, maxSize: Int, bitrate: Int, fps: Int, lowLatency: Boolean = true): ScrcpySession {
        lateinit var self: ScrcpySession
        val started = AtomicBoolean(false)
        val endHandled = AtomicBoolean(false)
        fun handleEnd(reason: String) {
            if (v.session !== self || !viewers.contains(v) || v.ws.closed) return
            if (!endHandled.compareAndSet(false, true)) return
            if (lowLatency && self.videoFrames == 0L) {
                // Some encoders refuse the low-latency keys: retry once without them.
                Log.i(TAG, "session ended before any frame ($reason): retrying without low-latency options")
                v.session = null
                Thread({
                    try {
                        val again = startSession(v, v.maxSize, v.bitrate, v.fps, lowLatency = false)
                        if (!viewers.contains(v) || v.ws.closed) { v.session = null; again.close("viewer left") }
                    } catch (e: Exception) {
                        try { v.ws.sendText(JSONObject().put("error", e.message ?: "screen error").put("code", if (v.app != null) "app_failed" else "unsupported").toString()) } catch (_: Exception) {}
                        v.ws.close(1011)
                    }
                }, "devcon-screen-retry").apply { isDaemon = true }.start()
                return
            }
            try { v.ws.sendText(JSONObject().put("event", "closed").put("reason", reason).toString()) } catch (_: Exception) {}
            v.ws.close(1011)
        }
        val s = ScrcpySession(DevConApp.instance, maxSize, bitrate, fps, object : ScrcpySession.Sink {
            override fun onConfig(codec: String, width: Int, height: Int) {
                val json = JSONObject().put("codec", codec).put("width", width).put("height", height).toString().toByteArray()
                enqueue(v, 0x01, json, json.size, control = true)
                v.waitKey = false
            }
            override fun onVideo(ptsUs: Long, flags: Int, data: ByteArray, len: Int) {
                val isKeyOrConfig = flags != 0
                if (v.waitKey && !isKeyOrConfig) return // drop until the next key frame after congestion
                if (!isKeyOrConfig && v.queue.size >= MAX_QUEUED_VIDEO) {
                    // Behind (slow link): drop the queued video (keep config/clipboard) and restart from a key frame.
                    dropVideo(v)
                    v.waitKey = true
                    requestKey(v)
                    return
                }
                if (v.waitKey) v.waitKey = false
                // single copy: [type][pts][flags][data] (scrcpy's read buffer is reused for the next packet)
                val frame = ByteArray(1 + 8 + 1 + len)
                frame[0] = 0x02
                for (i in 0 until 8) frame[1 + i] = (ptsUs ushr (56 - 8 * i)).toByte()
                frame[9] = flags.toByte()
                System.arraycopy(data, 0, frame, 10, len)
                if (!v.queue.offer(frame)) { dropVideo(v); v.waitKey = true; requestKey(v) }
            }
            override fun onClipboard(text: String) {
                val b = text.toByteArray(Charsets.UTF_8)
                enqueue(v, 0x03, b, b.size, control = true)
            }
            override fun onError(message: String, code: String) {
                if (v.ws.closed) return
                try { v.ws.sendText(JSONObject().put("error", message).put("code", code).toString()) } catch (_: Exception) {}
                v.ws.close(1011)
            }
            override fun onClosed(reason: String) {
                // during start() a failure is reported by the exception instead
                if (started.get()) handleEnd(reason)
            }
        }, v.app, lowLatency)
        self = s
        v.session = s   // before start(): an end right after start() is then seen by handleEnd
        s.start()
        started.set(true)
        if (s.isClosed) handleEnd("scrcpy ended")
        return s
    }

    /** Asks scrcpy for a fresh key frame (RESET_VIDEO), at most every 500 ms. */
    private fun requestKey(v: Viewer) {
        val now = System.currentTimeMillis()
        if (now - v.lastKeyRequest < 500) return
        v.lastKeyRequest = now
        v.session?.resetVideo()
    }

    private fun dropVideo(v: Viewer) {
        val it = v.queue.iterator()
        while (it.hasNext()) { val f = it.next(); if (f.isNotEmpty() && f[0].toInt() == 0x02) it.remove() }
    }

    private fun enqueue(v: Viewer, type: Int, payload: ByteArray, len: Int, control: Boolean) {
        val frame = ByteArray(len + 1)
        frame[0] = type.toByte()
        System.arraycopy(payload, 0, frame, 1, len)
        if (!v.queue.offer(frame) && control) {
            dropVideo(v); v.waitKey = true; v.queue.offer(frame)
        }
    }

    private fun sendLoop(v: Viewer) {
        try {
            while (!v.ws.closed) {
                val f = v.queue.poll(1, TimeUnit.SECONDS) ?: continue
                v.ws.sendBinary(f)
            }
        } catch (_: InterruptedException) {
        } catch (e: Exception) {
            v.ws.close(1011)
        }
    }

    private fun keycode(name: String): Int {
        var k = KeyEvent.keyCodeFromString(name)
        if (k == KeyEvent.KEYCODE_UNKNOWN && !name.startsWith("KEYCODE_")) k = KeyEvent.keyCodeFromString("KEYCODE_" + name.uppercase())
        return k
    }

    private fun handleInput(s: ScrcpySession, o: JSONObject) {
        val w = s.width
        val h = s.height
        fun px(x: Double, size: Int) = (x.coerceIn(0.0, 1.0) * (size - 1)).toInt()
        when (o.optString("t")) {
            "touch" -> {
                val action = when (o.optString("a")) {
                    "down" -> ScrcpySession.ACTION_DOWN; "up" -> ScrcpySession.ACTION_UP; else -> ScrcpySession.ACTION_MOVE
                }
                s.touch(action, o.optLong("id", 0), px(o.optDouble("x"), w), px(o.optDouble("y"), h),
                    if (action == ScrcpySession.ACTION_UP) 0f else 1f)
            }
            "scroll" -> s.scroll(px(o.optDouble("x"), w), px(o.optDouble("y"), h), o.optDouble("dx", 0.0).toFloat(), o.optDouble("dy", 0.0).toFloat())
            "key" -> {
                val k = keycode(o.optString("code"))
                if (k != KeyEvent.KEYCODE_UNKNOWN) s.key(if (o.optString("a") == "up") KeyEvent.ACTION_UP else KeyEvent.ACTION_DOWN, k)
            }
            "text" -> o.optString("s").takeIf { it.isNotEmpty() }?.let { s.text(it) }
            "back" -> s.backOrScreenOn()
            "home" -> s.keyPress(KeyEvent.KEYCODE_HOME)
            "recents" -> s.keyPress(KeyEvent.KEYCODE_APP_SWITCH)
            "power" -> s.keyPress(KeyEvent.KEYCODE_POWER)
            "wake" -> s.keyPress(KeyEvent.KEYCODE_WAKEUP)
            "rotate" -> s.rotate()
            "clipboard" -> s.setClipboard(o.optString("s"), o.optBoolean("paste"))
        }
    }

    private fun stop(v: Viewer, reason: String) {
        v.session?.let { s -> v.session = null; s.close(reason) }
        viewers.remove(v)
        v.ws.close(1000)
        // last screen session gone: Wireless debugging back off shortly (not during a session - scrcpy runs over adb)
        if (viewers.isEmpty()) AdbManager.offWhenIdle(DevConApp.instance, 5_000) { isIdle() }
    }

    /** True when no screen viewer is connected. */
    fun isIdle(): Boolean = viewers.isEmpty()

    /** Session ended (logout, unpair, disconnect): drop its viewers immediately. */
    fun endFor(token: String) { viewers.filter { it.token == token }.forEach { stop(it, "session ended") } }

    fun stopAll() { viewers.forEach { stop(it, "sharing stopped") } }
}
