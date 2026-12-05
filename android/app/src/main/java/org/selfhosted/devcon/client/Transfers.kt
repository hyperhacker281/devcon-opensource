package org.selfhosted.devcon.client

import android.app.Notification
import android.app.NotificationManager
import android.content.ContentValues
import android.content.Context
import android.net.Uri
import android.os.Environment
import android.provider.MediaStore
import android.provider.OpenableColumns
import org.selfhosted.devcon.DevConApp
import org.selfhosted.devcon.R
import org.selfhosted.devcon.net.Http
import org.json.JSONObject
import java.io.FilterInputStream
import java.io.IOException
import java.io.InputStream
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicInteger

/** Downloads to Downloads/DevCon and uploads (Share → DevCon → device) with progress notifications. */
object Transfers {
    private val ids = AtomicInteger(0)
    private const val PIECE_THRESHOLD = 64L * 1024 * 1024
    private const val PIECE_SIZE = 16L * 1024 * 1024

    /** A running transfer; files.cancel {tid} flips [cancelled] and closes the stream being read. */
    private class Job {
        @Volatile var cancelled = false
        @Volatile var stream: java.io.Closeable? = null
    }
    private class Cancelled : IOException("Cancelled")
    private val jobs = ConcurrentHashMap<String, Job>()

    private fun newTid(tid: String?): String = tid?.takeIf { it.isNotBlank() } ?: ("t-" + UUID.randomUUID().toString())

    /** files.cancel: stops the transfer [tid]. Returns false if it is not running. */
    fun cancel(tid: String): Boolean {
        val j = jobs[tid] ?: return false
        j.cancelled = true
        try { j.stream?.close() } catch (_: Exception) {}
        return true
    }

    /** UI event (§6): transfer {tid, done, total, state} with state running|done|error|cancelled. */
    private fun event(tid: String, done: Long, total: Long, state: String, error: String? = null) {
        val o = JSONObject().put("tid", tid).put("done", done).put("state", state)
        if (total > 0) o.put("total", total)
        if (error != null) o.put("error", error)
        try { Bridge.emit("transfer", o) } catch (_: Exception) {}
    }

    private fun cancelledError() = PeerError(499, "aborted", "Cancelled")

    private fun notify(ctx: Context, id: Int, title: String, text: String, progress: Int?, done: Boolean) {
        val b = Notification.Builder(ctx, DevConApp.CH_TRANSFER)
            .setSmallIcon(R.drawable.ic_notif)
            .setContentTitle(title)
            .setContentText(text)
            .setOnlyAlertOnce(true)
            .setOngoing(!done)
            .setAutoCancel(done)
        if (progress != null && !done) b.setProgress(100, progress, progress < 0)
        try { ctx.getSystemService(NotificationManager::class.java).notify(id, b.build()) } catch (_: SecurityException) {}
    }

    private class Counting(input: InputStream, val total: Long, val job: Job? = null, val onProgress: (Long) -> Unit) : FilterInputStream(input) {
        var count = 0L
        private var last = 0L
        override fun read(b: ByteArray, off: Int, len: Int): Int {
            if (job?.cancelled == true) throw Cancelled()
            val n = super.read(b, off, len)
            if (n > 0) {
                count += n
                val now = System.currentTimeMillis()
                if (now - last > 500) { last = now; onProgress(count) }
            }
            return n
        }
    }

    /** files.saveAs: downloads /v1/fs/file (or any v1 path) from a peer into Downloads/DevCon. */
    fun download(ctx: Context, peerId: String, v1PathAndQuery: String, fileName: String?, tidIn: String? = null): JSONObject {
        val tid = newTid(tidIn)
        val job = Job()
        jobs[tid] = job
        try {
            return downloadJob(ctx, peerId, v1PathAndQuery, fileName, tid, job)
        } finally {
            jobs.remove(tid)
        }
    }

