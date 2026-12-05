package org.selfhosted.devcon.host

import android.Manifest
import android.content.ComponentName
import android.content.Context
import android.content.pm.PackageManager
import android.os.Environment
import android.provider.Settings
import org.selfhosted.devcon.DevConApp
import org.selfhosted.devcon.host.api.NotifListener
import org.selfhosted.devcon.screen.AdbManager
import org.json.JSONArray
import org.json.JSONObject

/** Android host capabilities (§3) with their toggles and the permissions they need. */
object Capabilities {
    class Cap(val id: String, val label: String, val permissions: List<String>, val special: String? = null, val explain: String)

    val all = listOf(
        Cap("info", "Phone status", emptyList(), explain = "Battery, storage, network, model"),
        Cap("files", "Files", emptyList(), special = "all_files", explain = "Browse, download and upload files (All files access)"),
        Cap("photos", "Photos & videos", listOf(Manifest.permission.READ_MEDIA_IMAGES, Manifest.permission.READ_MEDIA_VIDEO), explain = "Gallery albums and originals"),
        Cap("sms", "Messages", listOf(Manifest.permission.READ_SMS, Manifest.permission.SEND_SMS, Manifest.permission.RECEIVE_SMS), explain = "Read and send SMS (sending needs step-up)"),
        Cap("contacts", "Contacts", listOf(Manifest.permission.READ_CONTACTS), explain = "Names, numbers, e-mails"),
        Cap("calls", "Calls", listOf(Manifest.permission.READ_CALL_LOG, Manifest.permission.CALL_PHONE), explain = "Call history; start a call (step-up)"),
        Cap("notifications", "Notifications", emptyList(), special = "notif_listener", explain = "Mirror and dismiss notifications"),
        Cap("location", "Location", listOf(Manifest.permission.ACCESS_FINE_LOCATION, Manifest.permission.ACCESS_COARSE_LOCATION), special = "bg_location", explain = "Current location + 90-day history kept on this phone"),
        Cap("apps", "Apps", emptyList(), explain = "Installed apps, icons, open an app"),
        Cap("screen", "Screen", emptyList(), special = "adb", explain = "View and control the screen (Wireless debugging, step-up)"),
    )

    fun byId(id: String) = all.firstOrNull { it.id == id }

    fun permsGranted(ctx: Context, c: Cap): Boolean =
        c.permissions.all { ctx.checkSelfPermission(it) == PackageManager.PERMISSION_GRANTED }

    fun specialGranted(ctx: Context, c: Cap): Boolean = when (c.special) {
        "all_files" -> Environment.isExternalStorageManager()
        "notif_listener" -> notificationAccess(ctx)
        "bg_location" -> ctx.checkSelfPermission(Manifest.permission.ACCESS_BACKGROUND_LOCATION) == PackageManager.PERMISSION_GRANTED
        "adb" -> DevConApp.prefs.adbPaired
        else -> true
    }

    /** Usable = toggle on and the essential permissions granted. Background location is optional. */
    fun usable(ctx: Context, id: String): Boolean {
        val c = byId(id) ?: return false
        if (!DevConApp.prefs.capEnabled(id)) return false
        if (!permsGranted(ctx, c)) {
            // Partial grants still allow the read side for sms/calls
            if (id == "sms" && ctx.checkSelfPermission(Manifest.permission.READ_SMS) == PackageManager.PERMISSION_GRANTED) return true
            if (id == "calls" && ctx.checkSelfPermission(Manifest.permission.READ_CALL_LOG) == PackageManager.PERMISSION_GRANTED) return true
            if (id == "photos" && Environment.isExternalStorageManager()) return true
            if (id == "location" &&ctx.checkSelfPermission(Manifest.permission.ACCESS_COARSE_LOCATION) == PackageManager.PERMISSION_GRANTED) return true
            return false
        }
        if (c.special == "bg_location") return true
        // offered even before Wireless debugging is paired: /v1/screen then says how to set it up
        if (c.special == "adb") return true
        return specialGranted(ctx, c)
    }

    fun enabledIds(ctx: Context): List<String> = all.filter { usable(ctx, it.id) }.map { it.id }

    fun notificationAccess(ctx: Context): Boolean {
        val flat = Settings.Secure.getString(ctx.contentResolver, "enabled_notification_listeners") ?: return false
        val me = ComponentName(ctx, NotifListener::class.java).flattenToString()
        return flat.split(':').any { it == me }
    }

    fun toJson(ctx: Context): JSONArray {
        val arr = JSONArray()
        for (c in all) {
            arr.put(JSONObject()
                .put("id", c.id).put("label", c.label).put("explain", c.explain)
                .put("enabled", DevConApp.prefs.capEnabled(c.id))
                .put("granted", permsGranted(ctx, c) && specialGranted(ctx, c))
                .put("usable", usable(ctx, c.id))
                .put("needs", JSONArray(c.permissions.filter { ctx.checkSelfPermission(it) != PackageManager.PERMISSION_GRANTED } +
                    listOfNotNull(c.special?.takeIf { !specialGranted(ctx, c) })))
                .apply { if (c.id == "screen") put("adbConnected", AdbManager.isConnected()) })
        }
        return arr
    }
}
