package org.selfhosted.devcon.screen

import android.app.RemoteInput
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent

/** Inline-reply target of the screen-setup notification: "123456" or "37123 123456" (port + code). */
class AdbPairReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        val text = RemoteInput.getResultsFromIntent(intent)?.getCharSequence(KEY_CODE)?.toString()?.trim() ?: return
        val nums = Regex("\\d+").findAll(text).map { it.value }.toList()
        val code = nums.lastOrNull { it.length == 6 } ?: run {
            AdbManager.showPairNotification(context, "That doesn't look like a 6-digit code. Try again.")
            return
        }
        val port = nums.firstOrNull { it != code && it.length in 4..5 }?.toIntOrNull()
        AdbManager.showPairNotification(context, "Pairing…")
        val pending = goAsync()
        AdbManager.pairAsync(context, port, code) { _, _ -> pending.finish() }
    }

    companion object { const val KEY_CODE = "code" }
}