    private fun downloadJob(ctx: Context, peerId: String, v1PathAndQuery: String, fileName: String?, tid: String, job: Job): JSONObject {
        val nid = DevConApp.NOTIF_TRANSFER_BASE + ids.incrementAndGet() % 500
        event(tid, 0, -1, "running")
        val r = try {
            PeerClient.request(Peers.target(peerId), "GET", v1PathAndQuery, readTimeoutMs = 120_000)
        } catch (e: Exception) {
            event(tid, 0, -1, if (job.cancelled) "cancelled" else "error", e.message)
            if (job.cancelled) throw cancelledError()
            throw e
        }
        if (r.status !in 200..299) {
            val msg = try { JSONObject(r.text()).optString("error") } catch (e: Exception) { "HTTP ${r.status}" }
            event(tid, 0, -1, "error", msg.ifEmpty { "HTTP ${r.status}" })
            throw PeerError(r.status, "download_failed", msg.ifEmpty { "HTTP ${r.status}" })
        }
        job.stream = r.body
        if (job.cancelled) {
            try { r.body.close() } catch (_: Exception) {}
            event(tid, 0, -1, "cancelled")
            throw cancelledError()
        }
        val name = (fileName ?: nameFromDisposition(r.headers["content-disposition"]) ?: v1PathAndQuery.substringAfterLast('/').substringBefore('?'))
            .replace('/', '_').replace('\\', '_').ifBlank { "download" }
        val total = r.headers["content-length"]?.toLongOrNull() ?: -1
        val mime = r.headers["content-type"]?.substringBefore(';') ?: "application/octet-stream"
        val values = ContentValues().apply {
            put(MediaStore.Downloads.DISPLAY_NAME, name)
            put(MediaStore.Downloads.MIME_TYPE, mime)
            put(MediaStore.Downloads.RELATIVE_PATH, Environment.DIRECTORY_DOWNLOADS + "/DevCon")
            put(MediaStore.Downloads.IS_PENDING, 1)
        }
        val cr = ctx.contentResolver
        val uri = cr.insert(MediaStore.Downloads.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY), values)
            ?: throw PeerError(500, "unsupported", "Could not create the download")
        notify(ctx, nid, "Downloading $name", "", -1, false)
        var written = 0L
        try {
            r.body.use { body ->
                val counted = Counting(body, total, job) { n ->
                    notify(ctx, nid, "Downloading $name", humanSize(n), if (total > 0) (n * 100 / total).toInt() else -1, false)
                    event(tid, n, total, "running")
                }
                cr.openOutputStream(uri)!!.use { out -> counted.copyTo(out, 256 * 1024) }
                if (job.cancelled) throw Cancelled()
                written = counted.count
            }
            cr.update(uri, ContentValues().apply { put(MediaStore.Downloads.IS_PENDING, 0) }, null, null)
        } catch (e: Exception) {
            try { cr.delete(uri, null, null) } catch (_: Exception) {}
            if (job.cancelled) {
                notify(ctx, nid, "Download cancelled", name, null, true)
                event(tid, 0, total, "cancelled")
                throw cancelledError()
            }
            notify(ctx, nid, "Download failed", name, null, true)
            event(tid, 0, total, "error", e.message)
            throw e
        }
        notify(ctx, nid, "Downloaded $name", "Downloads/DevCon", null, true)
        event(tid, written, if (total > 0) total else written, "done")
        return JSONObject().put("ok", true).put("tid", tid).put("name", name).put("uri", uri.toString()).put("folder", "Download/DevCon")
    }

    private fun nameFromDisposition(cd: String?): String? {
        if (cd == null) return null
        Regex("filename\\*=UTF-8''([^;]+)").find(cd)?.let { return Http.decode(it.groupValues[1]) }
        Regex("filename=\"([^\"]+)\"").find(cd)?.let { return it.groupValues[1] }
        return null
    }

    fun humanSize(n: Long): String = when {
        n >= 1L shl 30 -> "%.1f GB".format(n / (1024.0 * 1024 * 1024))
        n >= 1L shl 20 -> "%.1f MB".format(n / (1024.0 * 1024))
        n >= 1024 -> "%.0f KB".format(n / 1024.0)
        else -> "$n B"
    }

    fun joinRemote(folder: String, name: String): String {
        val win = folder.contains('\\') || Regex("^[A-Za-z]:").containsMatchIn(folder)
        val sep = if (win) "\\" else "/"
        return if (folder.endsWith(sep)) folder + name else folder + sep + name
    }

    private fun queryName(ctx: Context, uri: Uri): Pair<String, Long> {
        var name = uri.lastPathSegment ?: "file"
        var size = -1L
        try {
            ctx.contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE), null, null, null)?.use {
                if (it.moveToFirst()) {
                    if (!it.isNull(0)) name = it.getString(0)
                    if (!it.isNull(1)) size = it.getLong(1)
                }
            }
        } catch (_: Exception) {}
        return name.replace('/', '_').replace('\\', '_') to size
    }

    /** Uploads [uri] into [folder] on the peer. Picks "name (1).ext" if the file exists. */
    fun upload(ctx: Context, peerId: String, folder: String, uri: Uri, tidIn: String? = null): String {
        val tid = newTid(tidIn)
        val job = Job()
        jobs[tid] = job
        try {
            return uploadJob(ctx, peerId, folder, uri, tid, job)
        } finally {
            jobs.remove(tid)
        }
    }

    private fun uploadJob(ctx: Context, peerId: String, folder: String, uri: Uri, tid: String, job: Job): String {
        val (name0, size0) = queryName(ctx, uri)
        var size = size0
        val cr = ctx.contentResolver
        if (size < 0) size = cr.openAssetFileDescriptor(uri, "r")?.use { it.length } ?: -1
        val nid = DevConApp.NOTIF_TRANSFER_BASE + ids.incrementAndGet() % 500
        val base = name0.substringBeforeLast('.', name0)
        val ext = if (name0.contains('.')) "." + name0.substringAfterLast('.') else ""
        val t = Peers.target(peerId)
        try {
            PeerClient.obj(t, "POST", "/v1/fs/mkdir", JSONObject().put("path", folder))
        } catch (_: Exception) { /* exists or not allowed; the upload will tell */ }
        for (attempt in 0..20) {
            val name = if (attempt == 0) name0 else "$base ($attempt)$ext"
            val remote = joinRemote(folder, name)
            val progress: (Long) -> Unit = { n ->
                notify(ctx, nid, "Sending $name", "${humanSize(n)} of ${humanSize(size)}", if (size > 0) (n * 100 / size).toInt() else -1, false)
                event(tid, n, size, "running")
            }
            notify(ctx, nid, "Sending $name", "", -1, false)
            event(tid, 0, size, "running")
            try {
                if (job.cancelled) throw Cancelled()
                if (size > PIECE_THRESHOLD) uploadPieces(ctx, t, uri, remote, size, job, progress)
                else {
                    val input = cr.openInputStream(uri) ?: throw PeerError(404, "not_found", "Cannot read the shared file")
                    job.stream = input
                    input.use {
                        val r = PeerClient.request(t, "PUT", "/v1/fs/file?path=${Http.encode(remote)}&overwrite=0",
                            mapOf("Content-Type" to "application/octet-stream"), Counting(it, size, job, progress), size, 300_000)
                        val text = r.text()
                        if (r.status == 409) throw Exists()
                        if (r.status !in 200..299) throw PeerError(r.status, "upload_failed",
                            try { JSONObject(text).optString("error") } catch (e: Exception) { "HTTP ${r.status}" })
                    }
                }
                notify(ctx, nid, "Sent $name", remote, null, true)
                event(tid, size, size, "done")
                return remote
            } catch (e: Exists) {
                continue
            } catch (e: Exception) {
                if (job.cancelled) {
                    notify(ctx, nid, "Sending cancelled", name, null, true)
                    event(tid, 0, size, "cancelled")
                    throw cancelledError()
                }
                notify(ctx, nid, "Sending failed", "$name: ${e.message}", null, true)
                event(tid, 0, size, "error", e.message)
                throw e
            }
        }
        throw PeerError(409, "forbidden", "Too many files with that name")
    }

    private class Exists : Exception()

    private fun uploadPieces(ctx: Context, t: Target, uri: Uri, remote: String, size: Long, job: Job, progress: (Long) -> Unit) {
        val start = try {
            PeerClient.obj(t, "POST", "/v1/fs/upload", JSONObject().put("path", remote).put("size", size))
        } catch (e: PeerError) { if (e.status == 409) throw Exists() else throw e }
        val uid = start.optString("uid")
        ctx.contentResolver.openInputStream(uri)!!.use { input ->
            job.stream = input
            var off = 0L
            while (off < size) {
                val n = minOf(PIECE_SIZE, size - off)
                val base = off
                val piece = org.selfhosted.devcon.net.BoundedInputStream(input, n)
                val counted = Counting(piece, n, job) { c -> progress(base + c) }
                val r = PeerClient.request(t, "PUT", "/v1/fs/upload/$uid", mapOf("X-Offset" to off.toString()), counted, n, 300_000)
                val text = r.text()
                if (r.status !in 200..299) throw PeerError(r.status, "upload_failed", try { JSONObject(text).optString("error") } catch (e: Exception) { "HTTP ${r.status}" })
                off += n
            }
        }
        PeerClient.obj(t, "POST", "/v1/fs/upload/$uid/done", JSONObject())
    }
}
