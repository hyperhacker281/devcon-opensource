package org.selfhosted.devcon

import android.app.Application
import android.app.NotificationChannel
import android.app.NotificationManager
import android.util.Log
import org.selfhosted.devcon.identity.Identity

class DevConApp : Application() {
    lateinit var prefs: Prefs private set
    lateinit var db: Db private set

    override fun onCreate() {
        super.onCreate()
        instance = this
        prefs = Prefs(this)
        db = Db(this)
        createChannels()
        try {
            Identity.init(this)
        } catch (e: Exception) {
            Log.e("DevCon", "identity init failed", e)
        }
        Thread { try { db.purge() } catch (_: Exception) {} }.start()
    }

    private fun createChannels() {
        val nm = getSystemService(NotificationManager::class.java)
        nm.createNotificationChannel(NotificationChannel(CH_HOST, "Sharing status", NotificationManager.IMPORTANCE_LOW).apply {
            description = "Shown while DevCon shares this phone"
            setShowBadge(false)
        })
        nm.createNotificationChannel(NotificationChannel(CH_PAIR, "Pairing requests", NotificationManager.IMPORTANCE_HIGH).apply {
            description = "A device asks to pair with this phone"
        })
        nm.createNotificationChannel(NotificationChannel(CH_ALERT, "Security alerts", NotificationManager.IMPORTANCE_HIGH).apply {
            description = "Wrong passwords, lockouts"
        })
        nm.createNotificationChannel(NotificationChannel(CH_ADB, "Screen setup", NotificationManager.IMPORTANCE_HIGH).apply {
            description = "Wireless debugging pairing code entry"
        })
        nm.createNotificationChannel(NotificationChannel(CH_TRANSFER, "Transfers", NotificationManager.IMPORTANCE_LOW).apply {
            description = "Uploads and downloads"
        })
    }

    companion object {
        const val CH_HOST = "host"
        const val CH_PAIR = "pair"
        const val CH_ALERT = "alert"
        const val CH_ADB = "adb"
        const val CH_TRANSFER = "transfer"

        const val NOTIF_HOST = 1
        const val NOTIF_PAIR_BASE = 1000
        const val NOTIF_ALERT = 2
        const val NOTIF_ADB = 3
        const val NOTIF_TRANSFER_BASE = 5000

        lateinit var instance: DevConApp private set
        val prefs get() = instance.prefs
        val db get() = instance.db
    }
}
