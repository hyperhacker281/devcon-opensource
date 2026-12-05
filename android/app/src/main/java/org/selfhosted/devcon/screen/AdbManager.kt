package org.selfhosted.devcon.screen

import android.Manifest
import android.app.Notification
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.RemoteInput
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.os.Build
import android.provider.Settings
import android.util.Log
import org.selfhosted.devcon.DevConApp
import org.selfhosted.devcon.R
import io.github.muntashirakon.adb.AbsAdbConnectionManager
import io.github.muntashirakon.adb.AdbStream
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.InetAddress
import java.net.NetworkInterface
import java.security.PrivateKey
import java.security.cert.Certificate
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger

/**
 * PROTOCOL §5: DevCon pairs with this phone's OWN adbd over Wireless debugging (pairing code entered by
 * the owner), then connects to it on 127.0.0.1. DevCon never runs `adb tcpip`. Wireless debugging (adbd's
 * pairing-protected TLS port on Wi-Fi) is kept off and switched on only while a screen session runs - see below.
 */
object AdbManager {
    private const val TAG = "DevCon/Adb"
    const val SERVICE_PAIRING = "_adb-tls-pairing._tcp"
    const val SERVICE_CONNECT = "_adb-tls-connect._tcp"

    private class Conn(private val ctx: Context) : AbsAdbConnectionManager() {
        init {
            setApi(Build.VERSION.SDK_INT)
            setTimeout(10, TimeUnit.SECONDS)
        }
        override fun getPrivateKey(): PrivateKey = AdbKeys.get(ctx).first
        override fun getCertificate(): Certificate = AdbKeys.get(ctx).second
        override fun getDeviceName(): String = "DevCon"
    }

    @Volatile private var conn: Conn? = null
    private val worker = Executors.newSingleThreadExecutor { r -> Thread(r, "devcon-adb").apply { isDaemon = true } }
    @Volatile var lastError: String? = null
        private set
    @Volatile var discoveredPairingPort: Int = 0
        private set

    private fun manager(ctx: Context): Conn = conn ?: synchronized(this) {
        conn ?: Conn(ctx.applicationContext).also { conn = it }
    }

    fun isConnected(): Boolean = try { conn?.isConnected == true } catch (e: Exception) { false }

    fun status(): String = when {
        !DevConApp.prefs.adbPaired -> "not_paired"
        isConnected() -> "connected"
        else -> "disconnected"
    }

    // ------------------------------------------------------------------ pairing

    /** Pairs with the phone's adbd. [port] = port shown in "Pair device with pairing code". */
    fun pair(ctx: Context, port: Int, code: String): Boolean {
        return try {
            val ok = manager(ctx).pair("127.0.0.1", port, code.filter { it.isDigit() })
            if (ok) {
                DevConApp.prefs.adbPaired = true
                lastError = null
            } else lastError = "Pairing failed"
            ok
        } catch (e: Exception) {
            Log.w(TAG, "pair failed", e)
            lastError = "Pairing failed: ${e.message ?: e.javaClass.simpleName}"
            false
        }
    }

    /** Connects to the Wireless-debugging port (found via mDNS on this phone; falls back to the last port). */
    @Synchronized
    fun connect(ctx: Context, timeoutMs: Long = 15_000): Boolean {
        if (isConnected()) return true
        if (!DevConApp.prefs.adbPaired) { lastError = "Screen sharing is not set up"; return false }
        val ports = LinkedHashSet<Int>()
        discover(ctx, SERVICE_CONNECT, timeoutMs)?.let { ports.add(it) }
        DevConApp.prefs.adbLastPort.takeIf { it > 0 }?.let { ports.add(it) }
        if (ports.isEmpty()) { lastError = "Wireless debugging is off or not reachable (needs Wi-Fi)"; return false }
        for (p in ports) {
            try {
                if (manager(ctx).connect("127.0.0.1", p)) {
                    DevConApp.prefs.adbLastPort = p
                    lastError = null
                    afterConnect(ctx)
                    return true
                }
            } catch (e: Exception) {
                Log.w(TAG, "connect $p failed: $e")
                lastError = "Could not connect to Wireless debugging: ${e.message ?: e.javaClass.simpleName}"
                if (e.javaClass.simpleName == "AdbPairingRequiredException") {
                    DevConApp.prefs.adbPaired = false
                    lastError = "Android forgot the pairing - pair again"
                }
                try { conn?.disconnect() } catch (_: Exception) {}
                conn = null
            }
        }
        return false
    }

