package org.selfhosted.devcon.client

import org.selfhosted.devcon.host.HostServer
import android.os.Build
import org.selfhosted.devcon.BuildConfig
import org.selfhosted.devcon.DevConApp
import org.selfhosted.devcon.Db
import org.selfhosted.devcon.identity.Identity
import org.selfhosted.devcon.net.Tailnet
import org.selfhosted.devcon.util.Crypto
import org.json.JSONArray
import org.json.JSONObject
import java.net.InetAddress
import java.util.concurrent.Callable
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

/** Client-side peer registry, pairing, sessions (§1.4, §1.5, §6 shell methods). */
object Peers {
    class Sess(val token: String, @Volatile var expiresAt: Long, @Volatile var stepUpUntil: Long = 0)

    class PendingPair(val address: String, val port: Int, val hostFp: String, val code: String, val name: String, val platform: String) {
        @Volatile var state = "pending"
        @Volatile var error: String? = null
        val created = System.currentTimeMillis()
    }

    private val sessions = ConcurrentHashMap<String, Sess>()
    private val pairs = ConcurrentHashMap<String, PendingPair>()
    private val pool = Executors.newCachedThreadPool { r -> Thread(r, "devcon-peers").apply { isDaemon = true } }

    private val db: Db get() = DevConApp.db

    fun peer(id: String): Db.Peer = db.peer(id) ?: throw PeerError(404, "not_found", "Unknown device")

    fun session(id: String): Sess? = sessions[id]?.takeIf { it.expiresAt > System.currentTimeMillis() }

    /** Target for proxied requests; idle expiry is refreshed on every use (host idle timeout 10 min). */
    fun target(id: String, withToken: Boolean = true): Target {
        val p = peer(id)
        val s = if (withToken) session(id) else null
        s?.expiresAt = System.currentTimeMillis() + 10 * 60_000L
        return Target(p.address, p.port, p.fp, s?.token)
    }

    fun defaultUploadPath(platform: String): String? = when (platform.lowercase()) {
        "windows" -> "E:\\FromPhone"
        "android" -> "/storage/emulated/0/Download/DevCon"
        else -> null
    }

    fun peerJson(p: Db.Peer): JSONObject {
        val s = session(p.id)
        return JSONObject()
            .put("id", p.id).put("name", p.name).put("platform", p.platform)
            .put("address", p.address).put("port", p.port).put("fingerprint", p.fp)
            .put("session", s != null).put("stepUpUntil", s?.stepUpUntil ?: 0)
            .put("uploadPath", p.uploadPath ?: defaultUploadPath(p.platform) ?: JSONObject.NULL)
            .put("biometricSaved", p.bioPw != null)
            .put("passwordSaved", p.bioPw != null)
            .put("pairedAt", p.addedAt)
    }

    fun list(): JSONArray = JSONArray().apply { for (p in db.peers()) put(peerJson(p)) }

    // ------------------------------------------------------------- discovery

    private fun splitHost(s: String): Pair<String, Int> {
        val t = s.trim()
        if (t.startsWith("[")) {
            val end = t.indexOf(']')
            val port = t.substring(end + 1).removePrefix(":").toIntOrNull() ?: PeerClient.DEFAULT_PORT
            return t.substring(1, end) to port
        }
        if (t.count { it == ':' } == 1) {
            val port = t.substringAfter(':').toIntOrNull()
            if (port != null) return t.substringBefore(':') to port
        }
        return t to PeerClient.DEFAULT_PORT
    }

    /** GET /v1/hello unpinned (first contact) → hello JSON + host fingerprint. */
    fun hello(address: String, port: Int, timeoutMs: Int = 3500): Pair<JSONObject, String> {
        val c = PeerClient.connect(Target(address, port, null), timeoutMs)
        try {
            c.socket.soTimeout = timeoutMs
            val fp = Crypto.fingerprint(c.serverCert ?: throw PeerError(502, "forbidden", "No certificate"))
            c.output.write(("GET /v1/hello HTTP/1.1\r\nHost: ${PeerClient.hostHeader(address, port)}\r\nConnection: close\r\n\r\n").toByteArray())
            c.output.flush()
            val status = org.selfhosted.devcon.net.Http.readLine(c.input)?.split(' ')?.getOrNull(1)?.toIntOrNull() ?: 0
            val h = org.selfhosted.devcon.net.Http.readHeaders(c.input)
            val body = org.selfhosted.devcon.net.Http.bodyStream(c.input, h).readBytesLimited(65536)
            if (status != 200) throw PeerError(status, "unsupported", "Not a DevCon host")
            return JSONObject(String(body, Charsets.UTF_8)) to fp
        } finally {
            try { c.socket.close() } catch (_: Exception) {}
        }
    }

