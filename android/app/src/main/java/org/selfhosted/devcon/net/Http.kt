package org.selfhosted.devcon.net

import java.io.ByteArrayOutputStream
import java.io.FilterInputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.Socket
import java.net.URLDecoder
import java.net.URLEncoder
import java.security.cert.X509Certificate
import org.json.JSONArray
import org.json.JSONObject

class HttpException(val status: Int, val code: String, message: String) : Exception(message)

class Request(
    val method: String,
    val target: String,
    val path: String,
    val query: Map<String, String>,
    val headers: Map<String, String>,
    val body: InputStream,
    val socket: Socket,
    val clientFp: String,
    val clientCert: X509Certificate?,
    val remote: String,
) {
    /** Filled by the router once authorised. */
    var clientName: String = "unpaired"
    var sessionToken: String? = null
    var auditTarget: String = ""

    fun header(name: String): String? = headers[name.lowercase()]
    val contentLength: Long get() = header("content-length")?.toLongOrNull() ?: -1L
    fun q(name: String): String? = query[name]
    fun qLong(name: String): Long? = query[name]?.toLongOrNull()
    fun qInt(name: String, def: Int): Int = query[name]?.toIntOrNull() ?: def

    fun bodyBytes(max: Int = 1 shl 20): ByteArray {
        val out = ByteArrayOutputStream()
        val buf = ByteArray(8192)
        while (true) {
            val n = body.read(buf)
            if (n < 0) break
            out.write(buf, 0, n)
            if (out.size() > max) throw HttpException(413, "forbidden", "Request body too large")
        }
        return out.toByteArray()
    }

    fun json(): JSONObject {
        val b = bodyBytes()
        if (b.isEmpty()) return JSONObject()
        return try { JSONObject(String(b, Charsets.UTF_8)) } catch (e: Exception) {
            throw HttpException(400, "forbidden", "Invalid JSON body")
        }
    }
}

class Response(var status: Int = 200) {
    val headers = LinkedHashMap<String, String>()
    var body: ByteArray? = null
    var stream: InputStream? = null
    /** Length of [stream]; -1 = unknown (sent chunked). */
    var length: Long = -1
    /** WebSocket handler; when set the server writes [status] 101 + headers and hands over the socket. */
    var upgrade: ((Socket, InputStream, OutputStream) -> Unit)? = null

    companion object {
        fun json(obj: Any?, status: Int = 200): Response = Response(status).apply {
            val s = when (obj) {
                null -> "{}"
                is JSONObject, is JSONArray -> obj.toString()
                else -> JSONObject.wrap(obj)?.toString() ?: "null"
            }
            body = s.toByteArray(Charsets.UTF_8)
            headers["Content-Type"] = "application/json; charset=utf-8"
        }

        fun error(status: Int, code: String, message: String): Response =
            json(JSONObject().put("error", message).put("code", code), status)

        fun bytes(data: ByteArray, mime: String, status: Int = 200): Response = Response(status).apply {
            body = data
            headers["Content-Type"] = mime
        }

        fun empty(status: Int = 204): Response = Response(status)
    }
}

object Http {
    fun readLine(input: InputStream, max: Int = 16384): String? {
        val sb = StringBuilder()
        while (true) {
            val c = input.read()
            if (c < 0) return if (sb.isEmpty()) null else sb.toString()
            if (c == '\n'.code) {
                if (sb.isNotEmpty() && sb[sb.length - 1] == '\r') sb.setLength(sb.length - 1)
                return sb.toString()
            }
            sb.append(c.toChar())
            if (sb.length > max) throw IOException("line too long")
        }
    }

    /** Reads header lines until the blank line; keys lower-cased. */
    fun readHeaders(input: InputStream): LinkedHashMap<String, String> {
        val h = LinkedHashMap<String, String>()
        var count = 0
        while (true) {
            val line = readLine(input) ?: throw IOException("eof in headers")
            if (line.isEmpty()) return h
            if (++count > 100) throw IOException("too many headers")
            val i = line.indexOf(':')
            if (i <= 0) continue
            val k = line.substring(0, i).trim().lowercase()
            val v = line.substring(i + 1).trim()
            h[k] = h[k]?.let { "$it, $v" } ?: v
        }
    }

