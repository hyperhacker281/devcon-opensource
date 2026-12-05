package org.selfhosted.devcon.client

import org.selfhosted.devcon.identity.Identity
import org.selfhosted.devcon.identity.PinningTrustManager
import org.selfhosted.devcon.net.BoundedInputStream
import org.selfhosted.devcon.net.ChunkedInputStream
import org.selfhosted.devcon.net.Http
import org.selfhosted.devcon.util.Crypto
import org.json.JSONArray
import org.json.JSONObject
import org.json.JSONTokener
import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.Closeable
import java.io.FilterInputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.InetSocketAddress
import java.security.cert.X509Certificate
import java.util.ArrayDeque
import javax.net.ssl.SSLSocket

/** Where to send a request: address/port, pinned fingerprint (null only before pairing), session token. */
data class Target(val address: String, val port: Int, val fp: String?, val token: String? = null)

class PeerError(val status: Int, val code: String, message: String) : Exception(message)

/** Mutual-TLS 1.3 HTTP/1.1 client with certificate pinning (§1.3) and a small keep-alive pool. */
object PeerClient {
    const val DEFAULT_PORT = 47100

    class Conn(val socket: SSLSocket, val input: BufferedInputStream, val output: OutputStream, val serverCert: X509Certificate?, val key: String)

    class PeerResponse(
        val status: Int,
        val headers: Map<String, String>,
        val body: InputStream,
        val serverCert: X509Certificate?,
    ) : Closeable {
        override fun close() { try { body.close() } catch (_: Exception) {} }
        fun text(max: Int = 8 shl 20): String = body.use { String(it.readBytesLimited(max), Charsets.UTF_8) }
    }

    private val pool = HashMap<String, ArrayDeque<Conn>>()

    fun hostHeader(address: String, port: Int) = (if (address.contains(':')) "[$address]" else address) + ":" + port

    private fun key(t: Target) = "${t.address}|${t.port}|${t.fp}"

    /** Opens a new TLS connection. Throws on pin mismatch before any HTTP byte is sent. */
    fun connect(t: Target, timeoutMs: Int = 6000): Conn {
        val pin = PinningTrustManager(t.fp)
        val ctx = Identity.clientContext(pin)
        val raw = java.net.Socket()
        raw.connect(InetSocketAddress(t.address, t.port), timeoutMs)
        val s = ctx.socketFactory.createSocket(raw, t.address, t.port, true) as SSLSocket
        s.enabledProtocols = arrayOf("TLSv1.3")
        s.soTimeout = 60_000
        try {
            s.startHandshake()
        } catch (e: Exception) {
            try { s.close() } catch (_: Exception) {}
            if (e.message?.contains("paired fingerprint") == true || e.cause?.message?.contains("paired fingerprint") == true)
                throw PeerError(495, "forbidden", "The device's certificate changed - it is not the paired device. Unpair and pair again if you reinstalled it.")
            throw e
        }
        val cert = s.session.peerCertificates.firstOrNull() as? X509Certificate
        if (t.fp != null && (cert == null || !Crypto.fingerprint(cert).equals(t.fp, true))) {
            s.close(); throw PeerError(495, "forbidden", "Certificate mismatch")
        }
        return Conn(s, BufferedInputStream(s.inputStream, 16 * 1024), BufferedOutputStream(s.outputStream, 64 * 1024), cert, key(t))
    }

    private fun take(t: Target): Conn? = synchronized(pool) {
        val q = pool[key(t)] ?: return null
        while (q.isNotEmpty()) {
            val c = q.pollFirst()!!
            if (!c.socket.isClosed && !c.socket.isInputShutdown) return c
        }
        null
    }

    private fun give(c: Conn) = synchronized(pool) {
        val q = pool.getOrPut(c.key) { ArrayDeque() }
        if (q.size < 6) q.addLast(c) else try { c.socket.close() } catch (_: Exception) {}
    }

    fun dropPool(address: String? = null) = synchronized(pool) {
        val keys = pool.keys.filter { address == null || it.startsWith("$address|") }
        for (k in keys) pool.remove(k)?.forEach { try { it.socket.close() } catch (_: Exception) {} }
    }

    /**
     * Sends one request. [pathAndQuery] starts with "/v1/". [extraHeaders] are copied (Authorization is added
     * from the target token). The response body must be closed by the caller.
     */
    fun request(
        t: Target, method: String, pathAndQuery: String,
        extraHeaders: Map<String, String> = emptyMap(),
        body: InputStream? = null, bodyLength: Long = -1,
        readTimeoutMs: Int = 60_000,
    ): PeerResponse {
        val reusable = body == null || bodyLength == 0L
        if (reusable) {
            val c = take(t)
            if (c != null) {
                try { return exchange(c, t, method, pathAndQuery, extraHeaders, null, 0, readTimeoutMs) } catch (e: IOException) {
                    try { c.socket.close() } catch (_: Exception) {}
                }
            }
        }
        return exchange(connect(t), t, method, pathAndQuery, extraHeaders, body, bodyLength, readTimeoutMs)
    }

