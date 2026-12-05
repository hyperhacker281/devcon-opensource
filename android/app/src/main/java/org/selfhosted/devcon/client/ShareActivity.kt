package org.selfhosted.devcon.client

import android.content.Intent
import android.net.Uri
import android.os.Bundle
import android.widget.CheckBox
import android.widget.TextView
import androidx.appcompat.app.AlertDialog
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.IntentCompat
import org.selfhosted.devcon.DevConApp
import org.selfhosted.devcon.util.Ui
import java.io.File

/** Share → DevCon → <device>: uploads the shared items into that device's chosen folder. */
class ShareActivity : AppCompatActivity() {
    private val uris = ArrayList<Uri>()
    private lateinit var status: TextView

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        status = Ui.text(this, "DevCon", 16f)
        setContentView(Ui.column(this, 24).apply { addView(status) })
        collect(intent)
        if (uris.isEmpty()) { done("Nothing to send"); return }
        val peers = DevConApp.db.peers()
        if (peers.isEmpty()) { done("No paired devices yet. Open DevCon and pair a device first."); return }
        AlertDialog.Builder(this)
            .setTitle("Send ${uris.size} item${if (uris.size == 1) "" else "s"} to")
            .setItems(peers.map { "${it.name} (${it.platform})" }.toTypedArray()) { _, i -> chooseFolder(peers[i].id) }
            .setOnCancelListener { finish() }
            .show()
    }

    private fun collect(intent: Intent) {
        when (intent.action) {
            Intent.ACTION_SEND -> {
                val u = IntentCompat.getParcelableExtra(intent, Intent.EXTRA_STREAM, Uri::class.java)
                if (u != null) uris.add(u) else intent.getStringExtra(Intent.EXTRA_TEXT)?.let { text ->
                    val f = File(cacheDir, "shared-text-${System.currentTimeMillis()}.txt")
                    f.writeText(text)
                    uris.add(Uri.fromFile(f))
                }
            }
            Intent.ACTION_SEND_MULTIPLE -> {
                IntentCompat.getParcelableArrayListExtra(intent, Intent.EXTRA_STREAM, Uri::class.java)?.let { uris.addAll(it) }
            }
        }
    }

    private fun chooseFolder(id: String) {
        val p = DevConApp.db.peer(id) ?: return done("Unknown device")
        val col = Ui.column(this, 20)
        val folder = Ui.input(this, "Folder on ${p.name}").apply { setText(p.uploadPath ?: Peers.defaultUploadPath(p.platform) ?: "") }
        val remember = CheckBox(this).apply { text = "Use this folder next time"; isChecked = true }
        col.addView(folder); col.addView(remember)
        AlertDialog.Builder(this)
            .setTitle("Save to")
            .setView(col)
            .setPositiveButton("Send") { _, _ ->
                val path = folder.text.toString().trim()
                if (path.isEmpty()) return@setPositiveButton done("No folder given")
                if (remember.isChecked) Thread { Peers.setUploadPath(id, path) }.start()
                ensureSession(id) { send(id, path) }
            }
            .setNegativeButton("Cancel") { _, _ -> finish() }
            .setOnCancelListener { finish() }
            .show()
    }

    private fun ensureSession(id: String, then: () -> Unit) {
        if (Peers.session(id) != null) return then()
        val p = DevConApp.db.peer(id) ?: return done("Unknown device")
        val blob = p.bioPw
        if (blob != null && BioVault.available(this)) {
            BioVault.decrypt(this, blob) { pw, err ->
                if (pw != null) openSession(id, pw, then) else askPassword(id, then, err)
            }
        } else askPassword(id, then, null)
    }

    private fun askPassword(id: String, then: () -> Unit, note: String?) {
        val input = Ui.input(this, "Connection password", password = true)
        val col = Ui.column(this, 20).apply {
            if (note != null) addView(Ui.text(this@ShareActivity, note, 13f, muted = true))
            addView(input)
        }
        AlertDialog.Builder(this)
            .setTitle("Log in to ${DevConApp.db.peer(id)?.name ?: "device"}")
            .setView(col)
            .setPositiveButton("Log in") { _, _ -> openSession(id, input.text.toString(), then) }
            .setNegativeButton("Cancel") { _, _ -> finish() }
            .setOnCancelListener { finish() }
            .show()
    }

    private fun openSession(id: String, password: String, then: () -> Unit) {
        status.text = "Logging in…"
        Thread {
            try {
                Peers.sessionOpen(id, password)
                runOnUiThread { then() }
            } catch (e: Exception) {
                runOnUiThread { askPassword(id, then, e.message ?: "Login failed") }
            }
        }.start()
    }

    private fun send(id: String, folder: String) {
        status.text = "Sending ${uris.size} item(s)… progress is in the notification."
        Thread {
            var okCount = 0
            var lastError: String? = null
            for (u in uris) {
                try { Transfers.upload(this, id, folder, u); okCount++ } catch (e: Exception) { lastError = e.message }
            }
            runOnUiThread {
                done(if (lastError == null) "Sent $okCount item(s) to $folder" else "Sent $okCount of ${uris.size}. Last error: $lastError")
            }
        }.start()
    }

    private fun done(msg: String) {
        status.text = msg
        status.postDelayed({ finish() }, 1800)
    }
}
