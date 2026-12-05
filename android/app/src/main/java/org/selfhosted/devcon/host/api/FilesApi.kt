package org.selfhosted.devcon.host.api

import android.graphics.Bitmap
import android.graphics.Color
import android.graphics.pdf.PdfRenderer
import android.media.ThumbnailUtils
import android.os.Environment
import android.os.ParcelFileDescriptor
import android.os.StatFs
import android.os.storage.StorageManager
import android.util.Size
import android.webkit.MimeTypeMap
import org.selfhosted.devcon.host.Call
import org.selfhosted.devcon.host.ok
import org.selfhosted.devcon.net.Http
import org.selfhosted.devcon.net.HttpException
import org.selfhosted.devcon.net.Response
import org.selfhosted.devcon.util.Crypto
import org.json.JSONArray
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.FileInputStream
import java.io.RandomAccessFile
import java.util.concurrent.ConcurrentHashMap

/** /v1/fs/... (§3 files, §2 chunked uploads). Needs "All files access". */
object FilesApi {
    private class Upload(val uid: String, val target: File, val part: File, val size: Long, val overwrite: Boolean, val token: String, val created: Long)
    private val uploads = ConcurrentHashMap<String, Upload>()

    fun roots(c: Call): List<Pair<String, File>> {
        val out = ArrayList<Pair<String, File>>()
        val sm = c.ctx.getSystemService(StorageManager::class.java)
        for (v in sm.storageVolumes) {
            val dir = v.directory ?: continue
            out.add((v.getDescription(c.ctx) ?: dir.name) to dir)
        }
        if (out.isEmpty()) out.add("Internal storage" to Environment.getExternalStorageDirectory())
        return out
    }

    /** Resolves [raw] and ensures it is inside a storage root (no /data, no symlink escapes). */
    private fun safe(c: Call, raw: String?): File {
        if (raw.isNullOrEmpty()) throw HttpException(400, "not_found", "path is required")
        val f = File(raw).canonicalFile
        val ok = roots(c).any { (_, r) ->
            val rp = r.canonicalPath
            f.path == rp || f.path.startsWith("$rp/")
        }
        if (!ok) throw HttpException(403, "forbidden", "Outside the phone's storage")
        c.req.auditTarget = f.path
        return f
    }

    fun mime(name: String): String {
        val ext = name.substringAfterLast('.', "").lowercase()
        return MimeTypeMap.getSingleton().getMimeTypeFromExtension(ext) ?: "application/octet-stream"
    }

    fun handle(c: Call, rest: List<String>): Response? {
        val m = c.req.method
        val r0 = rest.getOrNull(0)
        return when {
            r0 == "roots" && m == "GET" -> rootsJson(c)
            r0 == "list" && m == "GET" -> list(c)
            r0 == "file" && (m == "GET" || m == "HEAD") -> download(c)
            r0 == "thumb" && m == "GET" -> thumb(c)
            r0 == "file" && m == "PUT" -> put(c)
            r0 == "file" && m == "DELETE" -> delete(c)
            r0 == "mkdir" && m == "POST" -> mkdir(c)
            r0 == "rename" && m == "POST" -> rename(c)
            r0 == "upload" && rest.size == 1 && m == "POST" -> uploadStart(c)
            r0 == "upload" && rest.size == 2 && m == "PUT" -> uploadPiece(c, rest[1])
            r0 == "upload" && rest.size == 3 && rest[2] == "done" && m == "POST" -> uploadDone(c, rest[1])
            else -> null
        }
    }

    private fun rootsJson(c: Call): Response {
        val arr = JSONArray()
        for ((name, dir) in roots(c)) {
            val st = try { StatFs(dir.path) } catch (e: Exception) { null }
            arr.put(JSONObject().put("name", name).put("path", dir.path)
                .put("free", st?.availableBytes ?: 0).put("total", st?.totalBytes ?: 0))
        }
        return Response.json(arr)
    }

    private fun list(c: Call): Response {
        val dir = safe(c, c.req.q("path"))
        if (!dir.isDirectory) throw HttpException(404, "not_found", "Folder not found")
        val entries = JSONArray()
        val files = dir.listFiles() ?: emptyArray()
        files.sortWith(compareBy<File>({ !it.isDirectory }, { it.name.lowercase() }))
        for (f in files) {
            entries.put(JSONObject().put("name", f.name).put("dir", f.isDirectory)
                .put("size", if (f.isDirectory) 0 else f.length()).put("mtime", f.lastModified())
                .put("mime", if (f.isDirectory) "inode/directory" else mime(f.name))
                .put("hidden", f.name.startsWith(".")))
        }
        return Response.json(JSONObject().put("path", dir.path).put("entries", entries))
    }