    private fun afterConnect(ctx: Context) {
        // Lets DevCon switch Wireless debugging on for a screen session and off again afterwards.
        if (ctx.checkSelfPermission(Manifest.permission.WRITE_SECURE_SETTINGS) != PackageManager.PERMISSION_GRANTED) {
            shellQuiet("pm grant ${ctx.packageName} android.permission.WRITE_SECURE_SETTINGS")
        }
    }

    fun disconnect() {
        try { conn?.disconnect() } catch (_: Exception) {}
    }

    /** Forget the adb key and pairing (owner action). */
    fun forget(ctx: Context) {
        try { conn?.close() } catch (_: Exception) {}
        conn = null
        AdbKeys.reset(ctx)
        DevConApp.prefs.adbPaired = false
        DevConApp.prefs.adbLastPort = 0
    }

    private fun onWifi(ctx: Context): Boolean {
        val cm = ctx.getSystemService(ConnectivityManager::class.java)
        @Suppress("DEPRECATION")
        return cm.allNetworks.any { cm.getNetworkCapabilities(it)?.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) == true }
    }

    // ------------------------------------------------------------------ Wireless debugging on/off
    //
    // Wireless debugging stays OFF unless a screen session needs it. If the owner allows DevCon to manage it
    // (prefs.adbAutoWifi, WRITE_SECURE_SETTINGS granted once over our own adb, Developer options on), DevCon switches it
    // on when a screen session starts and off again a few seconds after the last screen session ended, and on service
    // start when no session runs. It is NOT switched off during a session: the scrcpy server and its video/control
    // sockets run over this adb connection, which adbd drops when Wireless debugging goes off.

    private val timer = Executors.newSingleThreadScheduledExecutor { r -> Thread(r, "devcon-adb-off").apply { isDaemon = true } }
    @Volatile private var lastScreenStart = 0L

    private fun canManage(ctx: Context): Boolean {
        val cr = ctx.contentResolver
        return DevConApp.prefs.adbAutoWifi &&
            ctx.checkSelfPermission(Manifest.permission.WRITE_SECURE_SETTINGS) == PackageManager.PERMISSION_GRANTED &&
            Settings.Global.getInt(cr, Settings.Global.DEVELOPMENT_SETTINGS_ENABLED, 0) == 1
    }

    private fun wirelessDebuggingOn(ctx: Context): Boolean = Settings.Global.getInt(ctx.contentResolver, "adb_wifi_enabled", 0) == 1

    /**
     * Before a screen session: switches Wireless debugging on (when DevCon may manage it) and connects to this phone's
     * adbd. False with [lastError] set when screen sharing can't run now.
     */
    @Synchronized
    fun startForScreen(ctx: Context, timeoutMs: Long = 10_000): Boolean {
        val app = ctx.applicationContext
        lastScreenStart = System.currentTimeMillis()
        if (isConnected()) return true
        if (!DevConApp.prefs.adbPaired) { lastError = "Screen sharing is not set up"; return false }
        try {
            if (!wirelessDebuggingOn(app) && canManage(app)) {
                if (!onWifi(app)) { lastError = "Wireless debugging needs Wi-Fi"; return false }
                Settings.Global.putInt(app.contentResolver, "adb_wifi_enabled", 1)
                Thread.sleep(3000)
            }
        } catch (e: Exception) {
            Log.w(TAG, "wireless debugging on: $e")
        }
        return connect(app, timeoutMs)
    }

    /**
     * Switches Wireless debugging off after [delayMs] if [idle] still says no screen session runs. A screen session that
     * started in the last 20 s (it may not have reached [idle]'s bookkeeping yet) postpones the check. Only when DevCon
     * may manage the setting; never touches it otherwise.
     */
    fun offWhenIdle(ctx: Context, delayMs: Long, idle: () -> Boolean) {
        val app = ctx.applicationContext
        try {
            timer.schedule(Runnable { offNow(app, idle) }, delayMs, TimeUnit.MILLISECONDS)
        } catch (e: Exception) {
            Log.w(TAG, "schedule off: $e")
        }
    }

    private fun offNow(app: Context, idle: () -> Boolean) {
        try {
            var retry = false
            synchronized(this) {
                if (!idle()) return@synchronized
                if (System.currentTimeMillis() - lastScreenStart < 20_000) { retry = true; return@synchronized }
                if (!canManage(app) || !wirelessDebuggingOn(app)) return@synchronized
                try { conn?.disconnect() } catch (_: Exception) {}
                conn = null
                Settings.Global.putInt(app.contentResolver, "adb_wifi_enabled", 0)
                Log.i(TAG, "Wireless debugging switched off (no screen session)")
            }
            if (retry) offWhenIdle(app, 20_000, idle)
        } catch (e: Exception) {
            Log.w(TAG, "wireless debugging off: $e")
        }
    }

    // ------------------------------------------------------------------ streams

    fun open(destination: String): AdbStream {
        val c = conn ?: throw IOException("adb not connected")
        return c.openStream(destination)
    }

    /** Runs a shell command and returns its output (stdout+stderr). */
    fun shell(cmd: String, timeoutMs: Long = 15_000): String {
        val s = open("shell:$cmd")
        val out = ByteArrayOutputStream()
        val deadline = System.currentTimeMillis() + timeoutMs
        s.openInputStream().use { input ->
            val buf = ByteArray(8192)
            while (System.currentTimeMillis() < deadline) {
                val n = try { input.read(buf) } catch (e: IOException) { -1 }
                if (n < 0) break
                out.write(buf, 0, n)
            }
        }
        try { s.close() } catch (_: Exception) {}
        return out.toString("UTF-8")
    }

    fun shellQuiet(cmd: String): Boolean = try {
        val out = shell(cmd)
        !out.contains("Error", true) && !out.contains("Exception", true)
    } catch (e: Exception) { Log.w(TAG, "shell '$cmd': $e"); false }

    /** adb "sync:" SEND — writes [data] to [remotePath] on the device (as the shell user). */
    fun push(data: ByteArray, remotePath: String, mode: Int = "644".toInt(8)) {
        val s = open("sync:")
        try {
            val out: OutputStream = s.openOutputStream()
            val input: InputStream = s.openInputStream()
            val spec = "$remotePath,$mode".toByteArray(Charsets.UTF_8)
            out.write(syncHeader("SEND", spec.size)); out.write(spec)
            var off = 0
            while (off < data.size) {
                val n = minOf(32 * 1024, data.size - off)
                out.write(syncHeader("DATA", n)); out.write(data, off, n)
                off += n
            }
            out.write(syncHeader("DONE", (System.currentTimeMillis() / 1000).toInt()))
            out.flush()
            val resp = ByteArray(8)
            readFully(input, resp)
            val id = String(resp, 0, 4, Charsets.US_ASCII)
            if (id != "OKAY") {
                val len = le32(resp, 4)
                val msg = ByteArray(minOf(len, 4096)).also { readFully(input, it) }
                throw IOException("push failed: ${String(msg)}")
            }
            out.write(syncHeader("QUIT", 0)); out.flush()
        } finally {
            try { s.close() } catch (_: Exception) {}
        }
    }

    private fun syncHeader(id: String, v: Int): ByteArray {
        val b = ByteArray(8)
        System.arraycopy(id.toByteArray(Charsets.US_ASCII), 0, b, 0, 4)
        b[4] = v.toByte(); b[5] = (v shr 8).toByte(); b[6] = (v shr 16).toByte(); b[7] = (v shr 24).toByte()
        return b
    }

    private fun le32(b: ByteArray, o: Int) = (b[o].toInt() and 0xff) or ((b[o + 1].toInt() and 0xff) shl 8) or
        ((b[o + 2].toInt() and 0xff) shl 16) or ((b[o + 3].toInt() and 0xff) shl 24)

    fun readFully(input: InputStream, b: ByteArray, off: Int = 0, len: Int = b.size) {
        var o = off
        while (o < off + len) {
            val n = input.read(b, o, off + len - o)
            if (n < 0) throw IOException("adb stream closed")
            o += n
        }
    }

    // ------------------------------------------------------------------ mDNS on this phone

    private fun localAddresses(): Set<String> {
        val set = HashSet<String>()
        try {
            for (ni in NetworkInterface.getNetworkInterfaces()) for (a in ni.inetAddresses) set.add((a.hostAddress ?: "").substringBefore('%'))
        } catch (_: Exception) {}
        return set
    }

    /** Finds the port of this phone's own adb service of [type] via NSD; null on timeout. */
    @Suppress("DEPRECATION")
    fun discover(ctx: Context, type: String, timeoutMs: Long): Int? {
        val nsd = ctx.getSystemService(NsdManager::class.java)
        val local = localAddresses()
        val found = AtomicInteger(0)
        val latch = CountDownLatch(1)
        val resolving = Executors.newSingleThreadExecutor()
        val listener = object : NsdManager.DiscoveryListener {
            override fun onDiscoveryStarted(serviceType: String) {}
            override fun onDiscoveryStopped(serviceType: String) {}
            override fun onStartDiscoveryFailed(serviceType: String, errorCode: Int) { latch.countDown() }
            override fun onStopDiscoveryFailed(serviceType: String, errorCode: Int) {}
            override fun onServiceLost(serviceInfo: NsdServiceInfo) {}
            override fun onServiceFound(info: NsdServiceInfo) {
                resolving.execute {
                    val done = CountDownLatch(1)
                    try {
                        nsd.resolveService(info, object : NsdManager.ResolveListener {
                            override fun onResolveFailed(serviceInfo: NsdServiceInfo, errorCode: Int) { done.countDown() }
                            override fun onServiceResolved(r: NsdServiceInfo) {
                                val host: InetAddress? = r.host
                                val addr = (host?.hostAddress ?: "").substringBefore('%')
                                if (addr in local || host?.isLoopbackAddress == true) {
                                    found.set(r.port)
                                    latch.countDown()
                                }
                                done.countDown()
                            }
                        })
                        done.await(5, TimeUnit.SECONDS)
                    } catch (_: Exception) {}
                }
            }
        }
        try {
            nsd.discoverServices(type, NsdManager.PROTOCOL_DNS_SD, listener)
            latch.await(timeoutMs, TimeUnit.MILLISECONDS)
        } catch (e: Exception) {
            Log.w(TAG, "nsd: $e")
        } finally {
            try { nsd.stopServiceDiscovery(listener) } catch (_: Exception) {}
            resolving.shutdownNow()
        }
        return found.get().takeIf { it > 0 }
    }

    // ------------------------------------------------------------------ pairing UX

    /**
     * Shows a notification with an inline reply box so the owner can type the Wireless-debugging pairing
     * code while Android's "Pair device with pairing code" dialog stays open, and starts looking for the
     * pairing port in the background.
     */
    fun startPairingFlow(ctx: Context) {
        showPairNotification(ctx, "Open Wireless debugging → Pair device with pairing code, then type the 6-digit code here.")
        worker.execute {
            discoveredPairingPort = discover(ctx, SERVICE_PAIRING, 180_000) ?: 0
            if (discoveredPairingPort > 0) showPairNotification(ctx, "Pairing service found (port $discoveredPairingPort). Type the 6-digit code.")
        }
        try {
            ctx.startActivity(Intent(Settings.ACTION_APPLICATION_DEVELOPMENT_SETTINGS)
                .putExtra(":settings:fragment_args_key", "toggle_adb_wireless")
                .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
        } catch (_: Exception) {}
    }

    fun showPairNotification(ctx: Context, text: String, done: Boolean = false) {
        val nm = ctx.getSystemService(NotificationManager::class.java)
        val b = Notification.Builder(ctx, DevConApp.CH_ADB)
            .setSmallIcon(R.drawable.ic_notif)
            .setContentTitle("DevCon screen setup")
            .setContentText(text)
            .setStyle(Notification.BigTextStyle().bigText(text))
            .setOnlyAlertOnce(true)
            .setAutoCancel(done)
        if (!done) {
            val remote = RemoteInput.Builder(AdbPairReceiver.KEY_CODE)
                .setLabel("Pairing code (or \"port code\")")
                .build()
            val pi = PendingIntent.getBroadcast(ctx, 77, Intent(ctx, AdbPairReceiver::class.java),
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_MUTABLE)
            b.addAction(Notification.Action.Builder(null, "Enter code", pi).addRemoteInput(remote).build())
        }
        try { nm.notify(DevConApp.NOTIF_ADB, b.build()) } catch (_: SecurityException) {}
    }

    /** Called with the code (and optional port) typed by the owner. Runs pairing + first connect + setup. */
    fun pairAsync(ctx: Context, port: Int?, code: String, onDone: ((Boolean, String) -> Unit)? = null) {
        val app = ctx.applicationContext
        worker.execute {
            val p = port ?: discoveredPairingPort.takeIf { it > 0 } ?: discover(app, SERVICE_PAIRING, 8_000)
            val (ok, msg) = if (p == null) {
                false to "Pairing port not found. Keep the 'Pair device with pairing code' dialog open, or type \"port code\"."
            } else if (!pair(app, p, code)) {
                false to (lastError ?: "Pairing failed")
            } else if (!connect(app, 15_000)) {
                true to "Paired. Connection pending: ${lastError ?: "will retry"}"
            } else {
                val prep = try { ScrcpySession.prepare(app); null } catch (e: Exception) { e.message }
                true to (if (prep == null) "Screen sharing is ready." else "Paired, but scrcpy setup failed: $prep")
            }
            showPairNotification(app, msg, done = ok)
            // setup done: Wireless debugging goes back off until a screen session needs it
            if (ok) offWhenIdle(app, 3_000) { org.selfhosted.devcon.host.ScreenRelay.isIdle() }
            onDone?.invoke(ok, msg)
        }
    }
}
