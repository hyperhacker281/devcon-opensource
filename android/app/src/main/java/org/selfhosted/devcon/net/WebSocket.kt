package org.selfhosted.devcon.net

import android.util.Base64
import java.io.ByteArrayOutputStream
import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.Socket
import java.security.MessageDigest

/** Server-side RFC 6455 connection (frames from clients are masked; ours are not). */
class WsConn(val socket: Socket, private val input: InputStream, private val output: OutputStream) {
    class Message(val text: Boolean, val data: ByteArray) {
        fun string() = String(data, Charsets.UTF_8)
    }

    @Volatile var closed = false
        private set

    companion object {
        private const val GUID = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"
        const val MAX_MESSAGE = 4 shl 20

        fun acceptKey(key: String): String {
            val sha = MessageDigest.getInstance("SHA-1").digest((key.trim() + GUID).toByteArray(Charsets.US_ASCII))
            return Base64.encodeToString(sha, Base64.NO_WRAP)
        }

        fun isUpgrade(req: Request): Boolean =
            req.header("upgrade")?.equals("websocket", true) == true && req.header("sec-websocket-key") != null

        /** 101 response for [req]; [handler] runs on the connection thread after the handshake. */
        fun upgrade(req: Request, handler: (WsConn) -> Unit): Response = Response(101).apply {
            headers["Upgrade"] = "websocket"
            headers["Connection"] = "Upgrade"
            headers["Sec-WebSocket-Accept"] = acceptKey(req.header("sec-websocket-key")!!)
            upgrade = { s, i, o ->
                val ws = WsConn(s, i, o)
                try { handler(ws) } finally { ws.close() }
            }
        }
    }

    private fun readFully(b: ByteArray) {
        var off = 0
        while (off < b.size) {
            val n = input.read(b, off, b.size - off)
            if (n < 0) throw EOFException()
            off += n
        }
    }

    /** Returns the next data message, or null when the peer closed. Handles ping/pong/close itself. */
    fun read(): Message? {
        val buf = ByteArrayOutputStream()
        var msgText = false
        var started = false
        while (true) {
            val h = ByteArray(2)
            try { readFully(h) } catch (e: IOException) { closed = true; return null }
            val fin = (h[0].toInt() and 0x80) != 0
            val op = h[0].toInt() and 0x0f
            val masked = (h[1].toInt() and 0x80) != 0
            var len = (h[1].toInt() and 0x7f).toLong()
            if (len == 126L) { val e = ByteArray(2); readFully(e); len = ((e[0].toLong() and 0xff) shl 8) or (e[1].toLong() and 0xff) }
            else if (len == 127L) { val e = ByteArray(8); readFully(e); len = 0; for (x in e) len = (len shl 8) or (x.toLong() and 0xff) }
            if (len > MAX_MESSAGE) { close(1009); return null }
            val mask = ByteArray(4)
            if (masked) readFully(mask)
            val payload = ByteArray(len.toInt())
            readFully(payload)
            if (masked) for (i in payload.indices) payload[i] = (payload[i].toInt() xor mask[i and 3].toInt()).toByte()
            when (op) {
                0x8 -> { close(1000); return null }
                0x9 -> { sendFrame(0xA, payload); continue }
                0xA -> continue
                0x1, 0x2 -> { msgText = op == 0x1; started = true; buf.reset(); buf.write(payload) }
                0x0 -> { if (!started) continue; buf.write(payload) }
                else -> { close(1002); return null }
            }
            if (buf.size() > MAX_MESSAGE) { close(1009); return null }
            if (fin) return Message(msgText, buf.toByteArray())
        }
    }

    fun sendText(s: String) = sendFrame(0x1, s.toByteArray(Charsets.UTF_8))
    fun sendBinary(b: ByteArray) = sendFrame(0x2, b)

    fun sendFrame(op: Int, payload: ByteArray, off: Int = 0, len: Int = payload.size) {
        synchronized(this) {
            if (closed && op != 0x8) throw IOException("closed")
            val header = ByteArrayOutputStream(10)
            header.write(0x80 or op)
            when {
                len < 126 -> header.write(len)
                len < 65536 -> { header.write(126); header.write(len shr 8); header.write(len and 0xff) }
                else -> { header.write(127); for (i in 7 downTo 0) header.write(((len.toLong() shr (8 * i)) and 0xff).toInt()) }
            }
            output.write(header.toByteArray())
            output.write(payload, off, len)
            output.flush()
        }
    }

    fun close(code: Int = 1000) {
        if (closed) { try { socket.close() } catch (_: Exception) {}; return }
        closed = true
        try { sendFrame(0x8, byteArrayOf((code shr 8).toByte(), code.toByte())) } catch (_: Exception) {}
        try { socket.close() } catch (_: Exception) {}
    }
}