    private fun download(c: Call): Response {
        val f = safe(c, c.req.q("path"))
        if (!f.isFile) throw HttpException(404, "not_found", "File not found")
        return Http.ranged(c.req, null, f.length(), mime(f.name), f.name) { off ->
            FileInputStream(f).also { if (off > 0) it.channel.position(off) }
        }.apply {
            val cd = headers["Content-Disposition"]
            if (cd != null && c.req.q("download") == "1") headers["Content-Disposition"] = cd.replaceFirst("inline", "attachment")
        }
    }

    private fun thumb(c: Call): Response {
        val f = safe(c, c.req.q("path"))
        if (!f.isFile) throw HttpException(404, "not_found", "File not found")
        val size = c.req.qInt("size", 256).coerceIn(32, 1024)
        val mt = mime(f.name)
        val bmp: Bitmap? = try {
            when {
                mt.startsWith("image/") -> ThumbnailUtils.createImageThumbnail(f, Size(size, size), null)
                mt.startsWith("video/") -> ThumbnailUtils.createVideoThumbnail(f, Size(size, size), null)
                mt == "application/pdf" -> pdfThumb(f, size)
                else -> null
            }
        } catch (e: Exception) { null }
        bmp ?: throw HttpException(404, "not_found", "No thumbnail")
        return Response.bytes(jpeg(bmp), "image/jpeg").apply { headers["Cache-Control"] = "private, max-age=3600" }
    }

    fun jpeg(bmp: Bitmap, quality: Int = 80): ByteArray {
        val out = ByteArrayOutputStream()
        bmp.compress(Bitmap.CompressFormat.JPEG, quality, out)
        return out.toByteArray()
    }

    private fun pdfThumb(f: File, size: Int): Bitmap? {
        ParcelFileDescriptor.open(f, ParcelFileDescriptor.MODE_READ_ONLY).use { pfd ->
            PdfRenderer(pfd).use { r ->
                if (r.pageCount == 0) return null
                r.openPage(0).use { page ->
                    val scale = size.toFloat() / maxOf(page.width, page.height)
                    val bmp = Bitmap.createBitmap(maxOf(1, (page.width * scale).toInt()), maxOf(1, (page.height * scale).toInt()), Bitmap.Config.ARGB_8888)
                    bmp.eraseColor(Color.WHITE)
                    page.render(bmp, null, null, PdfRenderer.Page.RENDER_MODE_FOR_DISPLAY)
                    return bmp
                }
            }
        }
    }

    private fun put(c: Call): Response {
        val f = safe(c, c.req.q("path"))
        val overwrite = c.req.q("overwrite") == "1"
        if (f.isDirectory) throw HttpException(409, "forbidden", "A folder with that name exists")
        if (f.exists()) {
            if (!overwrite) throw HttpException(409, "forbidden", "File exists")
            c.requireStepUp()
        }
        if (c.req.contentLength < 0 && c.req.header("transfer-encoding") == null)
            throw HttpException(411, "forbidden", "Content-Length required")
        f.parentFile?.mkdirs()
        val tmp = File(f.parentFile, ".devcon-" + Crypto.hex(Crypto.randomBytes(6)) + ".part")
        try {
            tmp.outputStream().use { out -> c.req.body.copyTo(out, 256 * 1024) }
            if (c.req.contentLength >= 0 && tmp.length() != c.req.contentLength) throw HttpException(400, "forbidden", "Upload incomplete")
            if (f.exists()) f.delete()
            if (!tmp.renameTo(f)) throw HttpException(500, "forbidden", "Could not save the file")
        } finally {
            if (tmp.exists()) tmp.delete()
        }
        return Response.json(JSONObject().put("path", f.path).put("size", f.length()), 201)
    }

    private fun delete(c: Call): Response {
        c.requireStepUp()
        val f = safe(c, c.req.q("path"))
        if (!f.exists()) throw HttpException(404, "not_found", "Not found")
        if (roots(c).any { it.second.canonicalPath == f.path }) throw HttpException(403, "forbidden", "Cannot delete a storage root")
        val okDel = if (f.isDirectory) f.deleteRecursively() else f.delete()
        if (!okDel) throw HttpException(500, "forbidden", "Could not delete")
        return ok()
    }