    fun decode(s: String): String = try { URLDecoder.decode(s.replace("+", "%2B"), "UTF-8") } catch (e: Exception) { s }
    fun encode(s: String): String = URLEncoder.encode(s, "UTF-8").replace("+", "%20")

    fun parseQuery(q: String?): Map<String, String> {
        val m = LinkedHashMap<String, String>()
        if (q.isNullOrEmpty()) return m
        for (part in q.split('&')) {
            if (part.isEmpty()) continue
            val i = part.indexOf('=')
            if (i < 0) m[decode(part)] = "" else m[decode(part.substring(0, i))] = decode(part.substring(i + 1).replace("+", " "))
        }
        return m
    }

    fun bodyStream(input: InputStream, headers: Map<String, String>): InputStream {
        val te = headers["transfer-encoding"]
        if (te != null && te.contains("chunked", true)) return ChunkedInputStream(input)
        val len = headers["content-length"]?.toLongOrNull() ?: 0L
        return BoundedInputStream(input, len)
    }

    fun statusText(code: Int): String = when (code) {
        101 -> "Switching Protocols"; 200 -> "OK"; 201 -> "Created"; 202 -> "Accepted"; 204 -> "No Content"
        206 -> "Partial Content"; 304 -> "Not Modified"; 400 -> "Bad Request"; 401 -> "Unauthorized"
        403 -> "Forbidden"; 404 -> "Not Found"; 405 -> "Method Not Allowed"; 409 -> "Conflict"
        413 -> "Payload Too Large"; 416 -> "Range Not Satisfiable"; 423 -> "Locked"; 429 -> "Too Many Requests"
        500 -> "Internal Server Error"; 501 -> "Not Implemented"; 502 -> "Bad Gateway"; 503 -> "Service Unavailable"
        else -> "Status"
    }

    /** Writes a full response. Returns false if the connection must be closed afterwards. */
    fun write(out: OutputStream, r: Response, headOnly: Boolean, keepAlive: Boolean): Boolean {
        val sb = StringBuilder()
        sb.append("HTTP/1.1 ").append(r.status).append(' ').append(statusText(r.status)).append("\r\n")
        var chunked = false
        val body = r.body
        val stream = r.stream
        if (r.status != 101) {
            when {
                body != null -> r.headers["Content-Length"] = body.size.toString()
                stream != null && r.length >= 0 -> r.headers["Content-Length"] = r.length.toString()
                stream != null -> { r.headers["Transfer-Encoding"] = "chunked"; chunked = true }
                else -> r.headers["Content-Length"] = "0"
            }
            r.headers["Connection"] = if (keepAlive) "keep-alive" else "close"
            if (!r.headers.containsKey("Cache-Control")) r.headers["Cache-Control"] = "no-store"
        }
        for ((k, v) in r.headers) sb.append(k).append(": ").append(v.replace("\r", "").replace("\n", "")).append("\r\n")
        sb.append("\r\n")
        out.write(sb.toString().toByteArray(Charsets.UTF_8))
        try {
            if (!headOnly) {
                if (body != null) out.write(body)
                else if (stream != null) {
                    val target = if (chunked) ChunkedOutputStream(out) else out
                    val buf = ByteArray(64 * 1024)
                    var remaining = if (chunked) Long.MAX_VALUE else r.length
                    while (remaining > 0) {
                        val n = stream.read(buf, 0, minOf(buf.size.toLong(), remaining).toInt())
                        if (n < 0) break
                        target.write(buf, 0, n)
                        remaining -= n
                    }
                    if (chunked) (target as ChunkedOutputStream).finish()
                    if (!chunked && remaining > 0) { out.flush(); return false }
                }
            }
        } finally {
            try { stream?.close() } catch (_: Exception) {}
        }
        out.flush()
        return keepAlive
    }

