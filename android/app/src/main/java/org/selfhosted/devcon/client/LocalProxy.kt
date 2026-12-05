package org.selfhosted.devcon.client

import android.util.Log
import org.selfhosted.devcon.net.Http
import org.selfhosted.devcon.net.Response
import org.selfhosted.devcon.util.Crypto
import org.json.JSONObject
import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.InputStream
import java.io.OutputStream
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.util.concurrent.Executors

/**
 * §6 local proxy: http://127.0.0.1:<port>/p/<deviceId>/<v1 path> → peer over mutual TLS (pinned) with the
 * session token added. Binds 127.0.0.1 only; requires the per-launch secret (X-DevCon-Local or ?k=).
 * WebSocket upgrades (/v1/ws, /v1/screen) are tunnelled byte-for-byte after the handshake.
 */
object LocalProxy {
    private const val TAG = "DevCon/Proxy"
    const val ORIGIN = "https://appassets.androidplatform.net"

    val secret: String = Crypto.b64url(Crypto.randomBytes(24))
    @Volatile var port: Int = 0
        private set
    private var server: ServerSocket? = null
    private val pool = Executors.newCachedThreadPool { r -> Thread(r, "devcon-proxy").apply { isDaemon = true } }

    val base: String get() = "http://127.0.0.1:$port"

    @Synchronized
    fun start() {
        if (server != null && !server!!.isClosed) return
        val ss = ServerSocket(0, 50, InetAddress.getByName("127.0.0.1"))
        server = ss
        port = ss.localPort
        Thread({
            while (!ss.isClosed) {
                val s = try { ss.accept() } catch (e: Exception) { break }
                pool.execute { try { handle(s) } catch (e: Exception) { Log.d(TAG, "conn: $e") } finally { try { s.close() } catch (_: Exception) {} } }
            }
        }, "devcon-proxy-accept").apply { isDaemon = true }.start()
    }

    private fun cors(r: Response, origin: String?) {
        if (origin == ORIGIN) {
            r.headers["Access-Control-Allow-Origin"] = ORIGIN
            r.headers["Access-Control-Expose-Headers"] = "Content-Length, Content-Range, Content-Disposition, Content-Type, Accept-Ranges"
            r.headers["Vary"] = "Origin"
        }
    }

    private fun handle(sock: Socket) {
        sock.soTimeout = 120_000
        val input = BufferedInputStream(sock.getInputStream(), 16 * 1024)
        val output = BufferedOutputStream(sock.getOutputStream(), 64 * 1024)
        while (!sock.isClosed) {
            val line = Http.readLine(input) ?: return
            if (line.isEmpty()) continue
            val parts = line.split(' ')
            if (parts.size < 3) return
            val method = parts[0].uppercase()
            val target = parts[1]
            val headers = Http.readHeaders(input)
            val origin = headers["origin"]
            val body = Http.bodyStream(input, headers)

            if (method == "OPTIONS") {
                val r = Response(204)
                if (origin == ORIGIN) {
                    cors(r, origin)
                    r.headers["Access-Control-Allow-Methods"] = "GET, HEAD, POST, PUT, DELETE, OPTIONS"
                    r.headers["Access-Control-Allow-Headers"] = headers["access-control-request-headers"] ?: "*"
                    r.headers["Access-Control-Allow-Private-Network"] = "true"
                    r.headers["Access-Control-Max-Age"] = "600"
                }
                Http.write(output, r, false, true)
                continue
            }
            // Only our own page (or no origin: <img>/<video>/downloads from the WebView) may use the proxy.
            if (origin != null && origin != ORIGIN) { Http.write(output, Response.error(403, "forbidden", "Bad origin"), false, false); return }

            val qi = target.indexOf('?')
            val path = if (qi >= 0) target.substring(0, qi) else target
            val query = if (qi >= 0) target.substring(qi + 1) else ""
            val params = query.split('&').filter { it.isNotEmpty() }
            val k = params.firstOrNull { it.startsWith("k=") }?.substring(2)?.let { Http.decode(it) }
            val given = headers["x-devcon-local"] ?: k
            if (given == null || !java.security.MessageDigest.isEqual(given.toByteArray(), secret.toByteArray())) {
                Http.write(output, Response.error(403, "forbidden", "Missing local secret").also { cors(it, origin) }, false, false)
                return
            }
            if (!path.startsWith("/p/")) {
                Http.write(output, Response.error(404, "not_found", "Not found").also { cors(it, origin) }, false, true)
                continue
            }
            val id = path.removePrefix("/p/").substringBefore('/')
            val v1 = "/" + path.removePrefix("/p/$id/")
            val fwdQuery = params.filter { !it.startsWith("k=") }.joinToString("&")
            val pathAndQuery = if (fwdQuery.isEmpty()) v1 else "$v1?$fwdQuery"

            val t = try { Peers.target(id) } catch (e: PeerError) {
                Http.write(output, Response.error(404, "not_found", "Unknown device").also { cors(it, origin) }, false, true)
                continue
            }

            if (headers["upgrade"]?.equals("websocket", true) == true) {
                tunnelWebSocket(t, pathAndQuery, headers, input, output)
                return
            }

            val fwd = LinkedHashMap<String, String>()
            for (h in listOf("content-type", "range", "x-offset", "accept", "if-range")) headers[h]?.let { fwd[h] = it }
            val len = headers["content-length"]?.toLongOrNull() ?: if (headers["transfer-encoding"] != null) -1L else 0L
            val resp = try {
                PeerClient.request(t, method, pathAndQuery, fwd, if (len != 0L) body else null, len,
                    if (v1 == "/v1/pair") 40_000 else 120_000)
            } catch (e: PeerError) {
                Http.write(output, Response.error(e.status.coerceIn(400, 599), e.code, e.message ?: "Error").also { cors(it, origin) }, false, false)
                return
            } catch (e: Exception) {
                Http.write(output, Response.error(502, "unreachable", "Device not reachable: ${e.message ?: e.javaClass.simpleName}").also { cors(it, origin) }, false, false)
                return
            }
            if (resp.status == 401) Peers.forgetSession(id)
            val r = Response(resp.status)
            for (h in listOf("content-type", "content-range", "accept-ranges", "content-disposition", "cache-control")) {
                resp.headers[h]?.let { r.headers[h.split('-').joinToString("-") { p -> p.replaceFirstChar { c -> c.uppercase() } }] = it }
            }
            cors(r, origin)
            val cl = resp.headers["content-length"]?.toLongOrNull()
            r.stream = resp.body
            r.length = cl ?: -1
            val keep = Http.write(output, r, method == "HEAD", headers["connection"]?.contains("close", true) != true)
            if (!keep) return
            if (len != 0L) try { body.close() } catch (_: Exception) { return }
        }
    }

