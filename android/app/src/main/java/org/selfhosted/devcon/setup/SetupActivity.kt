package org.selfhosted.devcon.setup

import android.Manifest
import android.annotation.SuppressLint
import android.app.Activity
import android.app.NotificationManager
import android.content.ComponentName
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.PowerManager
import android.provider.Settings
import android.view.View
import android.widget.CompoundButton
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.Switch
import android.widget.Toast
import org.selfhosted.devcon.DevConApp
import org.selfhosted.devcon.host.Auth
import org.selfhosted.devcon.host.Capabilities
import org.selfhosted.devcon.host.HostService
import org.selfhosted.devcon.host.api.NotifListener
import org.selfhosted.devcon.identity.Identity
import org.selfhosted.devcon.net.Tailnet
import org.selfhosted.devcon.screen.AdbManager
import org.selfhosted.devcon.screen.ScrcpySession
import org.selfhosted.devcon.util.Ui
import java.text.DateFormat
import java.util.Date

/**
 * Native onboarding / permissions / screen setup for the host side. Everything that needs a system
 * permission screen lives here; the shared web UI links to it via host.openSetup.
 */
@SuppressLint("UseSwitchCompatOrMaterialCode", "SetTextI18n")
class SetupActivity : Activity() {
    companion object { const val EXTRA_SECTION = "section" }