    /**
     * peers.discover: Android cannot ask the Tailscale API, so we probe on 47100: what the owner typed
     * (MagicDNS name or 100.x address, comma/space separated), every paired peer and remembered hosts.
     */
    fun discover(query: String?): JSONArray {
        val typed = query?.split(',', ' ', ';', '\n')?.map { it.trim() }?.filter { it.isNotEmpty() } ?: emptyList()
        val candidates = LinkedHashMap<String, Pair<String, Int>>()
        for (t in typed + DevConApp.prefs.knownHosts) candidates[t] = splitHost(t)
        for (p in db.peers()) candidates.putIfAbsent(p.address, p.address to p.port)
        for (ip in Tailnet.seen) candidates.putIfAbsent(ip, ip to HostServer.PORT)
        val own = Tailnet.addresses().map { Tailnet.show(it) }.toSet()
        val tasks = ArrayList<Callable<List<JSONObject>>>()
        for ((label, hp) in candidates) {
            tasks.add(Callable {
                val out = ArrayList<JSONObject>()
                val addrs = try { InetAddress.getAllByName(hp.first).toList() } catch (e: Exception) { emptyList() }
                for (a in addrs.sortedBy { if (it is java.net.Inet4Address) 0 else 1 }) {
                    val ip = (a.hostAddress ?: continue).substringBefore('%')
                    if (ip in own) continue
                    try {
                        val (h, fp) = hello(ip, hp.second)
                        val known = db.peers().firstOrNull { it.fp == fp }
                        out.add(JSONObject()
                            .put("query", label).put("address", ip).put("port", hp.second)
                            .put("id", h.optString("id")).put("name", h.optString("name"))
                            .put("platform", h.optString("platform")).put("version", h.optString("version"))
                            .put("capabilities", h.optJSONArray("capabilities") ?: JSONArray())
                            .put("pairedOnHost", h.optBoolean("paired")).put("known", known != null)
                            .put("fingerprint", fp).put("tailnet", Tailnet.isTailnet(a)))
                        if (label in typed) DevConApp.prefs.knownHosts = DevConApp.prefs.knownHosts + label
                        // Keep a paired peer's address current (IP may change; the fingerprint is what we trust).
                        if (known != null && (known.address != ip || known.port != hp.second))
                            db.savePeer(known.copy(address = ip, port = hp.second))
                        break
                    } catch (_: Exception) {}
                }
                out
            })
        }
        val result = JSONArray()
        val seen = HashSet<String>()
        for (f in pool.invokeAll(tasks, 8, TimeUnit.SECONDS)) {
            val list = try { f.get() } catch (e: Exception) { continue }
            for (o in list) if (seen.add(o.optString("fingerprint"))) result.put(o)
        }
        return result
    }

    // ------------------------------------------------------------- pairing

    fun myName(): String = DevConApp.prefs.deviceName

    /** peers.pair: POST /v1/pair; returns immediately with the code, keeps polling in the background. */
    fun pair(addressInput: String, portIn: Int?): JSONObject {
        val (address0, port0) = splitHost(addressInput)
        val port = portIn ?: port0
        val address = (InetAddress.getAllByName(address0).firstOrNull()?.hostAddress ?: address0).substringBefore('%')
        val (hello, hostFp) = hello(address, port)
        val code = Crypto.pairingCode(Identity.fingerprint, hostFp)
        val r = PeerClient.obj(Target(address, port, hostFp), "POST", "/v1/pair",
            JSONObject().put("name", myName()).put("platform", "android"))
        val state = r.optString("state", "pending")
        val hostCode = r.optString("code")
        if (hostCode.isNotEmpty() && hostCode.replace(" ", "") != code.replace(" ", "")) {
            throw PeerError(495, "forbidden", "Pairing codes differ - someone may be intercepting. Aborted.")
        }
        val pp = PendingPair(address, port, hostFp, code, hello.optString("name"), hello.optString("platform"))
        pairs[address] = pp
        if (state == "accepted") finishPair(pp) else pool.execute { pollPair(pp) }
        return JSONObject().put("state", pp.state).put("code", code).put("address", address).put("port", port)
            .put("name", pp.name).put("platform", pp.platform).put("id", hello.optString("id"))
    }

    private fun pollPair(pp: PendingPair) {
        val t = Target(pp.address, pp.port, pp.hostFp)
        while (pp.state == "pending" && System.currentTimeMillis() - pp.created < 130_000) {
            try {
                val r = PeerClient.obj(t, "GET", "/v1/pair", null, 35_000)
                val st = r.optString("state", "pending")
                if (st == "accepted") { if (pp.state == "pending") finishPair(pp); break }
                if (st != "pending") { pp.state = st; break }
            } catch (e: Exception) {
                pp.error = e.message
                Thread.sleep(2000)
            }
        }
        if (pp.state == "pending") pp.state = "expired"
        Bridge.emit("pair", JSONObject().put("address", pp.address).put("state", pp.state).put("name", pp.name)
            .put("error", pp.error ?: JSONObject.NULL))
    }