    private fun mkdir(c: Call): Response {
        val f = safe(c, c.req.json().optString("path"))
        if (f.exists() && !f.isDirectory) throw HttpException(409, "forbidden", "A file with that name exists")
        if (!f.exists() && !f.mkdirs()) throw HttpException(500, "forbidden", "Could not create the folder")
        return Response.json(JSONObject().put("path", f.path), 201)
    }

    private fun rename(c: Call): Response {
        val b = c.req.json()
        val from = safe(c, b.optString("from"))
        val to = safe(c, b.optString("to"))
        c.req.auditTarget = "${from.path} -> ${to.path}"
        // rename/move can hide or replace a file the owner relies on: always step-up (both endpoints checked above)
        c.requireStepUp()
        if (!from.exists()) throw HttpException(404, "not_found", "Not found")
        if (roots(c).any { it.second.canonicalPath == from.path }) throw HttpException(403, "forbidden", "Cannot move a storage root")
        if (to.exists()) {
            if (!b.optBoolean("overwrite")) throw HttpException(409, "forbidden", "Target exists")
            if (to.isDirectory) to.deleteRecursively() else to.delete()
        }
        to.parentFile?.mkdirs()
        if (!from.renameTo(to)) throw HttpException(500, "forbidden", "Could not rename")
        return Response.json(JSONObject().put("path", to.path))
    }

    // ---- chunked uploads (> 64 MB) ----
    private fun uploadStart(c: Call): Response {
        val b = c.req.json()
        val f = safe(c, b.optString("path"))
        val size = b.optLong("size", -1)
        if (size < 0) throw HttpException(400, "forbidden", "size is required")
        val overwrite = b.optBoolean("overwrite") || b.optInt("overwrite", 0) == 1
        if (f.exists()) {
            if (!overwrite) throw HttpException(409, "forbidden", "File exists")
            c.requireStepUp()
        }
        f.parentFile?.mkdirs()
        val now = System.currentTimeMillis()
        uploads.values.removeAll { now - it.created > 24 * 3600_000L && it.part.delete().let { true } }
        val uid = Crypto.hex(Crypto.randomBytes(12))
        val part = File(f.parentFile, ".devcon-$uid.part")
        RandomAccessFile(part, "rw").use { it.setLength(0) }
        uploads[uid] = Upload(uid, f, part, size, overwrite, c.session.token, now)
        return Response.json(JSONObject().put("uid", uid), 201)
    }

    private fun upload(c: Call, uid: String): Upload {
        val u = uploads[uid] ?: throw HttpException(404, "not_found", "Unknown upload")
        if (u.token != c.session.token) throw HttpException(403, "forbidden", "Upload belongs to another session")
        c.req.auditTarget = u.target.path
        return u
    }

    private fun uploadPiece(c: Call, uid: String): Response {
        val u = upload(c, uid)
        val off = c.req.header("x-offset")?.toLongOrNull() ?: throw HttpException(400, "forbidden", "X-Offset required")
        if (off < 0 || off > u.size) throw HttpException(400, "forbidden", "Bad offset")
        var written = 0L
        RandomAccessFile(u.part, "rw").use { raf ->
            raf.seek(off)
            val buf = ByteArray(256 * 1024)
            while (true) {
                val n = c.req.body.read(buf)
                if (n < 0) break
                if (off + written + n > u.size) throw HttpException(400, "forbidden", "More data than announced")
                raf.write(buf, 0, n)
                written += n
            }
        }
        return Response.json(JSONObject().put("received", off + written))
    }

    private fun uploadDone(c: Call, uid: String): Response {
        val u = upload(c, uid)
        if (u.part.length() != u.size) throw HttpException(400, "forbidden", "Upload incomplete: ${u.part.length()} of ${u.size} bytes")
        if (u.target.exists()) {
            if (!u.overwrite) throw HttpException(409, "forbidden", "File exists")
            c.requireStepUp()
            u.target.delete()
        }
        if (!u.part.renameTo(u.target)) throw HttpException(500, "forbidden", "Could not save the file")
        uploads.remove(uid)
        return Response.json(JSONObject().put("path", u.target.path).put("size", u.target.length()))
    }
}