    private lateinit var root: LinearLayout
    private lateinit var scroll: ScrollView
    private val prefs get() = DevConApp.prefs

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        root = Ui.column(this, 16)
        scroll = ScrollView(this).apply { addView(root); isFillViewport = true }
        setContentView(scroll)
    }

    override fun onResume() {
        super.onResume()
        render()
        if (intent.getStringExtra(EXTRA_SECTION) == "screen") {
            intent.removeExtra(EXTRA_SECTION)
            scroll.post { root.findViewWithTag<View>("screen")?.let { scroll.smoothScrollTo(0, it.top) } }
        }
    }

    private fun card(title: String, tag: String? = null): LinearLayout {
        val c = Ui.card(this)
        if (tag != null) c.tag = tag
        c.addView(Ui.text(this, title, 17f, bold = true))
        root.addView(c, Ui.lp(this, 14))
        return c
    }

    private fun line(parent: LinearLayout, text: String, muted: Boolean = false, size: Float = 14f) =
        parent.addView(Ui.text(this, text, size, muted = muted), Ui.lp(this, 4))

    /** Forgotten connection password: the phone's own screen lock (PIN / pattern / fingerprint) proves it's the owner,
     *  then the old password is removed and a new one can be set. Pairings and keys stay. */
    private fun forgotPassword() {
        val prompt = android.hardware.biometrics.BiometricPrompt.Builder(this)
            .setTitle("Reset DevCon password")
            .setSubtitle("Unlock with your phone's PIN, pattern or fingerprint")
            .setAllowedAuthenticators(android.hardware.biometrics.BiometricManager.Authenticators.BIOMETRIC_STRONG or
                android.hardware.biometrics.BiometricManager.Authenticators.DEVICE_CREDENTIAL)
            .build()
        prompt.authenticate(android.os.CancellationSignal(), mainExecutor,
            object : android.hardware.biometrics.BiometricPrompt.AuthenticationCallback() {
                override fun onAuthenticationSucceeded(result: android.hardware.biometrics.BiometricPrompt.AuthenticationResult) {
                    Auth.clearPassword()
                    DevConApp.db.audit("owner", "host.resetPassword", "", "ok")
                    toast("Old password removed - set a new one")
                    render()
                }
                override fun onAuthenticationError(code: Int, msg: CharSequence) { toast(msg.toString()) }
            })
    }

    private fun button(parent: LinearLayout, label: String, danger: Boolean = false, onClick: () -> Unit) =
        parent.addView(Ui.button(this, label, danger, onClick), Ui.lp(this, 8))

    private fun switch(parent: LinearLayout, label: String, checked: Boolean, onChange: (Boolean) -> Unit) {
        val s = Switch(this).apply {
            text = label
            isChecked = checked
            setTextColor(androidx.core.content.ContextCompat.getColor(this@SetupActivity, org.selfhosted.devcon.R.color.fg))
            setOnCheckedChangeListener { _: CompoundButton, v: Boolean -> onChange(v) }
        }
        parent.addView(s, Ui.lp(this, 6))
    }

    private fun granted(p: String) = checkSelfPermission(p) == PackageManager.PERMISSION_GRANTED

    private fun toast(s: String) = Toast.makeText(this, s, Toast.LENGTH_LONG).show()

    private fun openSettings(action: String, withPackage: Boolean = true) {
        try {
            val i = Intent(action)
            if (withPackage) i.data = Uri.parse("package:$packageName")
            startActivity(i)
        } catch (e: Exception) {
            try { startActivity(Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:$packageName"))) } catch (_: Exception) {}
        }
    }

    @SuppressLint("BatteryLife")
    private fun render() {
        root.removeAllViews()
        root.addView(Ui.text(this, "DevCon setup", 26f, bold = true))
        line(root, "This phone: ${prefs.deviceName} · id ${Identity.deviceId}" + if (Identity.strongBox) " · key in StrongBox" else " · key in hardware keystore", muted = true, size = 13f)

        // ---------- sharing + password ----------
        val share = card("1 · Sharing")
        val addr = Tailnet.addresses().firstOrNull()?.let { Tailnet.show(it) }
        line(share, if (addr != null) "Tailscale address: $addr (DevCon listens only here, port 47100)"
            else "Tailscale is not connected - DevCon will not listen until it is.", muted = addr == null)
        line(share, if (Auth.passwordSet()) "Connection password: set" else "Connection password: not set (needed before anyone can connect)")
        val cur = Ui.input(this, "Current password", password = true)
        val pw1 = Ui.input(this, "New password (min. 8 characters)", password = true)
        val pw2 = Ui.input(this, "Repeat new password", password = true)
        if (Auth.passwordSet()) share.addView(cur, Ui.lp(this, 6))
        share.addView(pw1, Ui.lp(this, 6)); share.addView(pw2, Ui.lp(this, 6))
        button(share, if (Auth.passwordSet()) "Change password" else "Set password") {
            val a = pw1.text.toString(); val b = pw2.text.toString(); val c = cur.text.toString()
            when {
                a.length < 8 -> toast("At least 8 characters")
                a != b -> toast("The passwords differ")
                else -> Thread {
                    val okCur = !Auth.passwordSet() || Auth.checkPassword(c)
                    if (okCur) { Auth.setPassword(a); DevConApp.db.audit("owner", "host.setPassword", "", "ok") }
                    runOnUiThread {
                        if (!okCur) toast("Current password is wrong")
                        else { toast("Password saved"); if (prefs.sharing) HostService.start(this); render() }
                    }
                }.start()
            }
        }
        if (Auth.passwordSet()) button(share, "Forgot password? Reset with phone unlock") { forgotPassword() }
        switch(share, "Share this phone (host on)", prefs.sharing) { on ->
            if (on && !Auth.passwordSet()) { toast("Set a password first"); render(); return@switch }
            HostService.setSharing(this, on)
        }
        val pm = getSystemService(PowerManager::class.java)
        if (!pm.isIgnoringBatteryOptimizations(packageName)) {
            line(share, "Battery optimisation can stop DevCon in the background.", muted = true)
            button(share, "Allow running in background") { openSettings(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS) }
        } else line(share, "✓ Runs in the background (battery optimisation off)", muted = true)
        val nm = getSystemService(NotificationManager::class.java)
        if (Build.VERSION.SDK_INT >= 34 && !nm.canUseFullScreenIntent()) {
            line(share, "Pairing requests should pop up full screen.", muted = true)
            button(share, "Allow full-screen pairing requests") { openSettings(Settings.ACTION_MANAGE_APP_USE_FULL_SCREEN_INTENT) }
        }
        if (!Settings.canDrawOverlays(this)) {
            line(share, "Optional: 'Display over other apps' lets DevCon open apps remotely without screen setup.", muted = true)
            button(share, "Allow display over other apps") { openSettings(Settings.ACTION_MANAGE_OVERLAY_PERMISSION) }
        }

        // ---------- restricted settings ----------
        val rs = card("2 · Sideloaded app: allow restricted settings")
        line(rs, "Android blocks some permissions (Notification access, SMS, Call log) for apps not installed from a store. " +
            "If a toggle below says \"Restricted setting\": open App info → ⋮ (top right) → \"Allow restricted settings\", " +
            "confirm with your PIN, then come back and grant again.", muted = true, size = 13f)
        button(rs, "Open App info") { openSettings(Settings.ACTION_APPLICATION_DETAILS_SETTINGS) }

        // ---------- capabilities ----------
        val caps = card("3 · What paired devices may use")
        for (c in Capabilities.all) {
            val ok = Capabilities.permsGranted(this, c) && Capabilities.specialGranted(this, c)
            switch(caps, "${c.label}${if (ok) "" else "  (needs permission)"}", prefs.capEnabled(c.id)) { on ->
                prefs.setCap(c.id, on)
                if (c.id == "location") {
                    if (on) org.selfhosted.devcon.host.api.LocationApi.startTracking(this) else org.selfhosted.devcon.host.api.LocationApi.stopTracking(this)
                }
            }
            line(caps, c.explain, muted = true, size = 12f)
            if (!ok && c.id != "screen") button(caps, "Grant ${c.label}") { grant(c) }
        }

        // ---------- screen ----------
        val sc = card("4 · Screen (view & control)", "screen")
        line(sc, "Uses Android's Wireless debugging, only on this phone: DevCon pairs with its own adb once and never opens adb to the network.", muted = true, size = 13f)
        line(sc, "Status: " + when (AdbManager.status()) {
            "connected" -> "✓ ready"
            "disconnected" -> "paired, not connected" + (AdbManager.lastError?.let { " - $it" } ?: "")
            else -> "not set up"
        })
        line(sc, "Steps: 1) Settings → About phone → Software information → tap Build number 7× (Developer options). " +
            "2) Connect to Wi-Fi. 3) Developer options → Wireless debugging → On → \"Pair device with pairing code\". " +
            "4) Type the 6-digit code into DevCon's notification (it finds the port itself) or below.", muted = true, size = 13f)
        button(sc, "Start pairing (notification)") { AdbManager.startPairingFlow(this) }
        val port = Ui.input(this, "Pairing port (e.g. 37123) - optional", number = true)
        val code = Ui.input(this, "6-digit pairing code", number = true)
        sc.addView(port, Ui.lp(this, 6)); sc.addView(code, Ui.lp(this, 6))
        button(sc, "Pair") {
            val c = code.text.toString().trim()
            if (c.length != 6) { toast("Enter the 6-digit code"); return@button }
            toast("Pairing…")
            AdbManager.pairAsync(this, port.text.toString().toIntOrNull(), c) { _, msg -> runOnUiThread { toast(msg); render() } }
        }
        if (prefs.adbPaired) {
            button(sc, "Connect / test now") {
                Thread {
                    val msg = try { if (AdbManager.connect(this)) { ScrcpySession.prepare(this); "Screen sharing is ready" } else AdbManager.lastError ?: "Not connected" }
                        catch (e: Exception) { e.message ?: "failed" }
                    AdbManager.offWhenIdle(this, 3_000) { org.selfhosted.devcon.host.ScreenRelay.isIdle() }
                    runOnUiThread { toast(msg); render() }
                }.start()
            }
            switch(sc, "Let DevCon switch Wireless debugging on only while a screen session runs (off otherwise; needs Wi-Fi)", prefs.adbAutoWifi) { prefs.adbAutoWifi = it }
            button(sc, "Forget screen pairing", danger = true) { AdbManager.forget(this); render() }
        }

        // ---------- paired devices ----------
        val pd = card("5 · Paired devices")
        val list = DevConApp.db.pairedList()
        if (list.isEmpty()) line(pd, "None yet. Pair from another device: DevCon → Add device → this phone's Tailscale name.", muted = true)
        val active = Auth.activeSessions().map { it.fp }.toSet()
        for (d in list) {
            line(pd, "${d.name} · ${d.platform}${if (d.fp in active) " · 🔒 connected" else ""}\npaired ${DateFormat.getDateTimeInstance().format(Date(d.pairedAt))}")
            button(pd, "Unpair ${d.name}", danger = true) { Thread { Auth.unpair(d.fp); runOnUiThread { render() } }.start() }
        }
        if (active.isNotEmpty()) button(pd, "Disconnect everyone", danger = true) { Thread { Auth.endAll("disconnected by the phone owner"); runOnUiThread { render() } }.start() }

        // ---------- audit ----------
        val au = card("6 · Recent activity (kept 30 days)")
        val audit = DevConApp.db.auditList(30)
        if (audit.length() == 0) line(au, "Nothing yet.", muted = true)
        for (i in 0 until audit.length()) {
            val a = audit.getJSONObject(i)
            line(au, "${DateFormat.getTimeInstance(DateFormat.SHORT).format(Date(a.getLong("time")))} · ${a.optString("client")} · ${a.optString("action")} ${a.optString("target").take(60)} → ${a.optString("result")}", size = 12f)
        }

        button(root, "Done") { prefs.onboarded = true; finish() }
    }

    private fun grant(c: Capabilities.Cap) {
        val missing = c.permissions.filter { !granted(it) }
        if (missing.isNotEmpty()) { requestPermissions(missing.toTypedArray(), 100); return }
        when (c.special) {
            "all_files" -> openSettings(Settings.ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION)
            "notif_listener" -> try {
                startActivity(Intent(Settings.ACTION_NOTIFICATION_LISTENER_DETAIL_SETTINGS)
                    .putExtra(Settings.EXTRA_NOTIFICATION_LISTENER_COMPONENT_NAME, ComponentName(this, NotifListener::class.java).flattenToString()))
            } catch (e: Exception) { openSettings(Settings.ACTION_NOTIFICATION_LISTENER_SETTINGS, withPackage = false) }
            "bg_location" -> {
                toast("Choose \"Allow all the time\" so location history keeps working")
                requestPermissions(arrayOf(Manifest.permission.ACCESS_BACKGROUND_LOCATION), 101)
            }
        }
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, grantResults: IntArray) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
        if (grantResults.any { it != PackageManager.PERMISSION_GRANTED } && permissions.none { shouldShowRequestPermissionRationale(it) }) {
            toast("Blocked. If Android says \"Restricted setting\", use App info → ⋮ → Allow restricted settings.")
        }
        if (permissions.any { it.contains("LOCATION") }) org.selfhosted.devcon.host.api.LocationApi.startTracking(this)
        render()
    }
}
