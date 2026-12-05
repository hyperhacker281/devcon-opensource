package org.selfhosted.devcon

import android.content.Context
import android.content.SharedPreferences
import android.os.Build
import android.provider.Settings

/** Small settings store (SharedPreferences, app-private, excluded from backup). */
class Prefs(private val ctx: Context) {
    val sp: SharedPreferences = ctx.getSharedPreferences("devcon", Context.MODE_PRIVATE)

    var sharing: Boolean
        get() = sp.getBoolean("sharing", true)
        set(v) = sp.edit().putBoolean("sharing", v).apply()

    var deviceName: String
        get() = sp.getString("device_name", null)
            ?: Settings.Global.getString(ctx.contentResolver, Settings.Global.DEVICE_NAME)
            ?: (Build.MANUFACTURER.replaceFirstChar { it.uppercase() } + " " + Build.MODEL)
        set(v) = sp.edit().putString("device_name", v).apply()

    // Connection password: PBKDF2-HMAC-SHA256, 310k iterations, 16-byte salt (§1.5)
    var pwHash: String?
        get() = sp.getString("pw_hash", null)
        set(v) = sp.edit().putString("pw_hash", v).apply()
    var pwSalt: String?
        get() = sp.getString("pw_salt", null)
        set(v) = sp.edit().putString("pw_salt", v).apply()
    var pwIterations: Int
        get() = sp.getInt("pw_iter", 310_000)
        set(v) = sp.edit().putInt("pw_iter", v).apply()

    fun capEnabled(id: String): Boolean = sp.getBoolean("cap_$id", true)
    fun setCap(id: String, on: Boolean) = sp.edit().putBoolean("cap_$id", on).apply()

    // Screen (adb self-pairing)
    var adbPaired: Boolean
        get() = sp.getBoolean("adb_paired", false)
        set(v) = sp.edit().putBoolean("adb_paired", v).apply()
    var adbAutoWifi: Boolean
        get() = sp.getBoolean("adb_auto_wifi", true)
        set(v) = sp.edit().putBoolean("adb_auto_wifi", v).apply()
    var adbLastPort: Int
        get() = sp.getInt("adb_last_port", 0)
        set(v) = sp.edit().putInt("adb_last_port", v).apply()

    // Client: extra addresses to probe in peers.discover (MagicDNS names or 100.x IPs)
    var knownHosts: Set<String>
        get() = sp.getStringSet("known_hosts", emptySet()) ?: emptySet()
        set(v) = sp.edit().putStringSet("known_hosts", HashSet(v)).apply()

    var onboarded: Boolean
        get() = sp.getBoolean("onboarded", false)
        set(v) = sp.edit().putBoolean("onboarded", v).apply()
}