    /**
     * Builds a 200/206 response for [total] bytes with Range support. [open] returns a stream positioned at offset.
     */
    fun ranged(req: Request?, rangeHeader: String?, total: Long, mime: String, fileName: String?, open: (Long) -> InputStream): Response {
        var start = 0L
        var end = total - 1
        var partial = false
        val range = rangeHeader ?: req?.header("range")
        if (range != null && range.startsWith("bytes=") && !range.contains(',') && total > 0) {
            val spec = range.substring(6).trim()
            val dash = spec.indexOf('-')
            if (dash >= 0) {
                val a = spec.substring(0, dash).trim()
                val b = spec.substring(dash + 1).trim()
                if (a.isEmpty()) {
                    val suffix = b.toLongOrNull() ?: 0L
                    start = maxOf(0L, total - suffix)
                } else {
                    start = a.toLongOrNull() ?: 0L
                    if (b.isNotEmpty()) end = minOf(total - 1, b.toLongOrNull() ?: (total - 1))
                }
                if (start >= total || start > end) {
                    return Response.error(416, "not_found", "Range not satisfiable").apply {
                        headers["Content-Range"] = "bytes */$total"
                    }
                }
                partial = true
            }
        }
        val r = Response(if (partial) 206 else 200)
        r.headers["Content-Type"] = mime
        r.headers["Accept-Ranges"] = "bytes"
        if (partial) r.headers["Content-Range"] = "bytes $start-$end/$total"
        if (fileName != null) {
            val ascii = fileName.replace(Regex("[^\\x20-\\x7e]"), "_").replace("\"", "'")
            r.headers["Content-Disposition"] = "inline; filename=\"$ascii\"; filename*=UTF-8''${encode(fileName)}"
        }
        r.length = if (total <= 0) 0 else end - start + 1
        r.stream = open(start)
        return r
    }
}

class BoundedInputStream(input: InputStream, private var remaining: Long) : FilterInputStream(input) {
    override fun read(): Int {
        if (remaining <= 0) return -1
        val c = super.read()
        if (c >= 0) remaining--
        return c
    }
    override fun read(b: ByteArray, off: Int, len: Int): Int {
        if (remaining <= 0) return -1
        val n = super.read(b, off, minOf(len.toLong(), remaining).toInt())
        if (n > 0) remaining -= n
        if (n < 0) remaining = 0
        return n
    }
    override fun available(): Int = minOf(super.available().toLong(), remaining).toInt()
    override fun close() { drain() }
    /** Consumes the rest so the connection can be reused. */
    fun drain() {
        val buf = ByteArray(8192)
        while (remaining > 0 && read(buf) >= 0) { /* skip */ }
    }
    val left: Long get() = remaining
}

class ChunkedInputStream(private val input: InputStream) : InputStream() {
    private var left = 0L
    private var done = false
    private fun next(): Boolean {
        if (done) return false
        if (left == 0L) {
            val line = Http.readLine(input) ?: throw IOException("eof in chunk")
            val size = line.substringBefore(';').trim().toLong(16)
            if (size == 0L) {
                while (true) { val t = Http.readLine(input) ?: break; if (t.isEmpty()) break }
                done = true
                return false
            }
            left = size
        }
        return true
    }
    override fun read(): Int {
        val b = ByteArray(1)
        return if (read(b, 0, 1) <= 0) -1 else (b[0].toInt() and 0xff)
    }
    override fun read(b: ByteArray, off: Int, len: Int): Int {
        if (!next()) return -1
        val n = input.read(b, off, minOf(len.toLong(), left).toInt())
        if (n < 0) throw IOException("eof in chunk")
        left -= n
        if (left == 0L) Http.readLine(input)
        return n
    }
    override fun close() {
        val buf = ByteArray(8192)
        while (read(buf, 0, buf.size) >= 0) { /* drain */ }
    }
}

class ChunkedOutputStream(private val out: OutputStream) : OutputStream() {
    override fun write(b: Int) = write(byteArrayOf(b.toByte()), 0, 1)
    override fun write(b: ByteArray, off: Int, len: Int) {
        if (len == 0) return
        out.write((Integer.toHexString(len) + "\r\n").toByteArray())
        out.write(b, off, len)
        out.write("\r\n".toByteArray())
    }
    fun finish() {
        out.write("0\r\n\r\n".toByteArray())
        out.flush()
    }
    override fun flush() = out.flush()
}
