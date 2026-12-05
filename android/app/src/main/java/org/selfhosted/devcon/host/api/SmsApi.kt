package org.selfhosted.devcon.host.api

import android.Manifest
import android.content.ContentResolver
import android.content.Context
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Bundle
import android.provider.ContactsContract
import android.provider.Telephony
import android.telephony.SmsManager
import org.selfhosted.devcon.host.Call
import org.selfhosted.devcon.host.ok
import org.selfhosted.devcon.net.HttpException
import org.selfhosted.devcon.net.Response
import org.json.JSONArray
import org.json.JSONObject

/** /v1/sms (§3). SMS only; MMS are not listed (TODO(devcon): MMS parts). */
object SmsApi {
    fun handle(c: Call, rest: List<String>): Response? {
        val m = c.req.method
        return when {
            rest.size == 1 && rest[0] == "threads" && m == "GET" -> threads(c)
            rest.size == 2 && rest[0] == "threads" && m == "GET" -> messages(c, rest[1])
            rest.size == 1 && rest[0] == "send" && m == "POST" -> send(c)
            else -> null
        }
    }

    private fun requireRead(c: Call) {
        if (c.ctx.checkSelfPermission(Manifest.permission.READ_SMS) != PackageManager.PERMISSION_GRANTED)
            throw HttpException(403, "forbidden", "SMS permission not granted on the phone")
    }

    private fun threads(c: Call) : Response {
        requireRead(c)
        class T(val id: Long, val address: String, val snippet: String, val date: Long, var count: Int, var unread: Int)
        val map = LinkedHashMap<Long, T>()
        c.ctx.contentResolver.query(Telephony.Sms.CONTENT_URI,
            arrayOf(Telephony.Sms.THREAD_ID, Telephony.Sms.ADDRESS, Telephony.Sms.BODY, Telephony.Sms.DATE, Telephony.Sms.READ),
            null, null, "${Telephony.Sms.DATE} DESC")?.use { cur ->
            while (cur.moveToNext()) {
                val tid = cur.getLong(0)
                val t = map[tid] ?: T(tid, cur.getString(1) ?: "", cur.getString(2) ?: "", cur.getLong(3), 0, 0).also { map[tid] = it }
                t.count++
                if (cur.getInt(4) == 0) t.unread++
            }
        }
        val names = NameCache(c.ctx)
        val limit = c.req.qInt("limit", 500)
        val arr = JSONArray()
        for (t in map.values.take(limit)) {
            arr.put(JSONObject().put("id", t.id.toString()).put("address", t.address).put("name", names.name(t.address) ?: JSONObject.NULL)
                .put("snippet", t.snippet.take(200)).put("date", t.date).put("count", t.count).put("unread", t.unread))
        }
        return Response.json(arr)
    }

    private fun messages(c: Call, id: String): Response {
        requireRead(c)
        val tid = id.toLongOrNull() ?: throw HttpException(404, "not_found", "Bad thread")
        c.req.auditTarget = "thread $tid"
        val sel = StringBuilder("${Telephony.Sms.THREAD_ID}=?")
        val args = arrayListOf(tid.toString())
        c.req.qLong("before")?.let { sel.append(" AND ${Telephony.Sms.DATE}<?"); args.add(it.toString()) }
        val arr = JSONArray()
        c.ctx.contentResolver.query(Telephony.Sms.CONTENT_URI,
            arrayOf(Telephony.Sms._ID, Telephony.Sms.ADDRESS, Telephony.Sms.BODY, Telephony.Sms.DATE, Telephony.Sms.TYPE, Telephony.Sms.READ),
            Bundle().apply {
                putString(ContentResolver.QUERY_ARG_SQL_SELECTION, sel.toString())
                putStringArray(ContentResolver.QUERY_ARG_SQL_SELECTION_ARGS, args.toTypedArray())
                putString(ContentResolver.QUERY_ARG_SQL_SORT_ORDER, "${Telephony.Sms.DATE} DESC")
                putInt(ContentResolver.QUERY_ARG_LIMIT, c.req.qInt("limit", 100).coerceIn(1, 1000))
            }, null)?.use { cur ->
            while (cur.moveToNext()) {
                val type = cur.getInt(4)
                arr.put(JSONObject().put("id", cur.getLong(0).toString()).put("address", cur.getString(1) ?: "")
                    .put("body", cur.getString(2) ?: "").put("date", cur.getLong(3))
                    .put("type", if (type == Telephony.Sms.MESSAGE_TYPE_INBOX) "in" else "out")
                    .put("status", when (type) {
                        Telephony.Sms.MESSAGE_TYPE_FAILED -> "failed"; Telephony.Sms.MESSAGE_TYPE_OUTBOX, Telephony.Sms.MESSAGE_TYPE_QUEUED -> "sending"
                        else -> "ok" })
                    .put("read", cur.getInt(5) != 0))
            }
        }
        return Response.json(arr)
    }

    private fun send(c: Call): Response {
        c.requireStepUp()
        if (c.ctx.checkSelfPermission(Manifest.permission.SEND_SMS) != PackageManager.PERMISSION_GRANTED)
            throw HttpException(403, "forbidden", "SEND_SMS not granted on the phone")
        val b = c.req.json()
        val to = b.optString("to").trim()
        val text = b.optString("text")
        if (to.isEmpty() || text.isEmpty()) throw HttpException(400, "forbidden", "to and text are required")
        c.req.auditTarget = to
        val sm = c.ctx.getSystemService(SmsManager::class.java)
        val parts = sm.divideMessage(text)
        if (parts.size == 1) sm.sendTextMessage(to, null, text, null, null)
        else sm.sendMultipartTextMessage(to, null, parts, null, null)
        return ok()
    }

    /** Looks up contact names for phone numbers (only if contacts permission granted). */
    class NameCache(private val ctx: Context) {
        private val cache = HashMap<String, String?>()
        private val allowed = ctx.checkSelfPermission(Manifest.permission.READ_CONTACTS) == PackageManager.PERMISSION_GRANTED
        fun name(number: String): String? {
            if (!allowed || number.isBlank()) return null
            return cache.getOrPut(number) {
                try {
                    val uri = Uri.withAppendedPath(ContactsContract.PhoneLookup.CONTENT_FILTER_URI, Uri.encode(number))
                    ctx.contentResolver.query(uri, arrayOf(ContactsContract.PhoneLookup.DISPLAY_NAME), null, null, null)?.use {
                        if (it.moveToFirst()) it.getString(0) else null
                    }
                } catch (e: Exception) { null }
            }
        }
    }
}
