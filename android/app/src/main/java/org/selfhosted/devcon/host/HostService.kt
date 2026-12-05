package org.selfhosted.devcon.host

import android.Manifest
import android.app.NotificationManager
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.os.Handler
import android.os.HandlerThread
import android.os.IBinder
import android.util.Log
import org.selfhosted.devcon.DevConApp
import org.selfhosted.devcon.host.api.LocationApi
import org.selfhosted.devcon.screen.AdbManager
import org.json.JSONArray
import org.json.JSONObject

/**
 * Foreground host service: keeps the mutual-TLS listener on the Tailscale address, re-binds when the
 * address changes, shows the persistent indicator, records location history, keeps the adb link warm.
 */
class HostService : Service() {
    private val server = HostServer()
    private lateinit var thread: HandlerThread
    private lateinit var handler: Handler
    private var netCallback: ConnectivityManager.NetworkCallback? = null

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        instance = this
        thread = HandlerThread("devcon-host").apply { start() }
        handler = Handler(thread.looper)
        goForeground()
        registerNetwork()
        handler.post(periodic)
        LocationApi.startTracking(this)
        // Wireless debugging stays off unless a screen session runs (it may still be on from before a restart)
        AdbManager.offWhenIdle(this, 5_000) { ScreenRelay.isIdle() }
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (!DevConApp.prefs.sharing) {
            stopSelf()
            return START_NOT_STICKY
        }
        handler.post { rebind() }
        return START_STICKY
    }

    private fun goForeground() {
        var type = ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE
        val bgLoc = checkSelfPermission(Manifest.permission.ACCESS_BACKGROUND_LOCATION) == PackageManager.PERMISSION_GRANTED
        val loc = checkSelfPermission(Manifest.permission.ACCESS_COARSE_LOCATION) == PackageManager.PERMISSION_GRANTED
        if (bgLoc && loc && DevConApp.prefs.capEnabled("location")) type = type or ServiceInfo.FOREGROUND_SERVICE_TYPE_LOCATION
        val n = HostNotifs.hostNotification(null, emptyList())
        if (android.os.Build.VERSION.SDK_INT < 34) { startForeground(DevConApp.NOTIF_HOST, n); return }
        try {
            startForeground(DevConApp.NOTIF_HOST, n, type)
        } catch (e: Exception) {
            Log.w("DevCon/Host", "startForeground with $type failed, retrying specialUse only: $e")
            startForeground(DevConApp.NOTIF_HOST, n, ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE)
        }
    }

    private val periodic = object : Runnable {
        private var ticks = 0
        override fun run() {
            rebind()
            if (ticks++ % 60 == 0) try { DevConApp.db.purge() } catch (_: Exception) {} // hourly retention
            handler.postDelayed(this, 60_000)
        }
    }

    private fun rebind() {
        if (!DevConApp.prefs.sharing) return
        if (!Auth.passwordSet()) { server.stop(); updateNotification(); return }
        server.rebind()
        updateNotification()
    }

    private fun registerNetwork() {
        val cm = getSystemService(ConnectivityManager::class.java)
        val req = NetworkRequest.Builder()
            .removeCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN)
            .build()
        val cb = object : ConnectivityManager.NetworkCallback() {
            override fun onAvailable(network: Network) { handler.postDelayed({ rebind() }, 1500) }
            override fun onLost(network: Network) { handler.postDelayed({ rebind() }, 500) }
            override fun onLinkPropertiesChanged(network: Network, lp: android.net.LinkProperties) { handler.postDelayed({ rebind() }, 500) }
        }
        try { cm.registerNetworkCallback(req, cb, handler); netCallback = cb } catch (e: Exception) { Log.w("DevCon/Host", "net cb: $e") }
    }

    fun updateNotification() {
        if (instance !== this || !DevConApp.prefs.sharing) return
        val clients = Auth.activeSessions().map { it.clientName }
        val addr = server.boundAddresses().firstOrNull()
        val nm = getSystemService(NotificationManager::class.java)
        try { nm.notify(DevConApp.NOTIF_HOST, HostNotifs.hostNotification(addr, clients)) } catch (_: SecurityException) {}
    }

    override fun onDestroy() {
        instance = null
        try { stopForeground(STOP_FOREGROUND_REMOVE) } catch (_: Exception) {}
        try { getSystemService(NotificationManager::class.java).cancel(DevConApp.NOTIF_HOST) } catch (_: Exception) {}
        server.stop()
        Auth.endAll("sharing stopped")
        ScreenRelay.stopAll()
        LocationApi.stopTracking(this)
        netCallback?.let { try { getSystemService(ConnectivityManager::class.java).unregisterNetworkCallback(it) } catch (_: Exception) {} }
        handler.removeCallbacksAndMessages(null)
        thread.quitSafely()
        super.onDestroy()
    }

    companion object {
        @Volatile var instance: HostService? = null
            private set

        fun start(ctx: Context) {
            try {
                ctx.startForegroundService(Intent(ctx, HostService::class.java))
            } catch (e: Exception) {
                Log.w("DevCon/Host", "cannot start host service: $e")
            }
        }

        fun setSharing(ctx: Context, on: Boolean) {
            DevConApp.prefs.sharing = on
            if (on) start(ctx) else {
                Thread { Auth.endAll("sharing stopped") }.start()
                ctx.stopService(Intent(ctx, HostService::class.java))
            }
        }

        /** Re-renders the indicator (sessions changed). Safe from any thread. */
        fun refresh() { instance?.let { s -> s.handler.post { s.updateNotification() } } }

        fun rebindNow() { instance?.let { s -> s.handler.post { s.rebind() } } }

        fun status(): JSONObject {
            val s = instance
            return JSONObject()
                .put("sharing", DevConApp.prefs.sharing)
                .put("running", s != null)
                .put("listening", s?.server?.isListening() == true)
                .put("addresses", JSONArray(s?.server?.boundAddresses() ?: emptyList<String>()))
                .put("port", HostServer.PORT)
                .put("passwordSet", Auth.passwordSet())
                .put("sessions", JSONArray().apply {
                    for (x in Auth.activeSessions()) put(JSONObject().put("client", x.clientName).put("clientId", Auth.clientIdOf(x)).put("since", x.created)
                        .put("lastUsed", x.lastUsed).put("stepUpUntil", x.stepUpUntil))
                })
                .put("pendingPairs", JSONArray().apply {
                    for (p in Auth.pendingList()) put(JSONObject().put("name", p.name).put("code", p.code).put("platform", p.platform))
                })
        }
    }
}
