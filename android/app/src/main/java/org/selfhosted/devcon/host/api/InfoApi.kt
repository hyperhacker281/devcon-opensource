package org.selfhosted.devcon.host.api

import android.Manifest
import android.app.KeyguardManager
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.PackageManager
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.net.wifi.WifiInfo
import android.net.wifi.WifiManager
import android.os.BatteryManager
import android.os.Build
import android.os.Environment
import android.os.StatFs
import android.os.SystemClock
import org.selfhosted.devcon.BuildConfig
import org.selfhosted.devcon.DevConApp
import org.json.JSONObject

/** GET /v1/info */
object InfoApi {
    fun info(ctx: Context): JSONObject {
        val bat = ctx.registerReceiver(null, IntentFilter(Intent.ACTION_BATTERY_CHANGED))
        val level = bat?.getIntExtra(BatteryManager.EXTRA_LEVEL, -1) ?: -1
        val scale = bat?.getIntExtra(BatteryManager.EXTRA_SCALE, 100) ?: 100
        val status = bat?.getIntExtra(BatteryManager.EXTRA_STATUS, -1) ?: -1
        val charging = status == BatteryManager.BATTERY_STATUS_CHARGING || status == BatteryManager.BATTERY_STATUS_FULL
        val pct = if (level >= 0 && scale > 0) level * 100 / scale else -1

        val st = StatFs(Environment.getExternalStorageDirectory().path)

        val cm = ctx.getSystemService(ConnectivityManager::class.java)
        var netType = "none"
        var ssid: String? = null
        var wifiInfoFromCaps: WifiInfo? = null
        // The default network may be Tailscale's VPN; look at the underlying transports.
        for (n in cm.allNetworks) {
            val caps = cm.getNetworkCapabilities(n) ?: continue
            if (!caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)) continue
            when {
                caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) -> {
                    netType = "wifi"
                    wifiInfoFromCaps = caps.transportInfo as? WifiInfo
                }
                caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) -> if (netType != "wifi") netType = "ethernet"
                caps.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR) -> if (netType == "none") netType = "cellular"
            }
        }
        if (netType == "wifi" && ctx.checkSelfPermission(Manifest.permission.ACCESS_FINE_LOCATION) == PackageManager.PERMISSION_GRANTED) {
            @Suppress("DEPRECATION")
            val raw = wifiInfoFromCaps?.ssid ?: ctx.applicationContext.getSystemService(WifiManager::class.java)?.connectionInfo?.ssid
            ssid = raw?.trim('"')?.takeIf { it.isNotEmpty() && it != "<unknown ssid>" }
        }

        val km = ctx.getSystemService(KeyguardManager::class.java)
        return JSONObject()
            .put("name", DevConApp.prefs.deviceName)
            .put("platform", "android")
            .put("battery", pct)
            .put("charging", charging)
            .put("storage", JSONObject().put("free", st.availableBytes).put("total", st.totalBytes))
            .put("network", JSONObject().put("type", netType).put("ssid", ssid ?: JSONObject.NULL))
            .put("locked", km.isDeviceLocked)
            .put("uptime", SystemClock.elapsedRealtime())
            .put("lan", org.json.JSONArray(org.selfhosted.devcon.net.Tailnet.lanV4(ctx)))
            .put("model", "${Build.MANUFACTURER} ${Build.MODEL}")
            .put("os", "Android ${Build.VERSION.RELEASE} (API ${Build.VERSION.SDK_INT})")
            .put("appVersion", BuildConfig.VERSION_NAME)
            .put("time", System.currentTimeMillis())
    }
}
