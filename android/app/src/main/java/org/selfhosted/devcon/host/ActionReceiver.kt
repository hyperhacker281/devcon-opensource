package org.selfhosted.devcon.host

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import org.selfhosted.devcon.DevConApp

/** Notification actions: Disconnect (ends all sessions) and Stop sharing (kill switch, §1.8). */
class ActionReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        when (intent.action) {
            ACTION_DISCONNECT -> {
                DevConApp.db.audit("owner", "disconnect", "all sessions", "ok")
                Thread { Auth.endAll("disconnected by the phone owner") }.start()
            }
            ACTION_STOP -> {
                DevConApp.db.audit("owner", "sharing.stop", "", "ok")
                HostService.setSharing(context, false)
            }
        }
    }

    companion object {
        const val ACTION_DISCONNECT = "org.selfhosted.devcon.DISCONNECT"
        const val ACTION_STOP = "org.selfhosted.devcon.STOP_SHARING"
    }
}
