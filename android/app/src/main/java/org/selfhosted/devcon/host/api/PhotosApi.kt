package org.selfhosted.devcon.host.api

import android.content.ContentResolver
import android.content.ContentUris
import android.net.Uri
import android.os.Bundle
import android.provider.MediaStore
import android.util.Size
import org.selfhosted.devcon.host.Call
import org.selfhosted.devcon.net.Http
import org.selfhosted.devcon.net.HttpException
import org.selfhosted.devcon.net.Response
import org.json.JSONArray
import org.json.JSONObject
import java.io.FileInputStream

/**
 * /v1/photos (§3). Ids are "i<id>" (image) or "v<id>" (video) from MediaStore.
 * Album id = MediaStore BUCKET_ID; `taken` = DATE_TAKEN (falls back to DATE_ADDED in the output).
 */
object PhotosApi {
    private val filesUri: Uri = MediaStore.Files.getContentUri(MediaStore.VOLUME_EXTERNAL)
    private val MEDIA_SEL = "(${MediaStore.Files.FileColumns.MEDIA_TYPE}=${MediaStore.Files.FileColumns.MEDIA_TYPE_IMAGE} OR " +
        "${MediaStore.Files.FileColumns.MEDIA_TYPE}=${MediaStore.Files.FileColumns.MEDIA_TYPE_VIDEO})"
    // Plain column names only: MediaProvider enforces strict projection/grammar for apps.
    private val TAKEN = MediaStore.MediaColumns.DATE_TAKEN

    fun handle(c: Call, rest: List<String>): Response? {
        if (c.req.method != "GET") return null
        return when {
            rest.isEmpty() -> list(c)
            rest.size == 1 && rest[0] == "albums" -> albums(c)
            rest.size == 2 && rest[1] == "thumb" -> thumb(c, rest[0])
            rest.size == 2 && rest[1] == "file" -> file(c, rest[0])
            else -> null
        }
    }

    private fun query(c: Call, projection: Array<String>, selection: String, args: Array<String>, sort: String, limit: Int) =
        c.ctx.contentResolver.query(filesUri, projection, Bundle().apply {
            putString(ContentResolver.QUERY_ARG_SQL_SELECTION, selection)
            putStringArray(ContentResolver.QUERY_ARG_SQL_SELECTION_ARGS, args)
            putString(ContentResolver.QUERY_ARG_SQL_SORT_ORDER, sort)
            if (limit > 0) putInt(ContentResolver.QUERY_ARG_LIMIT, limit)
        }, null)

    private fun albums(c: Call): Response {
        class A(val id: String, val name: String, var count: Int, val cover: String)
        val map = LinkedHashMap<String, A>()
        query(c, arrayOf(MediaStore.Files.FileColumns._ID, MediaStore.Files.FileColumns.MEDIA_TYPE,
            MediaStore.MediaColumns.BUCKET_ID, MediaStore.MediaColumns.BUCKET_DISPLAY_NAME),
            MEDIA_SEL, emptyArray(), "$TAKEN DESC", 0)?.use { cur ->
            while (cur.moveToNext()) {
                val bucket = cur.getString(2) ?: continue
                val a = map[bucket]
                if (a == null) map[bucket] = A(bucket, cur.getString(3) ?: "Unnamed", 1, idOf(cur.getLong(0), cur.getInt(1)))
                else a.count++
            }
        }
        val arr = JSONArray()
        for (a in map.values) arr.put(JSONObject().put("id", a.id).put("name", a.name).put("count", a.count).put("coverId", a.cover))
        return Response.json(arr)
    }

    private fun idOf(id: Long, type: Int) = (if (type == MediaStore.Files.FileColumns.MEDIA_TYPE_VIDEO) "v" else "i") + id

