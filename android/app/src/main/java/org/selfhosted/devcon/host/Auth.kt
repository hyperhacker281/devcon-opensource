package org.selfhosted.devcon.host

import org.selfhosted.devcon.DevConApp
import org.selfhosted.devcon.Db
import org.selfhosted.devcon.identity.Identity
import org.selfhosted.devcon.net.HttpException
import org.selfhosted.devcon.net.Request
import org.selfhosted.devcon.util.Crypto
import java.util.concurrent.ConcurrentHashMap

/**
 * PROTOCOL §1.4–1.6 and §1.8: pairing, connection password, sessions, lockout, step-up, unpair.
 */
object Auth {
    const val IDLE_MS = 10 * 60_000L
    const val ABSOLUTE_MS = 12 * 3600_000L
    const val STEPUP_MS = 5 * 60_000L
    const val PAIR_TIMEOUT_MS = 120_000L
    private const val LOCK_WINDOW_MS = 15 * 60_000L
    private const val LOCK_MS = 15 * 60_000L

    class Session(
        val token: String, val fp: String, val clientName: String, val created: Long,
        @Volatile var lastUsed: Long, @Volatile var stepUpUntil: Long = 0,
    ) {
        fun steppedUp(now: Long = System.currentTimeMillis()) = stepUpUntil > now
    }

    class PairRequest(
        val fp: String, val deviceId: String, val name: String, val platform: String,
        val code: String, val created: Long, val remote: String, val notifId: Int,
    ) {
        @Volatile var state: String = "pending"
        val lock = Object()
    }

    private val sessions = ConcurrentHashMap<String, Session>()
    private val pending = ConcurrentHashMap<String, PairRequest>()
    private val ipHits = HashMap<String, ArrayList<Long>>()
    private val ipBlockedUntil = HashMap<String, Long>()
    /** Lockout state per fingerprint: attempt times in the window + lockedUntil; persisted so a restart doesn't reset it. */
    private class LockState(val attempts: ArrayList<Long> = ArrayList(), var lockedUntil: Long = 0)
    private val locks: HashMap<String, LockState> by lazy { loadLocks() }
    /** Fingerprints with a password check running right now (one at a time each). */
    private val inFlight = HashSet<String>()
    private const val MAX_FAILURES = 5
    private var notifCounter = 0

    private val db: Db get() = DevConApp.db
    private val prefs get() = DevConApp.prefs

    // ---------------- password ----------------

    fun passwordSet(): Boolean = prefs.pwHash != null && prefs.pwSalt != null

    fun setPassword(password: String) {
        if (password.length < 8) throw HttpException(400, "forbidden", "The password needs at least 8 characters")
        val salt = Crypto.randomBytes(16)
        val hash = Crypto.pbkdf2(password, salt, Crypto.PBKDF2_ITERATIONS)
        prefs.pwSalt = Crypto.b64(salt)
        prefs.pwHash = Crypto.b64(hash)
        prefs.pwIterations = Crypto.PBKDF2_ITERATIONS
    }

    /** Owner proved it with the phone's screen lock (Setup → Forgot password): remove the password. */
    fun clearPassword() {
        prefs.pwHash = null
        prefs.pwSalt = null
    }

    /** Plain check without lockout bookkeeping (used by the local UI to change the password). */
    fun checkPassword(password: String): Boolean {
        val h = prefs.pwHash ?: return false
        val s = prefs.pwSalt ?: return false
        val calc = Crypto.pbkdf2(password, Crypto.unb64(s), prefs.pwIterations)
        return Crypto.constantTimeEquals(calc, Crypto.unb64(h))
    }

    private val lockPrefs get() = DevConApp.instance.getSharedPreferences("devcon_lockout", android.content.Context.MODE_PRIVATE)

    private fun loadLocks(): HashMap<String, LockState> {
        val out = HashMap<String, LockState>()
        try {
            val o = org.json.JSONObject(lockPrefs.getString("state", null) ?: return out)
            for (fp in o.keys()) {
                val e = o.getJSONObject(fp)
                val st = LockState(lockedUntil = e.optLong("lockedUntil", 0))
                val arr = e.optJSONArray("attempts")
                if (arr != null) for (i in 0 until arr.length()) st.attempts.add(arr.optLong(i))
                out[fp] = st
            }
        } catch (_: Exception) {}
        return out
    }

    /** Caller holds the [locks] monitor. Drops stale entries and writes the state synchronously (commit). */
    private fun saveLocks(now: Long) {
        val o = org.json.JSONObject()
        val iter = locks.entries.iterator()
        while (iter.hasNext()) {
            val (fp, st) = iter.next()
            st.attempts.removeAll { t -> t < now - LOCK_WINDOW_MS }
            if (st.lockedUntil <= now && st.attempts.isEmpty()) { iter.remove(); continue }
            o.put(fp, org.json.JSONObject().put("lockedUntil", st.lockedUntil).put("attempts", org.json.JSONArray(st.attempts)))
        }
        try { lockPrefs.edit().putString("state", o.toString()).commit() } catch (_: Exception) {}
    }

