package org.selfhosted.devcon.host

import android.content.Context
import android.util.Log
import org.selfhosted.devcon.BuildConfig
import org.selfhosted.devcon.DevConApp
import org.selfhosted.devcon.host.api.AppsApi
import org.selfhosted.devcon.host.api.CallsApi
import org.selfhosted.devcon.host.api.ContactsApi
import org.selfhosted.devcon.host.api.FilesApi
import org.selfhosted.devcon.host.api.InfoApi
import org.selfhosted.devcon.host.api.LocationApi
import org.selfhosted.devcon.host.api.NotificationsApi
import org.selfhosted.devcon.host.api.PhotosApi
import org.selfhosted.devcon.host.api.SmsApi
import org.selfhosted.devcon.identity.Identity
import org.selfhosted.devcon.net.HttpException
import org.selfhosted.devcon.net.Request
import org.selfhosted.devcon.net.Response
import org.selfhosted.devcon.net.WsConn
import org.json.JSONArray
import org.json.JSONObject

/** A request that passed pairing + session checks. */
class Call(val req: Request, val session: Auth.Session, val ctx: Context) {
    fun requireStepUp() {
        if (!session.steppedUp()) throw HttpException(403, "stepup_required", "Confirm with the connection password first (step-up)")
    }
    fun need(cap: String) {
        if (!Capabilities.usable(ctx, cap)) {
            val label = Capabilities.byId(cap)?.label ?: cap
            throw HttpException(403, "forbidden", "$label is switched off or not permitted on the phone")
        }
    }
}

/** Routing + the authorisation ladder of PROTOCOL §1 (pairing → session → capability → step-up) + audit. */
object Router {
    private const val TAG = "DevCon/Router"
    private val ctx: Context get() = DevConApp.instance

    fun handle(req: Request): Response {
        val resp = try {
            route(req)
        } catch (e: HttpException) {
            Response.error(e.status, e.code, e.message ?: "Error")
        } catch (e: SecurityException) {
            Response.error(403, "forbidden", "Android permission missing on the phone: ${e.message}")
        } catch (e: Exception) {
            Log.w(TAG, "${req.method} ${req.path}", e)
            Response.error(500, "unsupported", "Phone error: ${e.javaClass.simpleName}: ${e.message}")
        }
        val skipAudit = req.path == "/v1/pair" && req.method == "GET" && resp.status == 200
        if (!skipAudit) {
            val target = req.auditTarget.ifEmpty { req.query["path"] ?: req.query["q"] ?: "" }
            DevConApp.db.audit(req.clientName, "${req.method} ${req.path}", target,
                if (resp.status == 101) "open" else resp.status.toString())
        }
        return resp
    }

    private fun route(req: Request): Response {
        val p = req.path.trimEnd('/')
        val m = req.method
        if (!p.startsWith("/v1/")) throw HttpException(404, "not_found", "Not found")

        // ---- unauthenticated (TLS is still mutual) ----
        val paired = DevConApp.db.paired(req.clientFp)
        if (paired != null) req.clientName = paired.name
        if (p == "/v1/hello" && m == "GET") return hello(paired != null)
        if (p == "/v1/pair" && m == "POST") {
            if (paired != null) return Response.json(JSONObject().put("state", "accepted"))
            val b = req.json()
            req.clientName = b.optString("name").ifBlank { "unpaired" }
            val pr = Auth.requestPair(req, b.optString("name"), b.optString("platform"))
            return Response.json(JSONObject().put("state", "pending").put("code", pr.code), 202)
        }
        if (p == "/v1/pair" && m == "GET") {
            if (paired != null) return Response.json(JSONObject().put("state", "accepted"))
            val state = Auth.waitPair(req.clientFp, 25_000)
            return Response.json(JSONObject().put("state", state))
        }

        // ---- everything else needs a paired device (checked before any password) ----
        if (paired == null) throw HttpException(403, "not_paired", "This device is not paired with the phone")

        if (p == "/v1/session" && m == "POST") {
            val s = Auth.openSession(req, req.json().optString("password"))
            return Response.json(JSONObject().put("token", s.token).put("expiresIn", Auth.IDLE_MS / 1000)
                .put("host", hostInfo()))
        }

        val auth = req.header("authorization") ?: ""
        val token = if (auth.startsWith("Bearer ", true)) auth.substring(7).trim() else null
        val s = Auth.lookup(token, req.clientFp) ?: throw HttpException(401, "no_session", "Log in with the connection password")
        req.sessionToken = s.token
        val call = Call(req, s, ctx)

        when {
            p == "/v1/session/stepup" && m == "POST" -> {
                val until = Auth.stepUp(req, s, req.json().optString("password"))
                return Response.json(JSONObject().put("stepUpUntil", until))
            }
            p == "/v1/session" && m == "DELETE" -> { Auth.end(s, "logout"); return ok() }
            p == "/v1/info" && m == "GET" -> { call.need("info"); return Response.json(InfoApi.info(ctx)) }
            p == "/v1/audit" && m == "GET" -> return Response.json(DevConApp.db.auditList(req.qInt("limit", 200)))
            p == "/v1/ws" -> {
                if (!WsConn.isUpgrade(req)) throw HttpException(400, "unsupported", "WebSocket upgrade expected")
                return LiveHub.open(call)
            }
            p == "/v1/screen" -> {
                call.need("screen")
                call.requireStepUp()
                if (!WsConn.isUpgrade(req)) throw HttpException(400, "unsupported", "WebSocket upgrade expected")
                return ScreenRelay.open(call)
            }
            p == "/v1/power" || p.startsWith("/v1/rdp") ->
                throw HttpException(501, "unsupported", "Not available on Android")
        }
        val seg = p.removePrefix("/v1/").split('/')
        val rest = seg.drop(1)
        val r: Response? = when (seg[0]) {
            "fs" -> { call.need("files"); FilesApi.handle(call, rest) }
            "photos" -> { call.need("photos"); PhotosApi.handle(call, rest) }
            "sms" -> { call.need("sms"); SmsApi.handle(call, rest) }
            "contacts" -> { call.need("contacts"); ContactsApi.handle(call, rest) }
            "calls" -> { call.need("calls"); CallsApi.handle(call, rest) }
            "notifications" -> { call.need("notifications"); NotificationsApi.handle(call, rest) }
            "location" -> { call.need("location"); LocationApi.handle(call, rest) }
            "apps" -> { call.need("apps"); AppsApi.handle(call, rest) }
            else -> null
        }
        return r ?: throw HttpException(404, "not_found", "Not found")
    }

    fun hostInfo(): JSONObject = JSONObject()
        .put("id", Identity.deviceId)
        .put("name", DevConApp.prefs.deviceName)
        .put("platform", "android")
        .put("version", BuildConfig.VERSION_NAME)
        .put("fingerprint", Identity.fingerprint)

    private fun hello(paired: Boolean): Response = Response.json(JSONObject()
        .put("id", Identity.deviceId)
        .put("name", DevConApp.prefs.deviceName)
        .put("platform", "android")
        .put("version", BuildConfig.VERSION_NAME)
        .put("capabilities", JSONArray(Capabilities.enabledIds(ctx)))
        .put("paired", paired))
}