    private fun list(c: Call): Response {
        val sel = StringBuilder(MEDIA_SEL)
        val args = ArrayList<String>()
        c.req.q("album")?.takeIf { it.isNotEmpty() }?.let { sel.append(" AND ${MediaStore.MediaColumns.BUCKET_ID}=?"); args.add(it) }
        c.req.qLong("before")?.let { sel.append(" AND $TAKEN<?"); args.add(it.toString()) }
        val limit = c.req.qInt("limit", 200).coerceIn(1, 1000)
        val arr = JSONArray()
        query(c, arrayOf(MediaStore.Files.FileColumns._ID, MediaStore.Files.FileColumns.MEDIA_TYPE,
            MediaStore.MediaColumns.DISPLAY_NAME, MediaStore.MediaColumns.MIME_TYPE, MediaStore.MediaColumns.WIDTH,
            MediaStore.MediaColumns.HEIGHT, TAKEN, MediaStore.MediaColumns.SIZE, MediaStore.MediaColumns.DURATION,
            MediaStore.MediaColumns.DATE_ADDED),
            sel.toString(), args.toTypedArray(), "$TAKEN DESC", limit)?.use { cur ->
            while (cur.moveToNext()) {
                val type = cur.getInt(1)
                arr.put(JSONObject()
                    .put("id", idOf(cur.getLong(0), type))
                    .put("name", cur.getString(2) ?: "")
                    .put("mime", cur.getString(3) ?: "")
                    .put("w", cur.getInt(4)).put("h", cur.getInt(5))
                    .put("taken", if (cur.isNull(6)) cur.getLong(9) * 1000 else cur.getLong(6))
                    .put("size", cur.getLong(7))
                    .put("video", type == MediaStore.Files.FileColumns.MEDIA_TYPE_VIDEO)
                    .put("duration", if (cur.isNull(8)) 0 else cur.getLong(8)))
            }
        }
        return Response.json(arr)
    }

    private fun uriOf(id: String): Uri {
        val n = id.drop(1).toLongOrNull() ?: throw HttpException(404, "not_found", "Bad id")
        return when (id.firstOrNull()) {
            'i' -> ContentUris.withAppendedId(MediaStore.Images.Media.getContentUri(MediaStore.VOLUME_EXTERNAL), n)
            'v' -> ContentUris.withAppendedId(MediaStore.Video.Media.getContentUri(MediaStore.VOLUME_EXTERNAL), n)
            else -> throw HttpException(404, "not_found", "Bad id")
        }
    }

    private fun thumb(c: Call, id: String): Response {
        c.req.auditTarget = id
        val size = c.req.qInt("size", 256).coerceIn(32, 1024)
        val bmp = try { c.ctx.contentResolver.loadThumbnail(uriOf(id), Size(size, size), null) } catch (e: Exception) {
            throw HttpException(404, "not_found", "No thumbnail")
        }
        return Response.bytes(FilesApi.jpeg(bmp), "image/jpeg").apply { headers["Cache-Control"] = "private, max-age=86400" }
    }

    private fun file(c: Call, id: String): Response {
        c.req.auditTarget = id
        val uri = uriOf(id)
        var name = id
        var mime = "application/octet-stream"
        c.ctx.contentResolver.query(uri, arrayOf(MediaStore.MediaColumns.DISPLAY_NAME, MediaStore.MediaColumns.MIME_TYPE), null, null, null)?.use {
            if (it.moveToFirst()) { name = it.getString(0) ?: id; mime = it.getString(1) ?: mime }
        } ?: throw HttpException(404, "not_found", "Not found")
        val pfd = c.ctx.contentResolver.openFileDescriptor(uri, "r") ?: throw HttpException(404, "not_found", "Not found")
        val total = pfd.statSize
        pfd.close()
        return Http.ranged(c.req, null, total, mime, name) { off ->
            val p = c.ctx.contentResolver.openFileDescriptor(uri, "r")!!
            val s = FileInputStream(p.fileDescriptor)
            if (off > 0) s.channel.position(off)
            object : java.io.FilterInputStream(s) {
                override fun close() { try { super.close() } finally { p.close() } }
            }
        }
    }
}