    private fun exchange(
        c: Conn, t: Target, method: String, pathAndQuery: String, extra: Map<String, String>,
        body: InputStream?, bodyLength: Long, readTimeoutMs: Int,
    ): PeerResponse {
        c.socket.soTimeout = readTimeoutMs
        val sb = StringBuilder()
        sb.append(method).append(' ').append(pathAndQuery).append(" HTTP/1.1\r\n")
        sb.append("Host: ").append(hostHeader(t.address, t.port)).append("\r\n")
        sb.append("User-Agent: DevCon-Android\r\n")
        if (t.token != null) sb.append("Authorization: Bearer ").append(t.token).append("\r\n")
        for ((k, v) in extra) {
            val lk = k.lowercase()
            if (lk in setOf("host", "authorization", "content-length", "transfer-encoding", "connection")) continue
            sb.append(k).append(": ").append(v.replace("\r", "").replace("\n", "")).append("\r\n")
        }
        val chunked = body != null && bodyLength < 0
        when {
            body == null -> if (method == "POST" || method == "PUT") sb.append("Content-Length: 0\r\n")
            chunked -> sb.append("Transfer-Encoding: chunked\r\n")
            else -> sb.append("Content-Length: ").append(bodyLength).append("\r\n")
        }
        sb.append("Connection: keep-alive\r\n\r\n")
        c.output.write(sb.toString().toByteArray(Charsets.UTF_8))
        if (body != null) {
            val target: OutputStream = if (chunked) org.selfhosted.devcon.net.ChunkedOutputStream(c.output) else c.output
            val buf = ByteArray(256 * 1024)
            var left = if (chunked) Long.MAX_VALUE else bodyLength
            while (left > 0) {
                val n = body.read(buf, 0, minOf(buf.size.toLong(), left).toInt())
                if (n < 0) break
                target.write(buf, 0, n)
                left -= n
            }
            if (chunked) (target as org.selfhosted.devcon.net.ChunkedOutputStream).finish()
        }
        c.output.flush()

        var status = 0
        var headers = LinkedHashMap<String, String>()
        while (true) {
            val line = Http.readLine(c.input) ?: throw IOException("connection closed by peer")
            val parts = line.split(' ', limit = 3)
            status = parts.getOrNull(1)?.toIntOrNull() ?: throw IOException("bad status line")
            headers = Http.readHeaders(c.input)
            if (status != 100) break
        }
        val closeAfter = headers["connection"]?.contains("close", true) == true
        val raw: InputStream = when {
            status == 101 -> c.input
            method == "HEAD" || status == 204 || status == 304 -> BoundedInputStream(c.input, 0)
            headers["transfer-encoding"]?.contains("chunked", true) == true -> ChunkedInputStream(c.input)
            headers["content-length"] != null -> BoundedInputStream(c.input, headers["content-length"]!!.toLong())
            else -> c.input // until close
        }
        val canReuse = !closeAfter && status != 101 && (raw is BoundedInputStream || raw is ChunkedInputStream)
        val wrapped = object : FilterInputStream(raw) {
            var done = false
            override fun close() {
                if (done) return
                done = true
                if (!canReuse) { try { c.socket.close() } catch (_: Exception) {}; return }
                // Drain small remainders and recycle; otherwise close.
                val left = (raw as? BoundedInputStream)?.left ?: 0L
                if (left > 256 * 1024) { try { c.socket.close() } catch (_: Exception) {}; return }
                try { raw.close(); give(c) } catch (e: Exception) { try { c.socket.close() } catch (_: Exception) {} }
            }
        }
        return PeerResponse(status, headers, wrapped, c.serverCert)
    }

    /** JSON request helper. Throws [PeerError] for non-2xx with the host's {error, code}. */
    fun json(t: Target, method: String, path: String, body: JSONObject? = null, readTimeoutMs: Int = 30_000): Any {
        val bytes = body?.toString()?.toByteArray(Charsets.UTF_8)
        val r = request(t, method, path,
            if (bytes != null) mapOf("Content-Type" to "application/json") else emptyMap(),
            bytes?.inputStream(), bytes?.size?.toLong() ?: -1, readTimeoutMs)
        val text = r.text()
        val parsed: Any = try { if (text.isBlank()) JSONObject() else JSONTokener(text).nextValue() } catch (e: Exception) { text }
        if (r.status !in 200..299) {
            val o = parsed as? JSONObject
            throw PeerError(r.status, o?.optString("code")?.ifEmpty { null } ?: "http_${r.status}",
                o?.optString("error")?.ifEmpty { null } ?: "HTTP ${r.status}")
        }
        return parsed
    }

    fun obj(t: Target, method: String, path: String, body: JSONObject? = null, readTimeoutMs: Int = 30_000): JSONObject =
        json(t, method, path, body, readTimeoutMs) as? JSONObject ?: JSONObject()

    fun arr(t: Target, method: String, path: String): JSONArray = json(t, method, path) as? JSONArray ?: JSONArray()
}

fun InputStream.readBytesLimited(max: Int): ByteArray {
    val out = java.io.ByteArrayOutputStream()
    val buf = ByteArray(8192)
    while (true) {
        val n = read(buf)
        if (n < 0) break
        out.write(buf, 0, n)
        if (out.size() > max) throw IOException("response too large")
    }
    return out.toByteArray()
}
