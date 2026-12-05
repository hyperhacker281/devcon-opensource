package org.selfhosted.devcon.client

import android.content.ActivityNotFoundException
import android.content.ClipboardManager
import android.content.Intent
import android.net.Uri
import android.util.Log
import org.selfhosted.devcon.BuildConfig
import org.selfhosted.devcon.DevConApp
import org.selfhosted.devcon.host.Auth
import org.selfhosted.devcon.host.Capabilities
import org.selfhosted.devcon.host.HostService
import org.selfhosted.devcon.identity.Identity
import org.selfhosted.devcon.net.Http
import org.selfhosted.devcon.net.HttpException
import org.selfhosted.devcon.screen.AdbManager
import org.selfhosted.devcon.setup.SetupActivity
import org.json.JSONArray
import org.json.JSONObject
import java.lang.ref.WeakReference
import java.util.concurrent.Executors

/**
 * Page ↔ shell bridge (§6): page calls window.DevConNative.postMessage(JSON {id, method, params});
 * the shell answers with window.__devconReply(id, ok, data). Events: window "devcon" CustomEvent
 * {detail:{type, data}} and window.__devconEvent(type, data) if defined.
 */
object Bridge {
    private const val TAG = "DevCon/Bridge"
    private val pool = Executors.newCachedThreadPool { r -> Thread(r, "devcon-bridge").apply { isDaemon = true } }
    @Volatile private var activityRef: WeakReference<MainActivity>? = null

    fun attach(a: MainActivity) { activityRef = WeakReference(a) }
    fun detach(a: MainActivity) { if (activityRef?.get() === a) activityRef = null }
    private val activity: MainActivity? get() = activityRef?.get()

    fun shellInfo(): JSONObject = JSONObject()
        .put("platform", "android")
        .put("version", BuildConfig.VERSION_NAME)
        .put("deviceId", Identity.deviceId)
        .put("fingerprint", Identity.fingerprint)
        .put("name", DevConApp.prefs.deviceName)
        .put("proxy", LocalProxy.base)
        .put("proxyBase", LocalProxy.base)
        .put("secret", LocalProxy.secret)
        .put("isHost", true)
        .put("lan", org.json.JSONArray(org.selfhosted.devcon.net.Tailnet.lanV4(DevConApp.instance)))

    fun onMessage(raw: String) {
        val msg = try { JSONObject(raw) } catch (e: Exception) { return }
        val id = msg.opt("id")
        val method = msg.optString("method")
        val params = msg.optJSONObject("params") ?: JSONObject()
        pool.execute {
            try {
                dispatch(method, params, { data -> reply(id, true, data) }, { e -> reply(id, false, errorJson(e)) })
            } catch (e: Exception) {
                reply(id, false, errorJson(e))
            }
        }
    }

    private fun errorJson(e: Throwable): JSONObject = when (e) {
        is PeerError -> JSONObject().put("error", e.message).put("code", e.code).put("status", e.status)
        is HttpException -> JSONObject().put("error", e.message).put("code", e.code).put("status", e.status)
        is java.net.SocketTimeoutException -> JSONObject().put("error", "The device did not answer in time").put("code", "unreachable")
        is java.net.ConnectException, is java.net.NoRouteToHostException, is java.net.UnknownHostException ->
            JSONObject().put("error", "Device not reachable over Tailscale").put("code", "unreachable")
        else -> JSONObject().put("error", e.message ?: e.javaClass.simpleName).put("code", "error")
    }

    private fun jsLiteral(v: Any?): String {
        val s = JSONArray().put(v ?: JSONObject.NULL).toString()
        return s.substring(1, s.length - 1)
    }

    private fun reply(id: Any?, ok: Boolean, data: Any?) {
        val js = "window.__devconReply && window.__devconReply(${jsLiteral(id)}, $ok, ${jsLiteral(data)})"
        activity?.runJs(js)
    }

    fun emit(type: String, data: Any) {
        val d = jsLiteral(data)
        val t = jsLiteral(type)
        activity?.runJs("(function(){var t=$t,d=$d;try{window.dispatchEvent(new CustomEvent('devcon',{detail:{type:t,data:d}}))}catch(e){}" +
            "if(window.__devconEvent)window.__devconEvent(t,d)})()")
    }