    private fun tunnelWebSocket(t: Target, pathAndQuery: String, headers: Map<String, String>, input: InputStream, output: OutputStream) {
        val conn = try { PeerClient.connect(t) } catch (e: Exception) {
            Http.write(output, Response.error(502, "unreachable", "Device not reachable"), false, false); return
        }
        try {
            val sb = StringBuilder()
            sb.append("GET ").append(pathAndQuery).append(" HTTP/1.1\r\n")
            sb.append("Host: ").append(PeerClient.hostHeader(t.address, t.port)).append("\r\n")
            sb.append("Upgrade: websocket\r\nConnection: Upgrade\r\n")
            sb.append("Sec-WebSocket-Key: ").append(headers["sec-websocket-key"] ?: "").append("\r\n")
            sb.append("Sec-WebSocket-Version: ").append(headers["sec-websocket-version"] ?: "13").append("\r\n")
            headers["sec-websocket-protocol"]?.let { sb.append("Sec-WebSocket-Protocol: ").append(it).append("\r\n") }
            if (t.token != null) sb.append("Authorization: Bearer ").append(t.token).append("\r\n")
            sb.append("\r\n")
            conn.output.write(sb.toString().toByteArray()); conn.output.flush()
            conn.socket.soTimeout = 30_000
            // Relay the host's handshake response verbatim.
            val status = Http.readLine(conn.input) ?: throw java.io.IOException("no response")
            val rh = Http.readHeaders(conn.input)
            val out = StringBuilder(status).append("\r\n")
            for ((k, v) in rh) out.append(k).append(": ").append(v).append("\r\n")
            out.append("\r\n")
            output.write(out.toString().toByteArray()); output.flush()
            if (status.split(' ').getOrNull(1) != "101") {
                val n = rh["content-length"]?.toIntOrNull() ?: 0
                if (n in 1..65536) { val b = ByteArray(n); AdbSafe.readFully(conn.input, b); output.write(b); output.flush() }
                return
            }
            conn.socket.soTimeout = 0
            val up = Thread {
                try {
                    val b = ByteArray(16 * 1024)
                    while (true) {
                        val n = input.read(b)
                        if (n < 0) break
                        conn.output.write(b, 0, n); conn.output.flush()
                    }
                } catch (_: Exception) {}
                try { conn.socket.close() } catch (_: Exception) {}
            }
            up.isDaemon = true
            up.start()
            // Flush every chunk immediately: frames must not sit in buffers.
            val buf = ByteArray(64 * 1024)
            try {
                while (true) {
                    val n = conn.input.read(buf)
                    if (n < 0) break
                    output.write(buf, 0, n); output.flush()
                }
            } catch (_: Exception) {}
        } finally {
            try { conn.socket.close() } catch (_: Exception) {}
        }
    }

    /** Info injected into the page: base URL + secret. */
    fun info(): JSONObject = JSONObject().put("base", base).put("port", port).put("secret", secret)
}

private object AdbSafe {
    fun readFully(input: InputStream, b: ByteArray) {
        var o = 0
        while (o < b.size) { val n = input.read(b, o, b.size - o); if (n < 0) return; o += n }
    }
}