    /**
     * Password check for a remote client, with the 5-in-15-min lockout (§1.5).
     * One attempt in flight per fingerprint (others get 429 busy). The attempt is counted as a failure and saved
     * BEFORE the slow PBKDF2 runs, and forgotten only when the password is right, so parallel requests or a crash /
     * restart can't buy extra guesses.
     */
    private fun verifyRemote(fp: String, clientName: String, password: String) {
        if (!passwordSet()) throw HttpException(403, "forbidden", "No connection password is set on this phone yet")
        synchronized(inFlight) {
            if (!inFlight.add(fp)) throw HttpException(429, "busy", "Another password attempt is still being checked. Try again in a moment")
        }
        try {
            var counted = 0
            synchronized(locks) {
                val now = System.currentTimeMillis()
                val st = locks.getOrPut(fp) { LockState() }
                st.attempts.removeAll { it < now - LOCK_WINDOW_MS }
                if (st.lockedUntil <= now && st.attempts.size >= MAX_FAILURES) {
                    // attempts counted but never resolved (e.g. the app died mid-check): treat as a lockout
                    st.attempts.clear(); st.lockedUntil = now + LOCK_MS; saveLocks(now)
                }
                if (st.lockedUntil > now) throw HttpException(429, "locked_out", "Too many wrong passwords. Try again in ${((st.lockedUntil - now) / 60_000) + 1} min")
                st.attempts.add(now)
                counted = st.attempts.size
                saveLocks(now)
            }
            if (checkPassword(password)) {
                synchronized(locks) { if (locks.remove(fp) != null) saveLocks(System.currentTimeMillis()) }
                return
            }
            var locked = false
            synchronized(locks) {
                val now = System.currentTimeMillis()
                val st = locks.getOrPut(fp) { LockState() }
                st.attempts.removeAll { it < now - LOCK_WINDOW_MS }
                if (st.attempts.size >= MAX_FAILURES) {
                    st.lockedUntil = now + LOCK_MS
                    st.attempts.clear()
                    locked = true
                }
                saveLocks(now)
            }
            if (locked) {
                HostNotifs.alert("$clientName was locked out", "5 wrong DevCon passwords in 15 minutes. Locked for 15 minutes.")
                throw HttpException(429, "locked_out", "Too many wrong passwords. Locked for 15 minutes")
            }
            throw HttpException(401, "bad_password", "Wrong password (${maxOf(0, MAX_FAILURES - counted)} left)")
        } finally {
            synchronized(inFlight) { inFlight.remove(fp) }
        }
    }

    // ---------------- pairing ----------------

    fun isPaired(fp: String): Boolean = db.paired(fp) != null

    fun requestPair(req: Request, name: String, platform: String): PairRequest {
        val now = System.currentTimeMillis()
        val cert = req.clientCert ?: throw HttpException(403, "forbidden", "Client certificate required")
        synchronized(ipHits) {
            val blocked = ipBlockedUntil[req.remote] ?: 0
            if (blocked > now) throw HttpException(429, "busy", "Too many pairing requests")
            val hits = ipHits.getOrPut(req.remote) { ArrayList() }
            hits.removeAll { it < now - 3600_000L }
            hits.add(now)
            if (hits.size > 10) {
                ipBlockedUntil[req.remote] = now + 3600_000L
                throw HttpException(429, "busy", "Too many pairing requests")
            }
        }
        expireOld()
        pending[req.clientFp]?.let { if (it.state == "pending") return it }
        if (pending.values.count { it.state == "pending" } >= 3) throw HttpException(409, "busy", "Too many open pairing requests")
        val pr = PairRequest(
            fp = req.clientFp, deviceId = Crypto.deviceId(cert),
            name = name.take(64).ifBlank { "Unknown device" }, platform = platform.take(16),
            code = Crypto.pairingCode(req.clientFp, Identity.fingerprint), created = now, remote = req.remote,
            notifId = DevConApp.NOTIF_PAIR_BASE + (synchronized(this) { ++notifCounter } % 100),
        )
        pending[req.clientFp] = pr
        HostNotifs.pairRequest(pr)
        return pr
    }

    fun pendingFor(fp: String): PairRequest? { expireOld(); return pending[fp] }
    fun pendingList(): List<PairRequest> { expireOld(); return pending.values.filter { it.state == "pending" } }

    private fun expireOld() {
        val now = System.currentTimeMillis()
        for (p in pending.values) {
            if (p.state == "pending" && now - p.created > PAIR_TIMEOUT_MS) {
                setState(p, "expired")
            }
            if (now - p.created > PAIR_TIMEOUT_MS + 300_000L) pending.remove(p.fp)
        }
    }

