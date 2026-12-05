package org.selfhosted.devcon.host.api

import android.Manifest
import android.content.Context
import android.content.pm.PackageManager
import android.location.Location
import android.location.LocationListener
import android.location.LocationManager
import android.os.CancellationSignal
import android.os.Looper
import org.selfhosted.devcon.DevConApp
import org.selfhosted.devcon.host.Call
import org.selfhosted.devcon.net.HttpException
import org.selfhosted.devcon.net.Response
import org.json.JSONObject
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

/**
 * /v1/location and /v1/location/history (§3). No Play Services: LocationManager network/GPS/passive.
 * History is recorded by the host service (every ~5 min / 50 m, network provider + passive fixes) and
 * kept 90 days in the local database only.
 */
object LocationApi {
    private val exec = Executors.newSingleThreadExecutor()
    private var listener: LocationListener? = null

    private fun granted(ctx: Context) =
        ctx.checkSelfPermission(Manifest.permission.ACCESS_FINE_LOCATION) == PackageManager.PERMISSION_GRANTED ||
            ctx.checkSelfPermission(Manifest.permission.ACCESS_COARSE_LOCATION) == PackageManager.PERMISSION_GRANTED

    fun handle(c: Call, rest: List<String>): Response? {
        if (c.req.method != "GET") return null
        return when {
            rest.isEmpty() -> current(c)
            rest.size == 1 && rest[0] == "history" -> {
                val now = System.currentTimeMillis()
                val from = c.req.qLong("from") ?: (now - 86_400_000L)
                val to = c.req.qLong("to") ?: now
                Response.json(DevConApp.db.locations(from, to))
            }
            else -> null
        }
    }

    private fun json(l: Location) = JSONObject().put("lat", l.latitude).put("lon", l.longitude)
        .put("acc", l.accuracy.toDouble()).put("time", l.time).put("provider", l.provider ?: "unknown")

    @Suppress("MissingPermission")
    private fun current(c: Call): Response {
        if (!granted(c.ctx)) throw HttpException(403, "forbidden", "Location permission not granted on the phone")
        val lm = c.ctx.getSystemService(LocationManager::class.java)
        if (!lm.isLocationEnabled) throw HttpException(503, "unsupported", "Location is switched off on the phone")
        // Try a fresh fix (network first, it is fast indoors), max ~10 s, then fall back to the last known.
        var fresh: Location? = null
        val fine = c.ctx.checkSelfPermission(Manifest.permission.ACCESS_FINE_LOCATION) == PackageManager.PERMISSION_GRANTED
        val providers = listOf(LocationManager.NETWORK_PROVIDER, LocationManager.GPS_PROVIDER)
            .filter { lm.isProviderEnabled(it) && (it != LocationManager.GPS_PROVIDER || fine) }
        for (p in providers) {
            val latch = CountDownLatch(1)
            val cancel = CancellationSignal()
            try {
                lm.getCurrentLocation(p, cancel, exec) { loc -> fresh = loc; latch.countDown() }
                if (!latch.await(if (p == LocationManager.GPS_PROVIDER) 8 else 5, TimeUnit.SECONDS)) cancel.cancel()
            } catch (e: Exception) { cancel.cancel() }
            if (fresh != null) break
        }
        val best = fresh ?: lm.getProviders(true).mapNotNull { try { lm.getLastKnownLocation(it) } catch (e: Exception) { null } }
            .maxByOrNull { it.time }
            ?: throw HttpException(404, "not_found", "No location available yet")
        record(best)
        return Response.json(json(best))
    }

    private fun record(l: Location) {
        try { DevConApp.db.addLocation(l.time, l.latitude, l.longitude, l.accuracy, l.provider ?: "unknown") } catch (_: Exception) {}
    }

    @Suppress("MissingPermission")
    @Synchronized
    fun startTracking(ctx: Context) {
        if (listener != null) return
        if (!granted(ctx) || !DevConApp.prefs.capEnabled("location")) return
        val lm = ctx.getSystemService(LocationManager::class.java)
        val l = LocationListener { loc ->
            val last = DevConApp.db.lastLocationTime()
            if (loc.time - last >= 60_000L) exec.execute { record(loc) }
        }
        try {
            if (lm.allProviders.contains(LocationManager.NETWORK_PROVIDER))
                lm.requestLocationUpdates(LocationManager.NETWORK_PROVIDER, 5 * 60_000L, 50f, l, Looper.getMainLooper())
            if (lm.allProviders.contains(LocationManager.PASSIVE_PROVIDER))
                lm.requestLocationUpdates(LocationManager.PASSIVE_PROVIDER, 5 * 60_000L, 50f, l, Looper.getMainLooper())
            listener = l
        } catch (e: Exception) {
            android.util.Log.w("DevCon/Location", "tracking not started: $e")
        }
    }

    @Synchronized
    fun stopTracking(ctx: Context) {
        val l = listener ?: return
        try { ctx.getSystemService(LocationManager::class.java).removeUpdates(l) } catch (_: Exception) {}
        listener = null
    }
}
