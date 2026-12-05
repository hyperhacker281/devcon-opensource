package org.selfhosted.devcon.host.api

import android.content.ContentUris
import android.provider.ContactsContract
import org.selfhosted.devcon.host.Call
import org.selfhosted.devcon.net.HttpException
import org.selfhosted.devcon.net.Response
import org.json.JSONArray
import org.json.JSONObject

/** /v1/contacts?q= and /v1/contacts/<id>/photo (JPEG; `photo: true` in the list when one exists). */
object ContactsApi {
    fun handle(c: Call, rest: List<String>): Response? {
        if (c.req.method != "GET") return null
        return when {
            rest.isEmpty() -> list(c)
            rest.size == 2 && rest[1] == "photo" -> photo(c, rest[0])
            else -> null
        }
    }

    private fun list(c: Call): Response {
        class P(val id: Long, val name: String, var photo: Boolean, val phones: LinkedHashSet<String> = LinkedHashSet(), val emails: LinkedHashSet<String> = LinkedHashSet())
        val q = c.req.q("q")?.trim().orEmpty()
        val map = LinkedHashMap<Long, P>()
        val sel = StringBuilder("${ContactsContract.Data.MIMETYPE} IN (?,?)")
        val args = arrayListOf(ContactsContract.CommonDataKinds.Phone.CONTENT_ITEM_TYPE, ContactsContract.CommonDataKinds.Email.CONTENT_ITEM_TYPE)
        if (q.isNotEmpty()) {
            sel.append(" AND (${ContactsContract.Data.DISPLAY_NAME} LIKE ? OR ${ContactsContract.Data.DATA1} LIKE ?)")
            args.add("%$q%"); args.add("%$q%")
        }
        c.ctx.contentResolver.query(ContactsContract.Data.CONTENT_URI,
            arrayOf(ContactsContract.Data.CONTACT_ID, ContactsContract.Data.DISPLAY_NAME, ContactsContract.Data.MIMETYPE,
                ContactsContract.Data.DATA1, ContactsContract.Data.PHOTO_ID),
            sel.toString(), args.toTypedArray(), "${ContactsContract.Data.DISPLAY_NAME} COLLATE NOCASE ASC")?.use { cur ->
            while (cur.moveToNext()) {
                val id = cur.getLong(0)
                val p = map.getOrPut(id) { P(id, cur.getString(1) ?: "", false) }
                if (!cur.isNull(4) && cur.getLong(4) > 0) p.photo = true
                val v = cur.getString(3) ?: continue
                if (cur.getString(2) == ContactsContract.CommonDataKinds.Phone.CONTENT_ITEM_TYPE) p.phones.add(v) else p.emails.add(v)
            }
        }
        val arr = JSONArray()
        for (p in map.values.take(c.req.qInt("limit", 5000))) {
            arr.put(JSONObject().put("id", p.id.toString()).put("name", p.name).put("phones", JSONArray(p.phones.toList()))
                .put("emails", JSONArray(p.emails.toList())).put("photo", p.photo))
        }
        return Response.json(arr)
    }

    private fun photo(c: Call, id: String): Response {
        val n = id.toLongOrNull() ?: throw HttpException(404, "not_found", "Bad id")
        val uri = ContentUris.withAppendedId(ContactsContract.Contacts.CONTENT_URI, n)
        val data = ContactsContract.Contacts.openContactPhotoInputStream(c.ctx.contentResolver, uri, true)?.use { it.readBytes() }
            ?: throw HttpException(404, "not_found", "No photo")
        return Response.bytes(data, "image/jpeg").apply { headers["Cache-Control"] = "private, max-age=86400" }
    }
}
