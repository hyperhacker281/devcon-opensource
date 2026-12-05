package org.selfhosted.devcon.host.api

import android.Manifest
import android.content.ContentResolver
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Bundle
import android.provider.CallLog
import android.telecom.TelecomManager
import org.selfhosted.devcon.host.Call
import org.selfhosted.devcon.host.ok
import org.selfhosted.devcon.net.HttpException
import org.selfhosted.devcon.net.Response
import org.json.JSONArray
import org.json.JSONObject

/** /v1/calls and /v1/calls/dial (§3). Dialling uses TelecomManager.placeCall (works from the background). */
object CallsApi {
    fun handle(c: Call, rest: List<String>): Response? {
        val m = c.req.method
        return when {
            rest.isEmpty() && m == "GET" -> list(c)
            rest.size == 1 && rest[0] == "dial" && m == "POST" -> dial(c)
            else -> null
        }
    }

    private fun list(c: Call): Response {
        if (c.ctx.checkSelfPermission(Manifest.permission.READ_CALL_LOG) != PackageManager.PERMISSION_GRANTED)
            throw HttpException(403, "forbidden", "Call log permission not granted on the phone")
        val before = c.req.qLong("before")
        val arr = JSONArray()
        c.ctx.contentResolver.query(CallLog.Calls.CONTENT_URI,
            arrayOf(CallLog.Calls.NUMBER, CallLog.Calls.CACHED_NAME, CallLog.Calls.TYPE, CallLog.Calls.DATE, CallLog.Calls.DURATION),
            Bundle().apply {
                if (before != null) {
                    putString(ContentResolver.QUERY_ARG_SQL_SELECTION, "${CallLog.Calls.DATE}<?")
                    putStringArray(ContentResolver.QUERY_ARG_SQL_SELECTION_ARGS, arrayOf(before.toString()))
                }
                putString(ContentResolver.QUERY_ARG_SQL_SORT_ORDER, "${CallLog.Calls.DATE} DESC")
                putInt(ContentResolver.QUERY_ARG_LIMIT, c.req.qInt("limit", 200).coerceIn(1, 2000))
            }, null)?.use { cur ->
            while (cur.moveToNext()) {
                val type = when (cur.getInt(2)) {
                    CallLog.Calls.OUTGOING_TYPE -> "out"
                    CallLog.Calls.MISSED_TYPE -> "missed"
                    CallLog.Calls.REJECTED_TYPE, CallLog.Calls.BLOCKED_TYPE -> "rejected"
                    else -> "in"
                }
                arr.put(JSONObject().put("number", cur.getString(0) ?: "").put("name", cur.getString(1) ?: JSONObject.NULL)
                    .put("type", type).put("time", cur.getLong(3)).put("duration", cur.getLong(4)))
            }
        }
        return Response.json(arr)
    }

    private fun dial(c: Call): Response {
        c.requireStepUp()
        if (c.ctx.checkSelfPermission(Manifest.permission.CALL_PHONE) != PackageManager.PERMISSION_GRANTED)
            throw HttpException(403, "forbidden", "CALL_PHONE not granted on the phone")
        val number = c.req.json().optString("number").trim()
        if (number.isEmpty() || !number.matches(Regex("[0-9+*#() .-]{2,40}"))) throw HttpException(400, "forbidden", "Invalid number")
        c.req.auditTarget = number
        c.ctx.getSystemService(TelecomManager::class.java).placeCall(Uri.fromParts("tel", number, null), Bundle())
        return ok()
    }
}
