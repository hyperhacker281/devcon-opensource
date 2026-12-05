package org.selfhosted.devcon.screen

import android.content.Context
import android.util.Log
import android.view.KeyEvent
import io.github.muntashirakon.adb.AdbStream
import java.io.ByteArrayOutputStream
import java.io.DataOutputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import kotlin.random.Random

/**
 * One run of the bundled scrcpy-server (v3.x) started as the shell user via our adb connection,
 * tunnel_forward=true, video (H.264) + control sockets reached through adb `localabstract:` streams.
 */
class ScrcpySession(
    private val ctx: Context,
    private val maxSize: Int,
    private val bitrate: Int,
    private val fps: Int,
    private val sink: Sink,
    /** Package to launch on a NEW virtual display (scrcpy new_display + START_APP); null = mirror the main display. */
    val app: String? = null,
    /** Ask the encoder for low latency (MediaFormat KEY_LATENCY / KEY_PRIORITY). Off = fallback for encoders that refuse it. */
    val lowLatency: Boolean = true,
) {
    interface Sink {
        fun onConfig(codec: String, width: Int, height: Int)
        /** flags: 1 = key frame, 2 = codec config. */
        fun onVideo(ptsUs: Long, flags: Int, data: ByteArray, len: Int)
        fun onClipboard(text: String)
        fun onClosed(reason: String)
        /** The server reported a fatal problem (e.g. the app could not be started on the virtual display). */
        fun onError(message: String, code: String) {}
    }

    companion object {
        private const val TAG = "DevCon/Scrcpy"
        const val REMOTE_JAR = "/data/local/tmp/devcon-scrcpy-server.jar"
        /** Low-latency encoder hints (scrcpy CodecOption syntax key[:type]=value; keys are MediaFormat KEY_LATENCY,
         *  KEY_PRIORITY (0 = realtime) and KEY_I_FRAME_INTERVAL in seconds, overriding scrcpy's default of 10 s). */
        const val LOW_LATENCY_OPTIONS = "latency:int=1,priority:int=0,i-frame-interval:int=3"
        private const val PTS_CONFIG = 1L shl 63
        private const val PTS_KEY = 1L shl 62

        fun version(ctx: Context): String = ctx.assets.open("scrcpy-version.txt").use { String(it.readBytes()).trim() }

        /** Pushes the bundled scrcpy-server jar to /data/local/tmp (shell-readable). Each session gets its own copy
         *  (the server unlinks its jar), so concurrent sessions never race on one file. */
        fun prepare(ctx: Context, remotePath: String = REMOTE_JAR) {
            if (!AdbManager.isConnected() && !AdbManager.connect(ctx)) throw IOException(AdbManager.lastError ?: "adb not connected")
            val jar = ctx.assets.open("scrcpy-server.jar").use { it.readBytes() }
            AdbManager.push(jar, remotePath)
        }

        // Touch/key constants (android.view.MotionEvent / KeyEvent)
        const val ACTION_DOWN = 0
        const val ACTION_UP = 1
        const val ACTION_MOVE = 2
    }

    @Volatile private var closed = false
    private var shellStream: AdbStream? = null
    private var videoStream: AdbStream? = null
    private var controlStream: AdbStream? = null
    private var controlOut: OutputStream? = null
    @Volatile var width = 0
        private set
    @Volatile var height = 0
        private set
    private var lastSps: String? = null
    /** Video packets (not codec config) received so far. */
    @Volatile var videoFrames = 0L
        private set
    /** Last ERROR/WARN line printed by the server (used for error messages). */
    @Volatile var serverError: String? = null
        private set

    fun start() {
        val scid = Random.nextInt(0x7fffffff)
        val jarPath = "/data/local/tmp/devcon-scrcpy-%08x.jar".format(scid)
        prepare(ctx, jarPath)
        val sock = "scrcpy_%08x".format(scid)
        val sb = StringBuilder()
        sb.append("CLASSPATH=$jarPath app_process / com.genymobile.scrcpy.Server ${version(ctx)} ")
        sb.append("scid=%08x log_level=info audio=false tunnel_forward=true control=true video_codec=h264 ".format(scid))
        sb.append("max_size=$maxSize video_bit_rate=$bitrate max_fps=$fps clipboard_autosync=true cleanup=true ")
        sb.append("power_off_on_close=false stay_awake=false send_device_meta=true send_frame_meta=true send_dummy_byte=true")
        if (lowLatency) sb.append(" video_codec_options=").append(LOW_LATENCY_OPTIONS)
        // App window: a new virtual display with the main display's size/density (empty value), keyboard shown on it.
        if (app != null) sb.append(" new_display= display_ime_policy=local")
        val cmd = sb.toString()
        val shell = AdbManager.open("shell:$cmd")
        shellStream = shell
        Thread({
            try {
                shell.openInputStream().bufferedReader().forEachLine { line ->
                    Log.i(TAG, "server: $line")
                    if (line.contains("ERROR") || line.contains("WARN")) serverError = line.substringAfter(": ", line).trim()
                    if (app != null && (line.contains("No app found") || line.contains("No known display id") ||
                            (line.contains("ERROR") && line.contains("start app", ignoreCase = true)))) {
                        sink.onError("Couldn't start $app in a separate window: " + line.substringAfter(": ", line).trim(), "app_failed")
                    }
                }
            } catch (_: Exception) {}
            if (!closed) close("scrcpy server stopped")
        }, "devcon-scrcpy-log").apply { isDaemon = true }.start()

        // The server listens once it is up: retry the first (video) connection until the dummy byte arrives.
        var video: AdbStream? = null
        var vin: InputStream? = null
        val deadline = System.currentTimeMillis() + 8000
        while (System.currentTimeMillis() < deadline && !closed) {
            try {
                val s = AdbManager.open("localabstract:$sock")
                val i = s.openInputStream()
                val b = i.read()
                if (b >= 0) { video = s; vin = i; break }
                try { s.close() } catch (_: Exception) {}
            } catch (_: Exception) {}
            Thread.sleep(150)
        }
        if (video == null || vin == null) {
            val why = serverError?.let { "scrcpy server did not start: $it" } ?: "scrcpy server did not start"
            close(why); throw IOException(why)
        }
        videoStream = video
        val control = AdbManager.open("localabstract:$sock")
        controlStream = control
        controlOut = control.openOutputStream()

        // Device meta (64 bytes name) then codec meta (codec id, width, height)
        val meta = ByteArray(64)
        AdbManager.readFully(vin, meta)
        val codecMeta = ByteArray(12)
        AdbManager.readFully(vin, codecMeta)
        val codecId = be32(codecMeta, 0)
        if (codecId == 0 || codecId == 1) {
            val why = if (app != null) "Android refused the separate window (virtual display) for this app" + (serverError?.let { ": $it" } ?: "")
                else "scrcpy could not capture the screen" + (serverError?.let { ": $it" } ?: "")
            close("scrcpy: video disabled"); throw IOException(why)
        }
        width = be32(codecMeta, 4)
        height = be32(codecMeta, 8)
        sink.onConfig("avc1.640028", width, height)

        val vinF: InputStream = vin
        Thread({ videoLoop(vinF) }, "devcon-scrcpy-video").apply { isDaemon = true }.start()
        val cin = control.openInputStream()
        Thread({ controlLoop(cin) }, "devcon-scrcpy-ctl").apply { isDaemon = true }.start()
        // The virtual display exists once the codec meta has arrived: launch the app on it (START_APP targets the
        // session's display; the server waits up to 1 s for the virtual display id).
        app?.let { startApp(it) }
    }

    private fun be32(b: ByteArray, o: Int) = ((b[o].toInt() and 0xff) shl 24) or ((b[o + 1].toInt() and 0xff) shl 16) or
        ((b[o + 2].toInt() and 0xff) shl 8) or (b[o + 3].toInt() and 0xff)

    private fun videoLoop(input: InputStream) {
        val header = ByteArray(12)
        var buf = ByteArray(512 * 1024)
        try {
            while (!closed) {
                AdbManager.readFully(input, header)
                var ptsFlags = 0L
                for (i in 0 until 8) ptsFlags = (ptsFlags shl 8) or (header[i].toLong() and 0xff)
                val size = be32(header, 8)
                if (size < 0 || size > 32 * 1024 * 1024) throw IOException("bad packet size $size")
                if (buf.size < size) buf = ByteArray(size + 64 * 1024)
                AdbManager.readFully(input, buf, 0, size)
                val isConfig = (ptsFlags and PTS_CONFIG) != 0L
                val isKey = (ptsFlags and PTS_KEY) != 0L
                if (isConfig) {
                    H264.findSps(buf, size)?.let { sps ->
                        val key = "${sps.codec}/${sps.width}x${sps.height}"
                        if (key != lastSps) {
                            lastSps = key
                            width = sps.width; height = sps.height
                            sink.onConfig(sps.codec, sps.width, sps.height)
                        }
                    }
                }
                val pts = if (isConfig) 0L else ptsFlags and (PTS_KEY - 1)
                val flags = (if (isKey) 1 else 0) or (if (isConfig) 2 else 0)
                if (!isConfig) videoFrames++
                sink.onVideo(pts, flags, buf, size)
            }
        } catch (e: Exception) {
            if (!closed) Log.i(TAG, "video ended: $e")
        }
        close("video ended")
    }

    private fun controlLoop(input: InputStream) {
        try {
            val one = ByteArray(1)
            while (!closed) {
                AdbManager.readFully(input, one)
                when (one[0].toInt()) {
                    0 -> { // clipboard
                        val l = ByteArray(4); AdbManager.readFully(input, l)
                        val n = be32(l, 0)
                        if (n < 0 || n > 1 shl 20) throw IOException("bad clipboard size")
                        val t = ByteArray(n); AdbManager.readFully(input, t)
                        sink.onClipboard(String(t, Charsets.UTF_8))
                    }
                    1 -> { val s = ByteArray(8); AdbManager.readFully(input, s) } // ack clipboard
                    2 -> { // uhid output
                        val h = ByteArray(4); AdbManager.readFully(input, h)
                        val n = ((h[2].toInt() and 0xff) shl 8) or (h[3].toInt() and 0xff)
                        val d = ByteArray(n); AdbManager.readFully(input, d)
                    }
                    else -> throw IOException("unknown device message ${one[0]}")
                }
            }
        } catch (e: Exception) {
            if (!closed) Log.i(TAG, "control ended: $e")
        }
    }

    // ------------------------------------------------------------- control messages (scrcpy v3)

    private fun send(build: DataOutputStream.() -> Unit) {
        val bos = ByteArrayOutputStream(64)
        DataOutputStream(bos).build()
        val out = controlOut ?: return
        synchronized(this) {
            try { out.write(bos.toByteArray()); out.flush() } catch (e: IOException) { close("control write failed") }
        }
    }

    fun touch(action: Int, pointerId: Long, x: Int, y: Int, pressure: Float) = send {
        writeByte(2); writeByte(action); writeLong(pointerId)
        writeInt(x); writeInt(y); writeShort(width); writeShort(height)
        writeShort(if (pressure >= 1f) 0xffff else (pressure.coerceIn(0f, 1f) * 65536).toInt())
        writeInt(0) // action button
        writeInt(0) // buttons
    }

    fun scroll(x: Int, y: Int, h: Float, v: Float) = send {
        fun i16(f: Float): Int { val c = (f / 16f).coerceIn(-1f, 1f); return if (c >= 1f) 0x7fff else (c * 32768).toInt() }
        writeByte(3); writeInt(x); writeInt(y); writeShort(width); writeShort(height)
        writeShort(i16(h)); writeShort(i16(v)); writeInt(0)
    }

    fun key(action: Int, keycode: Int, repeat: Int = 0, meta: Int = 0) = send {
        writeByte(0); writeByte(action); writeInt(keycode); writeInt(repeat); writeInt(meta)
    }

    fun keyPress(keycode: Int) { key(KeyEvent.ACTION_DOWN, keycode); key(KeyEvent.ACTION_UP, keycode) }

    fun text(s: String) {
        // INJECT_TEXT max 300 bytes per message
        var rest = s
        while (rest.isNotEmpty()) {
            var n = minOf(rest.length, 100)
            if (n < rest.length && Character.isHighSurrogate(rest[n - 1])) n--
            val part = rest.substring(0, n).toByteArray(Charsets.UTF_8)
            send { writeByte(1); writeInt(part.size); write(part) }
            rest = rest.substring(n)
        }
    }

    fun backOrScreenOn() { send { writeByte(4); writeByte(0) }; send { writeByte(4); writeByte(1) } }
    fun rotate() = send { writeByte(11) }
    /** RESET_VIDEO: restarts encoding, producing new config + key frame. */
    fun resetVideo() = send { writeByte(17) }
    fun setDisplayPower(on: Boolean) = send { writeByte(10); writeBoolean(on) }
    /** START_APP (type 16): 1-byte length + UTF-8 package name ("+" prefix would force-stop it first). */
    fun startApp(pkg: String) {
        val b = pkg.toByteArray(Charsets.UTF_8)
        if (b.isEmpty() || b.size > 255) return
        send { writeByte(16); writeByte(b.size); write(b) }
    }

    fun setClipboard(text: String, paste: Boolean) {
        val b = text.toByteArray(Charsets.UTF_8)
        send { writeByte(9); writeLong(0); writeByte(if (paste) 1 else 0); writeInt(b.size); write(b) }
    }

    fun close(reason: String) {
        if (closed) return
        closed = true
        for (s in listOf(controlStream, videoStream, shellStream)) try { s?.close() } catch (_: Exception) {}
        sink.onClosed(reason)
    }

    val isClosed get() = closed
}
