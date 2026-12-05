package org.selfhosted.devcon.host.api

import android.app.Notification
import android.service.notification.NotificationListenerService
import android.service.notification.StatusBarNotification
import org.selfhosted.devcon.host.Call
import org.selfhosted.devcon.host.LiveHub
import org.selfhosted.devcon.host.ok
import org.selfhosted.devcon.net.HttpException
import org.selfhosted.devcon.net.Http
import org.selfhosted.devcon.net.Response
import org.json.JSONArray
import org.json.JSONObject

/** Mirrors notifications; live WS topic `notifications` {event:"posted"|"removed", item}. */
class NotifListener : NotificationListenerService() {
    override fun onListenerConnected() { instance = this }
    override fun onListenerDisconnected() { if (instance === this) instance = null }
    override fun onDestroy() { if (instance === this) instance = null; super.onDestroy() }

    override fun onNotificationPosted(sbn: StatusBarNotification) {
        if (sbn.packageName == packageName) return
        LiveHub.publish("notifications", JSONObject().put("event", "posted").put("item", NotificationsApi.toJson(this, sbn)))
    }

    override fun onNotificationRemoved(sbn: StatusBarNotification) {
        if (sbn.packageName == packageName) return
        LiveHub.publish("notifications", JSONObject().put("event", "removed")
            .put("item", JSONObject().put("key", sbn.key).put("app", sbn.packageName)))
    }

    companion object {
        @Volatile var instance: NotifListener? = null
    }
}

object NotificationsApi {
    private val labels = HashMap<String, String>()

    fun handle(c: Call, rest: List<String>): Response? {
        val m = c.req.method
        return when {
            rest.isEmpty() && m == "GET" -> list(c)
            rest.size == 2 && rest[1] == "dismiss" && m == "POST" -> dismiss(c, Http.decode(rest[0]))
            else -> null
        }
    }

    private fun listener(): NotifListener = NotifListener.instance
        ?: throw HttpException(503, "unsupported", "Notification access is not active on the phone")

    private fun list(c: Call): Response {
        val l = listener()
        val arr = JSONArray()
        val items = (l.activeNotifications ?: emptyArray()).filter { it.packageName != c.ctx.packageName }
            .sortedByDescending { it.postTime }
        for (sbn in items) arr.put(toJson(c.ctx, sbn))
        return Response.json(arr)
    }

    private fun dismiss(c: Call, key: String): Response {
        c.req.auditTarget = key
        listener().cancelNotification(key)
        return ok()
    }

    fun toJson(ctx: android.content.Context, sbn: StatusBarNotification): JSONObject {
        val n = sbn.notification
        val ex = n.extras
        val appName = synchronized(labels) {
            labels.getOrPut(sbn.packageName) {
                try {
                    val pm = ctx.packageManager
                    pm.getApplicationLabel(@Suppress("DEPRECATION") pm.getApplicationInfo(sbn.packageName, 0)).toString()
                } catch (e: Exception) { sbn.packageName }
            }
        }
        return JSONObject()
            .put("key", sbn.key)
            .put("app", sbn.packageName)
            .put("appName", appName)
            .put("title", ex.getCharSequence(Notification.EXTRA_TITLE)?.toString() ?: "")
            .put("text", (ex.getCharSequence(Notification.EXTRA_BIG_TEXT) ?: ex.getCharSequence(Notification.EXTRA_TEXT))?.toString() ?: "")
            .put("subText", ex.getCharSequence(Notification.EXTRA_SUB_TEXT)?.toString() ?: "")
            .put("time", sbn.postTime)
            .put("ongoing", sbn.isOngoing)
            .put("clearable", sbn.isClearable)
            .put("category", n.category ?: JSONObject.NULL)
    }
}
