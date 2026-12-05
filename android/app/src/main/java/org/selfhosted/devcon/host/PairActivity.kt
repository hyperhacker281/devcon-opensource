package org.selfhosted.devcon.host

import android.app.Activity
import android.app.KeyguardManager
import android.content.Intent
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.view.Gravity
import android.view.WindowManager
import android.widget.LinearLayout
import android.widget.ScrollView
import org.selfhosted.devcon.util.Ui

/**
 * "<client> wants to pair · code 123 456 · Accept / Decline" (§1.4). Accept only by a tap here;
 * on a locked phone the keyguard must be dismissed (PIN/biometric) before the accept counts.
 */
class PairActivity : Activity() {
    private val handler = Handler(Looper.getMainLooper())
    private var fp: String? = null

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setShowWhenLocked(true)
        setTurnScreenOn(true)
        window.addFlags(WindowManager.LayoutParams.FLAG_SECURE) // the code is not for screenshots/casting
        render(intent)
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        render(intent)
    }

    private fun render(intent: Intent) {
        fp = intent.getStringExtra(EXTRA_FP)
        val p = fp?.let { Auth.pendingFor(it) }
        val col = Ui.column(this, 24).apply { gravity = Gravity.CENTER_HORIZONTAL }
        if (p == null || p.state != "pending") {
            col.addView(Ui.text(this, "This pairing request is no longer open.", 18f, bold = true), Ui.lp(this, 48))
            col.addView(Ui.button(this, "Close") { finish() }, Ui.lp(this, 24))
            setContentView(ScrollView(this).apply { addView(col) })
            return
        }
        col.addView(Ui.text(this, "Pairing request", 14f, muted = true), Ui.lp(this, 32))
        col.addView(Ui.text(this, "${p.name} wants to pair", 24f, bold = true), Ui.lp(this, 4))
        col.addView(Ui.text(this, "${p.platform} · from ${p.remote}", 14f, muted = true), Ui.lp(this, 4))
        col.addView(Ui.text(this, "Check that the other device shows the same code:", 15f), Ui.lp(this, 28))
        col.addView(Ui.text(this, p.code, 44f, bold = true).apply { gravity = Gravity.CENTER; letterSpacing = 0.1f }, Ui.lp(this, 8))
        col.addView(Ui.text(this, "Only accept if you started this pairing yourself. A paired device still needs the connection password.", 13f, muted = true), Ui.lp(this, 16))
        val row = Ui.row(this)
        row.addView(Ui.button(this, "Decline", danger = true) { decide(false) }, Ui.lp(this, 0, 1f))
        row.addView(LinearLayout(this), LinearLayout.LayoutParams(Ui.dp(this, 12), 1))
        row.addView(Ui.button(this, "Accept") { decide(true) }, Ui.lp(this, 0, 1f))
        col.addView(row, Ui.lp(this, 32))
        setContentView(ScrollView(this).apply { addView(col) })
        handler.removeCallbacksAndMessages(null)
        val left = Auth.PAIR_TIMEOUT_MS - (System.currentTimeMillis() - p.created)
        handler.postDelayed({ render(intent) }, maxOf(1000L, left + 500))
    }

    private fun decide(accept: Boolean) {
        val f = fp ?: return finish()
        if (!accept) {
            Thread { Auth.decide(f, false) }.start()
            finish()
            return
        }
        val km = getSystemService(KeyguardManager::class.java)
        if (km.isKeyguardLocked) {
            km.requestDismissKeyguard(this, object : KeyguardManager.KeyguardDismissCallback() {
                override fun onDismissSucceeded() {
                    Thread { Auth.decide(f, true) }.start()
                    finish()
                }
            })
        } else {
            Thread { Auth.decide(f, true) }.start()
            finish()
        }
    }

    override fun onDestroy() {
        handler.removeCallbacksAndMessages(null)
        super.onDestroy()
    }

    companion object { const val EXTRA_FP = "fp" }
}