    private fun setState(p: PairRequest, state: String) {
        synchronized(p.lock) {
            p.state = state
            p.lock.notifyAll()
        }
        HostNotifs.cancel(p.notifId)
    }

    /** Long-poll helper for GET /v1/pair. */
    fun waitPair(fp: String, timeoutMs: Long): String {
        val p = pendingFor(fp) ?: return if (isPaired(fp)) "accepted" else "expired"
        val deadline = System.currentTimeMillis() + timeoutMs
        synchronized(p.lock) {
            while (p.state == "pending") {
                val left = minOf(deadline, p.created + PAIR_TIMEOUT_MS) - System.currentTimeMillis()
                if (left <= 0) break
                p.lock.wait(left)
            }
        }
        expireOld()
        return p.state
    }

    /** Only called from PairActivity (a tap on this phone). */
    fun decide(fp: String, accept: Boolean) {
        val p = pending[fp] ?: return
        if (p.state != "pending") return
        if (accept) {
            if (System.currentTimeMillis() - p.created > PAIR_TIMEOUT_MS) { setState(p, "expired"); return }
            db.addPaired(Db.Paired(p.fp, p.deviceId, p.name, p.platform, System.currentTimeMillis()))
            db.audit(p.name, "pair.accept", p.remote, "ok")
            setState(p, "accepted")
        } else {
            db.audit(p.name, "pair.decline", p.remote, "declined")
            setState(p, "declined")
        }
    }

    // ---------------- sessions ----------------

    fun openSession(req: Request, password: String): Session {
        val paired = db.paired(req.clientFp) ?: throw HttpException(403, "not_paired", "This device is not paired")
        verifyRemote(req.clientFp, paired.name, password)
        val now = System.currentTimeMillis()
        val s = Session(Crypto.b64url(Crypto.randomBytes(32)), req.clientFp, paired.name, now, now)
        sessions[s.token] = s
        HostService.refresh()
        return s
    }

    fun stepUp(req: Request, s: Session, password: String): Long {
        verifyRemote(req.clientFp, s.clientName, password)
        s.stepUpUntil = System.currentTimeMillis() + STEPUP_MS
        return s.stepUpUntil
    }

    /** Validates a bearer token for the TLS client fingerprint [fp] (§1.5: token bound to the client cert). */
    fun lookup(token: String?, fp: String): Session? {
        if (token == null) return null
        val s = sessions[token] ?: return null
        val now = System.currentTimeMillis()
        if (s.fp != fp) return null
        if (now - s.lastUsed > IDLE_MS || now - s.created > ABSOLUTE_MS || !isPaired(fp)) {
            end(s, "expired")
            return null
        }
        s.lastUsed = now
        return s
    }

    /** Keeps long-lived WebSocket sessions from idling out while data flows. */
    fun touch(token: String) { sessions[token]?.lastUsed = System.currentTimeMillis() }

    fun isAlive(token: String): Boolean = sessions.containsKey(token)

    fun end(s: Session, reason: String) {
        if (sessions.remove(s.token) != null) {
            LiveHub.sessionEnding(s.token, reason)
            ScreenRelay.endFor(s.token)
            HostService.refresh()
        }
    }

    fun endToken(token: String, reason: String) { sessions[token]?.let { end(it, reason) } }

    fun endAll(reason: String) { for (s in sessions.values.toList()) end(s, reason) }

    /** The client device id for a session (paired record), falling back to the certificate fingerprint. */
    fun clientIdOf(s: Session): String = db.paired(s.fp)?.deviceId ?: s.fp

    /** host.disconnect: ends every session of one client (device id or fingerprint) and drops its sockets. */
    fun endClient(clientId: String, reason: String): Boolean {
        if (clientId.isEmpty()) return false
        val fp = db.pairedList().firstOrNull { it.deviceId == clientId || it.fp == clientId }?.fp
            ?: sessions.values.firstOrNull { it.fp == clientId }?.fp ?: return false
        for (s in sessions.values.toList()) if (s.fp == fp) end(s, reason)
        HostServer.closeClient(fp)
        return true
    }

    fun activeSessions(): List<Session> {
        val now = System.currentTimeMillis()
        for (s in sessions.values.toList()) if (now - s.lastUsed > IDLE_MS || now - s.created > ABSOLUTE_MS) end(s, "expired")
        return sessions.values.sortedBy { it.created }
    }

    /** §1.8: unpair deletes the record; existing sessions die immediately. */
    fun unpair(fpOrId: String): Boolean {
        val p = db.removePaired(fpOrId) ?: return false
        for (s in sessions.values.toList()) if (s.fp == p.fp) end(s, "unpaired")
        db.audit("owner", "unpair", p.name, "ok")
        return true
    }
}
