package org.selfhosted.devcon.host.api

import android.content.Intent
import android.content.pm.ApplicationInfo
import android.graphics.Bitmap
import android.graphics.Canvas
import android.provider.Settings
import org.selfhosted.devcon.host.Call
import org.selfhosted.devcon.host.ok
import org.selfhosted.devcon.net.HttpException
import org.selfhosted.devcon.net.Response
import org.selfhosted.devcon.screen.AdbManager
import org.json.JSONArray
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.io.File

/** /v1/apps, /v1/apps/<id>/icon (PNG), /v1/apps/<id>/open (§3). */
object AppsApi {
    fun handle(c: Call, rest: List<String>): Response? {
        val m = c.req.method
        return when {
            rest.isEmpty() && m == "GET" -> list(c)
            rest.size == 2 && rest[1] == "icon" && m == "GET" -> icon(c, rest[0])
            rest.size == 2 && rest[1] == "open" && m == "POST" -> open(c, rest[0])
            else -> null
        }
    }

    @Suppress("DEPRECATION")
    private fun list(c: Call): Response {
        val pm = c.ctx.packageManager
        val arr = JSONArray()
        val launchable = pm.queryIntentActivities(Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_LAUNCHER), 0)
            .map { it.activityInfo.packageName }.toHashSet()
        for (p in pm.getInstalledPackages(0)) {
            val ai = p.applicationInfo ?: continue
            var size = File(ai.sourceDir ?: "").length()
            ai.splitSourceDirs?.forEach { size += File(it).length() }
            arr.put(JSONObject()
                .put("id", p.packageName)
                .put("name", pm.getApplicationLabel(ai).toString())
                .put("version", p.versionName ?: "")
                .put("size", size)
                .put("system", (ai.flags and ApplicationInfo.FLAG_SYSTEM) != 0)
                .put("launchable", p.packageName in launchable)
                .put("enabled", ai.enabled)
                .put("installed", p.firstInstallTime)
                .put("updated", p.lastUpdateTime))
        }
        return Response.json(arr)
    }

    private fun icon(c: Call, id: String): Response {
        val d = try { c.ctx.packageManager.getApplicationIcon(id) } catch (e: Exception) { throw HttpException(404, "not_found", "No such app") }
        val px = 96
        val bmp = Bitmap.createBitmap(px, px, Bitmap.Config.ARGB_8888)
        val canvas = Canvas(bmp)
        d.setBounds(0, 0, px, px)
        d.draw(canvas)
        val out = ByteArrayOutputStream()
        bmp.compress(Bitmap.CompressFormat.PNG, 100, out)
        return Response.bytes(out.toByteArray(), "image/png").apply { headers["Cache-Control"] = "private, max-age=86400" }
    }

    private fun open(c: Call, id: String): Response {
        c.req.auditTarget = id
        val intent = c.ctx.packageManager.getLaunchIntentForPackage(id) ?: throw HttpException(404, "not_found", "App has no launcher entry")
        // Starting activities from the background is restricted. Prefer the adb shell (screen setup),
        // then a direct start (works with "Display over other apps").
        if (AdbManager.isConnected()) {
            val comp = intent.component
            if (comp != null && AdbManager.shellQuiet("am start -n ${comp.flattenToShortString()}")) return ok()
        }
        if (!Settings.canDrawOverlays(c.ctx)) {
            throw HttpException(409, "unsupported", "Turn on screen sharing setup or allow 'Display over other apps' for DevCon to open apps remotely")
        }
        c.ctx.startActivity(intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
        return ok()
    }
}
