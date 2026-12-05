package org.selfhosted.devcon.host

import android.app.Notification
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import org.selfhosted.devcon.DevConApp
import org.selfhosted.devcon.R
import org.selfhosted.devcon.client.MainActivity

object HostNotifs {
    private val ctx: Context get() = DevConApp.instance
    private val nm: NotificationManager get() = ctx.getSystemService(NotificationManager::class.java)

    private fun pi(intent: Intent, req: Int): PendingIntent =
        PendingIntent.getActivity(ctx, req, intent, PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)

    fun actionPi(action: String, req: Int): PendingIntent =
        PendingIntent.getBroadcast(ctx, req, Intent(ctx, ActionReceiver::class.java).setAction(action),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)

    /** Persistent indicator (§1.7): "DevCon sharing · 🔒 <client> connected · Disconnect". */
    fun hostNotification(listening: String?, clients: List<String>): Notification {
        val open = pi(Intent(ctx, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK), 1)
        val b = Notification.Builder(ctx, DevConApp.CH_HOST)
            .setSmallIcon(R.drawable.ic_notif)
            .setContentTitle("DevCon sharing")
            .setOngoing(true)
            .setContentIntent(open)
            .setCategory(Notification.CATEGORY_SERVICE)
            .setVisibility(Notification.VISIBILITY_PUBLIC)
        if (android.os.Build.VERSION.SDK_INT >= 31) b.setForegroundServiceBehavior(Notification.FOREGROUND_SERVICE_IMMEDIATE)
        if (clients.isNotEmpty()) {
            b.setContentText("🔒 ${clients.distinct().joinToString(", ")} connected")
            b.addAction(Notification.Action.Builder(null, "Disconnect", actionPi(ActionReceiver.ACTION_DISCONNECT, 10)).build())
        } else {
            b.setContentText(if (listening != null) "Ready on $listening · nobody connected" else "Waiting for Tailscale…")
        }
        b.addAction(Notification.Action.Builder(null, "Stop sharing", actionPi(ActionReceiver.ACTION_STOP, 11)).build())
        return b.build()
    }

    /** Full-screen-intent notification that opens the Accept/Decline screen on this phone (§1.4). */
    fun pairRequest(p: Auth.PairRequest) {
        val intent = Intent(ctx, PairActivity::class.java)
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
            .putExtra(PairActivity.EXTRA_FP, p.fp)
        val full = pi(intent, p.notifId)
        val n = Notification.Builder(ctx, DevConApp.CH_PAIR)
            .setSmallIcon(R.drawable.ic_notif)
            .setContentTitle("${p.name} wants to pair")
            .setContentText("Code ${p.code} · tap to Accept or Decline")
            .setCategory(Notification.CATEGORY_CALL)
            .setFullScreenIntent(full, true)
            .setContentIntent(full)
            .setAutoCancel(true)
            .setTimeoutAfter(Auth.PAIR_TIMEOUT_MS)
            .build()
        try { nm.notify(p.notifId, n) } catch (_: SecurityException) {}
    }

    fun alert(title: String, text: String) {
        val n = Notification.Builder(ctx, DevConApp.CH_ALERT)
            .setSmallIcon(R.drawable.ic_notif)
            .setContentTitle(title)
            .setContentText(text)
            .setStyle(Notification.BigTextStyle().bigText(text))
            .setAutoCancel(true)
            .setContentIntent(pi(Intent(ctx, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK), 2))
            .build()
        try { nm.notify(DevConApp.NOTIF_ALERT, n) } catch (_: SecurityException) {}
    }

    fun cancel(id: Int) = nm.cancel(id)
}
