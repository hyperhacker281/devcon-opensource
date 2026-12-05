package org.selfhosted.devcon.host

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import org.selfhosted.devcon.DevConApp

/** Starts the host after boot / app update when sharing is on. */
class BootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action == Intent.ACTION_BOOT_COMPLETED || intent.action == Intent.ACTION_MY_PACKAGE_REPLACED) {
            if (DevConApp.prefs.sharing && Auth.passwordSet()) HostService.start(context)
        }
    }
}