    private fun finishPair(pp: PendingPair) {
        val h = try { hello(pp.address, pp.port).first } catch (e: Exception) { JSONObject() }
        val id = h.optString("id").ifEmpty { pp.hostFp.take(16) }
        val old = db.peer(id)
        db.savePeer(Db.Peer(id, pp.hostFp, h.optString("name", pp.name), h.optString("platform", pp.platform),
            pp.address, pp.port, old?.uploadPath, null, System.currentTimeMillis()))
        pp.state = "accepted"
    }

    /** peers.pairWait: resolves when the host owner accepted/declined (or it expired). */
    fun pairWait(address: String, portIn: Int? = null, timeoutMs: Long = 125_000): JSONObject {
        val pp = findPair(address, portIn) ?: throw PeerError(404, "not_found", "No pairing in progress")
        val end = System.currentTimeMillis() + timeoutMs
        while (pp.state == "pending" && System.currentTimeMillis() < end) Thread.sleep(300)
        val known = db.peers().firstOrNull { it.fp == pp.hostFp }
        return JSONObject().put("state", pp.state).put("peer", known?.let { peerJson(it) } ?: JSONObject.NULL)
    }

    private fun findPair(address: String, portIn: Int?): PendingPair? {
        val (key, port0) = splitHost(address)
        val t = address.trim()
        val explicit = t.count { it == ':' } == 1 || (t.startsWith("[") && t.contains("]:"))
        val port = portIn ?: port0.takeIf { explicit }
        val byPort = if (port != null) pairs.values.firstOrNull { it.address == key && it.port == port } else null
        return byPort ?: pairs[key]?.takeIf { port == null || it.port == port }
            ?: pairs.values.firstOrNull { it.address == key && (port == null || it.port == port) }
    }

    /** peers.pairCancel: stops waiting for a pairing; the host's request simply expires. */
    fun pairCancel(address: String, portIn: Int? = null): Boolean {
        val pp = findPair(address, portIn) ?: return false
        pairs.remove(pp.address, pp)
        if (pp.state == "pending") pp.state = "cancelled"
        return true
    }

    fun unpair(id: String) {
        try { sessionClose(id) } catch (_: Exception) {}
        val p = db.peer(id)
        db.removePeer(id)
        if (p != null) PeerClient.dropPool(p.address)
    }

    // ------------------------------------------------------------- sessions

    fun sessionOpen(id: String, password: String): JSONObject {
        val p = peer(id)
        val r = PeerClient.obj(Target(p.address, p.port, p.fp), "POST", "/v1/session", JSONObject().put("password", password))
        val token = r.optString("token")
        if (token.isEmpty()) throw PeerError(502, "unsupported", "No token from host")
        val expires = r.optLong("expiresIn", 600)
        sessions[id] = Sess(token, System.currentTimeMillis() + expires * 1000)
        r.optJSONObject("host")?.let { h ->
            val name = h.optString("name").ifEmpty { p.name }
            if (name != p.name) db.savePeer(p.copy(name = name))
        }
        return JSONObject().put("ok", true).put("expiresIn", expires).put("host", r.optJSONObject("host") ?: JSONObject())
    }

    fun stepUp(id: String, password: String): JSONObject {
        val r = PeerClient.obj(target(id), "POST", "/v1/session/stepup", JSONObject().put("password", password))
        val until = r.optLong("stepUpUntil")
        sessions[id]?.stepUpUntil = until
        return JSONObject().put("stepUpUntil", until)
    }

    fun sessionClose(id: String) {
        val s = sessions.remove(id) ?: return
        val p = db.peer(id) ?: return
        try { PeerClient.obj(Target(p.address, p.port, p.fp, s.token), "DELETE", "/v1/session") } catch (_: Exception) {}
    }

    fun forgetSession(id: String) { sessions.remove(id) }

    fun setUploadPath(id: String, path: String?) {
        val p = peer(id)
        db.savePeer(p.copy(uploadPath = path?.ifBlank { null }))
    }

    fun setBioPassword(id: String, blob: String?) {
        val p = peer(id)
        db.savePeer(p.copy(bioPw = blob))
    }

    @Suppress("unused")
    fun userAgent() = "DevCon-Android/${BuildConfig.VERSION_NAME} (${Build.MODEL})"
}