    private fun id(p: JSONObject): String = p.optString("id").ifEmpty { p.optString("deviceId") }.ifEmpty {
        throw PeerError(400, "not_found", "id is required")
    }

    private fun dispatch(method: String, p: JSONObject, ok: (Any?) -> Unit, fail: (Throwable) -> Unit) {
        val ctx = DevConApp.instance
        when (method) {
            "shell.info", "app.info" -> ok(shellInfo())
            "app.immersive" -> {
                // full-screen screen view: hide status + navigation bars (swipe from the edge shows them briefly) and allow rotating
                val on = p.optBoolean("on")
                val a = activity ?: throw HttpException(409, "unsupported", "DevCon is not in the foreground")
                a.runOnUiThread {
                    val c = androidx.core.view.WindowCompat.getInsetsController(a.window, a.window.decorView)
                    androidx.core.view.WindowCompat.setDecorFitsSystemWindows(a.window, !on)
                    if (on) {
                        c.systemBarsBehavior = androidx.core.view.WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
                        c.hide(androidx.core.view.WindowInsetsCompat.Type.systemBars())
                        a.requestedOrientation = android.content.pm.ActivityInfo.SCREEN_ORIENTATION_FULL_USER
                    } else {
                        c.show(androidx.core.view.WindowInsetsCompat.Type.systemBars())
                        a.requestedOrientation = android.content.pm.ActivityInfo.SCREEN_ORIENTATION_UNSPECIFIED
                    }
                }
                ok(JSONObject().put("on", on))
            }

            // ---------------- peers (client) ----------------
            "peers.list" -> ok(Peers.list())
            "peers.discover" -> ok(Peers.discover(p.optString("query").ifEmpty { p.optString("q") }.ifEmpty { null }))
            "peers.pair" -> ok(Peers.pair(p.optString("address").ifEmpty { p.optString("host") },
                p.optInt("port", 0).takeIf { it > 0 }))
            "peers.pairWait" -> ok(Peers.pairWait(p.optString("address").ifEmpty { p.optString("host") },
                p.optInt("port", 0).takeIf { it > 0 }))
            "peers.pairCancel" -> ok(JSONObject().put("ok", Peers.pairCancel(p.optString("address").ifEmpty { p.optString("host") },
                p.optInt("port", 0).takeIf { it > 0 })))
            "peers.unpair" -> { memPw.remove(id(p)); Peers.unpair(id(p)); ok(JSONObject().put("ok", true)) }
            "peers.setUploadPath" -> { Peers.setUploadPath(id(p), p.optString("path")); ok(JSONObject().put("ok", true)) }
            "peers.knownHosts" -> {
                if (p.has("hosts")) {
                    val arr = p.optJSONArray("hosts") ?: JSONArray()
                    DevConApp.prefs.knownHosts = (0 until arr.length()).map { arr.optString(it) }.filter { it.isNotBlank() }.toSet()
                }
                ok(JSONArray(DevConApp.prefs.knownHosts.toList()))
            }

            // ---------------- sessions (client) ----------------
            "session.open" -> {
                val pid = id(p)
                val pw = p.optString("password")
                if (pw.isEmpty()) {
                    savedPassword(pid, fail) { password -> pool.execute { runCatching { Peers.sessionOpen(pid, password) }.fold(ok, { e -> dropIfWrong(pid, e); fail(e) }) } }
                } else {
                    val r = Peers.sessionOpen(pid, pw)
                    if (p.optBoolean("remember")) { memPw[pid] = pw; saveBiometric(pid, pw) }
                    ok(r)
                }
            }
            "session.stepup" -> {
                val pid = id(p)
                val pw = p.optString("password")
                if (pw.isEmpty()) {
                    savedPassword(pid, fail) { password -> pool.execute { runCatching { Peers.stepUp(pid, password) }.fold(ok, { e -> dropIfWrong(pid, e); fail(e) }) } }
                } else ok(Peers.stepUp(pid, pw))
            }
            "session.close" -> { Peers.sessionClose(id(p)); ok(JSONObject().put("ok", true)) }
            "session.forgetBiometric", "session.forgetPassword" -> {
                val pid = id(p)
                memPw.remove(pid)
                Peers.setBioPassword(pid, null)
                ok(JSONObject().put("ok", true).put("saved", false))
            }
            "bio.status" -> {
                val a = activity
                val on = a != null && try { BioVault.available(a) } catch (e: Exception) { false }
                ok(JSONObject().put("biometry", if (on) "fingerprint" else "none"))
            }
            "session.rememberBiometric" -> { saveBiometric(id(p), p.optString("password")); ok(JSONObject().put("ok", true)) }

            // ---------------- host (this phone) ----------------
            "host.status" -> ok(HostService.status()
                .put("id", Identity.deviceId).put("fingerprint", Identity.fingerprint)
                .put("name", DevConApp.prefs.deviceName).put("strongBox", Identity.strongBox)
                .put("screen", JSONObject().put("state", AdbManager.status()).put("error", AdbManager.lastError ?: JSONObject.NULL)))
            "host.setPassword" -> {
                val pw = p.optString("password")
                if (Auth.passwordSet()) {
                    val cur = p.optString("current").ifEmpty { p.optString("old") }
                    if (!Auth.checkPassword(cur)) throw HttpException(401, "bad_password", "The current password is wrong")
                }
                Auth.setPassword(pw)
                DevConApp.db.audit("owner", "host.setPassword", "", "ok")
                if (DevConApp.prefs.sharing) HostService.start(ctx)
                ok(JSONObject().put("ok", true))
            }
            "host.setSharing" -> {
                val on = p.optBoolean("on")
                if (on && !Auth.passwordSet()) throw HttpException(400, "forbidden", "Set a connection password first")
                HostService.setSharing(ctx, on)
                ok(JSONObject().put("sharing", on))
            }
            "host.setName" -> { DevConApp.prefs.deviceName = p.optString("name").trim().take(64).ifEmpty { DevConApp.prefs.deviceName }; ok(JSONObject().put("ok", true)) }
            "host.pairedDevices" -> {
                val active = Auth.activeSessions().map { it.fp }.toSet()
                ok(JSONArray().apply {
                    for (d in DevConApp.db.pairedList()) put(JSONObject().put("id", d.deviceId).put("fingerprint", d.fp)
                        .put("name", d.name).put("platform", d.platform).put("pairedAt", d.pairedAt).put("connected", d.fp in active))
                })
            }
            "host.unpair" -> ok(JSONObject().put("ok", Auth.unpair(p.optString("id").ifEmpty { p.optString("fingerprint") })))
            "host.disconnectAll" -> { Auth.endAll("disconnected by the phone owner"); ok(JSONObject().put("ok", true)) }
            "host.disconnect" -> {
                val cid = p.optString("clientId").ifEmpty { p.optString("id") }
                ok(JSONObject().put("ok", Auth.endClient(cid, "disconnected by the phone owner")))
            }
            "host.audit" -> ok(DevConApp.db.auditList(p.optInt("limit", 200)))
            "host.capabilities" -> ok(Capabilities.toJson(ctx))
            "host.setCapability" -> {
                val cid = p.optString("id")
                if (Capabilities.byId(cid) == null) throw HttpException(404, "not_found", "Unknown capability")
                DevConApp.prefs.setCap(cid, p.optBoolean("on"))
                ok(Capabilities.toJson(ctx))
            }
            "host.openSetup" -> {
                ctx.startActivity(Intent(ctx, SetupActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                    .putExtra(SetupActivity.EXTRA_SECTION, p.optString("section")))
                ok(JSONObject().put("ok", true))
            }

            // ---------------- files ----------------
            "files.saveAs" -> {
                val pid = id(p)
                val v1 = p.optString("v1").ifEmpty { p.optString("url") }.let { u ->
                    if (u.isNotEmpty()) "/" + u.substringAfter("/p/$pid/", u).removePrefix("/").let { s ->
                        // strip the proxy secret if a full proxy URL was passed
                        s.replace(Regex("([?&])k=[^&]*&?"), "$1").trimEnd('?', '&')
                    } else "/v1/fs/file?path=" + Http.encode(p.optString("path"))
                }
                ok(Transfers.download(ctx, pid, v1, p.optString("name").ifEmpty { null }, p.optString("tid").ifEmpty { null }))
            }
            "files.cancel" -> ok(JSONObject().put("ok", Transfers.cancel(p.optString("tid"))))
            "clipboard.read" -> {
                val a = activity ?: throw HttpException(409, "unsupported", "DevCon is not in the foreground")
                a.runOnUiThread {
                    try {
                        val cm = a.getSystemService(ClipboardManager::class.java)
                        val clip = cm?.primaryClip
                        val text = if (clip != null && clip.itemCount > 0) clip.getItemAt(0).coerceToText(a)?.toString() ?: "" else ""
                        ok(JSONObject().put("text", text))
                    } catch (e: Exception) { fail(e) }
                }
            }
            "files.dragOut" -> throw HttpException(501, "unsupported", "Drag-out is Windows only")

            // ---------------- rdp ----------------
            "rdp.launch" -> {
                val pid = id(p)
                val peer = Peers.peer(pid)
                val r = PeerClient.obj(Peers.target(pid), "POST", "/v1/rdp/open", JSONObject())
                val port = r.optInt("port", 3389)
                val user = r.optString("username", "")
                // the Windows account is filled in; Windows never lets a link carry the password (the Windows App can remember it)
                val uri = Uri.parse("rdp://full%20address=s:${peer.address}:$port" +
                    (if (user.isNotEmpty()) "&username=s:" + Uri.encode(user) else ""))
                try {
                    ctx.startActivity(Intent(Intent.ACTION_VIEW, uri).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
                    ok(r)
                } catch (e: ActivityNotFoundException) {
                    throw HttpException(501, "unsupported", "Install Microsoft's \"Windows App\" (Remote Desktop) to open RDP. The port is open for 120 s.")
                }
            }
            "app.openExternal" -> {
                val u = Uri.parse(p.optString("url"))
                if (u.scheme !in setOf("https", "http", "mailto", "tel")) throw HttpException(400, "forbidden", "Not allowed")
                ctx.startActivity(Intent(Intent.ACTION_VIEW, u).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
                ok(JSONObject().put("ok", true))
            }
            else -> throw HttpException(404, "unsupported", "Unknown method $method")
        }
    }

    /** Passwords unlocked by fingerprint, kept in memory for this app run so re-opens and step-ups don't prompt again. */
    private val memPw = java.util.concurrent.ConcurrentHashMap<String, String>()

    /** The saved password of [pid]: from memory, else the fingerprint-protected copy (fingerprint prompt). */
    private fun savedPassword(pid: String, fail: (Throwable) -> Unit, then: (String) -> Unit) {
        memPw[pid]?.let { return then(it) }
        val blob = Peers.peer(pid).bioPw ?: return fail(PeerError(400, "bad_password", "Password required"))
        withBiometric(blob, fail) { password -> memPw[pid] = password; then(password) }
    }

    /** The host's password changed: forget the saved copy so the page asks again. */
    private fun dropIfWrong(pid: String, e: Throwable) {
        if (e is PeerError && e.code == "bad_password") {
            memPw.remove(pid)
            try { Peers.setBioPassword(pid, null) } catch (_: Exception) {}
        }
    }

    private fun withBiometric(blob: String, fail: (Throwable) -> Unit, then: (String) -> Unit) {
        val a = activity ?: return fail(PeerError(400, "bad_password", "Password required"))
        a.runOnUiThread {
            BioVault.decrypt(a, blob) { pw, err ->
                if (pw != null) then(pw) else fail(PeerError(400, "aborted", err ?: "Fingerprint cancelled"))
            }
        }
    }

    private fun saveBiometric(pid: String, password: String) {
        val a = activity ?: return
        if (password.isEmpty()) return
        a.runOnUiThread {
            if (!BioVault.available(a)) return@runOnUiThread
            try {
                BioVault.encrypt(a, password) { blob, err ->
                    if (blob != null) pool.execute { Peers.setBioPassword(pid, blob) } else Log.i(TAG, "biometric save: $err")
                }
            } catch (e: Exception) { Log.w(TAG, "biometric: $e") }
        }
    }
}
