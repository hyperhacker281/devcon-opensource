package org.selfhosted.devcon.host

import android.util.Log
import org.selfhosted.devcon.identity.Identity
import org.selfhosted.devcon.net.Http
import org.selfhosted.devcon.net.Request
import org.selfhosted.devcon.net.Response
import org.selfhosted.devcon.net.Tailnet
import org.selfhosted.devcon.util.Crypto
import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.InputStream
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.SocketTimeoutException
import java.security.cert.X509Certificate
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicInteger
import javax.net.ssl.SSLServerSocket
import javax.net.ssl.SSLSocket

/**
 * HTTPS (HTTP/1.1 + WebSocket) server on port 47100, bound ONLY to the Tailscale addresses (§1.1, §2).
 * Mutual TLS 1.3; the client certificate fingerprint is handed to the router for authorisation.
 */
class HostServer {
    companion object {
        const val PORT = 47100
        private const val TAG = "DevCon/Server"
        private const val MAX_CONNECTIONS = 64

        /** Open connections → client certificate fingerprint, so the owner can drop one client (host.disconnect). */
        private val conns = java.util.concurrent.ConcurrentHashMap<SSLSocket, String>()

        /** Closes every open connection (HTTP and WebSocket) from the client with fingerprint [fp]. */
        fun closeClient(fp: String) {
            for ((sock, f) in conns.entries.toList()) if (f == fp) {
                conns.remove(sock)
                try { sock.close() } catch (_: Exception) {}
            }
        }
    }

    private val listeners = ArrayList<SSLServerSocket>()
    @Volatile private var bound: List<InetAddress> = emptyList()
    private val pool = Executors.newCachedThreadPool { r -> Thread(r, "devcon-conn").apply { isDaemon = true } }
    private val open = AtomicInteger()

    @Synchronized
    fun boundAddresses(): List<String> = bound.map { Tailnet.show(it) }

    /** (Re)binds to the current tailnet addresses. Returns true while listening. */
    @Synchronized
    fun rebind(): Boolean {
        val want = Tailnet.addresses()
        if (want.map { it.hostAddress } == bound.map { it.hostAddress } && listeners.all { !it.isClosed } && listeners.isNotEmpty()) return true
        stopListeners()
        if (want.isEmpty()) {
            Log.i(TAG, "no Tailscale address - not listening")
            return false
        }
        val ctx = Identity.serverContext()
        val ok = ArrayList<InetAddress>()
        for (addr in want) {
            try {
                val ss = ctx.serverSocketFactory.createServerSocket() as SSLServerSocket
                ss.reuseAddress = true
                ss.bind(InetSocketAddress(addr, PORT), 50)
                ss.needClientAuth = true
                ss.enabledProtocols = arrayOf("TLSv1.3")
                listeners.add(ss)
                ok.add(addr)
                Thread({ acceptLoop(ss) }, "devcon-accept").apply { isDaemon = true }.start()
                Log.i(TAG, "listening on ${Tailnet.show(addr)}:$PORT")
            } catch (e: Exception) {
                Log.w(TAG, "bind ${Tailnet.show(addr)} failed: $e")
            }
        }
        bound = ok
        return ok.isNotEmpty()
    }

    @Synchronized
    fun stop() = stopListeners()

    private fun stopListeners() {
        for (l in listeners) try { l.close() } catch (_: Exception) {}
        listeners.clear()
        bound = emptyList()
    }

    private fun acceptLoop(ss: SSLServerSocket) {
        while (!ss.isClosed) {
            val s = try { ss.accept() as SSLSocket } catch (e: Exception) { break }
            // Defence in depth (the listener is bound to the tailnet address anyway): the peer must be in the tailnet
            // ranges AND the connection must have arrived on our address of the VPN (tun) interface - a carrier CGNAT
            // 100.64/10 address on the mobile interface is not the tailnet.
            val local = s.localAddress
            val onVpn = local != null && bound.any { Tailnet.show(it) == Tailnet.show(local) } && Tailnet.isOwnVpnAddress(local)
            if (!Tailnet.isTailnet(s.inetAddress) || !onVpn || open.get() >= MAX_CONNECTIONS) {
                try { s.close() } catch (_: Exception) {}
                continue
            }
            // remembered so this phone's "Add device" can offer tailnet devices that reach it (e.g. the laptop)
            Tailnet.noteSeen(s.inetAddress)
            open.incrementAndGet()
            pool.execute {
                try { handle(s) } catch (e: Exception) { Log.d(TAG, "conn: $e") } finally {
                    open.decrementAndGet()
                    conns.remove(s)
                    try { s.close() } catch (_: Exception) {}
                }
            }
        }
    }

    private fun handle(sock: SSLSocket) {
        sock.soTimeout = 30_000
        sock.startHandshake()
        val cert = sock.session.peerCertificates.firstOrNull() as? X509Certificate ?: return
        val fp = Crypto.fingerprint(cert)
        conns[sock] = fp
        val remote = Tailnet.show(sock.inetAddress)
        val input = BufferedInputStream(sock.inputStream, 16 * 1024)
        val output = BufferedOutputStream(sock.outputStream, 64 * 1024)
        while (!sock.isClosed) {
            val line = try { Http.readLine(input) } catch (e: SocketTimeoutException) { null } ?: return
            if (line.isEmpty()) continue
            val parts = line.split(' ')
            if (parts.size < 3) return
            val method = parts[0].uppercase()
            val target = parts[1]
            val headers = Http.readHeaders(input)
            val qi = target.indexOf('?')
            val rawPath = if (qi >= 0) target.substring(0, qi) else target
            val path = Http.decode(rawPath)
            val query = Http.parseQuery(if (qi >= 0) target.substring(qi + 1) else null)
            val body: InputStream = Http.bodyStream(input, headers)
            val req = Request(method, target, path, query, headers, body, sock, fp, cert, remote)
            if (headers["expect"]?.equals("100-continue", true) == true) {
                output.write("HTTP/1.1 100 Continue\r\n\r\n".toByteArray()); output.flush()
            }
            val resp = Router.handle(req)
            val keepAlive = !(headers["connection"]?.contains("close", true) ?: false) && resp.upgrade == null
            if (resp.upgrade != null && resp.status == 101) {
                Http.write(output, resp, headOnly = true, keepAlive = false)
                sock.soTimeout = 0
                resp.upgrade!!.invoke(sock, input, output)
                return
            }
            val again = Http.write(output, resp, method == "HEAD", keepAlive)
            // Reuse the connection only if the unread body is small enough to drain.
            if (body is org.selfhosted.devcon.net.BoundedInputStream && body.left > 1_000_000) return
            if (body is org.selfhosted.devcon.net.ChunkedInputStream && resp.status >= 400) return
            try { body.close() } catch (_: Exception) { return }
            if (!again) return
        }
    }

    fun isListening(): Boolean = synchronized(this) { listeners.any { !it.isClosed } }
}

/** Convenience for handlers. */
fun ok(obj: Any? = null): Response = Response.json(obj ?: org.json.JSONObject().put("ok", true))
