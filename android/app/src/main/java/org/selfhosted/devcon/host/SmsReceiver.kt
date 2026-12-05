package org.selfhosted.devcon.host

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.provider.Telephony
import org.selfhosted.devcon.DevConApp
import org.json.JSONObject

/** Live WS topic `sms` (§4): {event:"received", message}. */
class SmsReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action != Telephony.Sms.Intents.SMS_RECEIVED_ACTION) return
        if (!DevConApp.prefs.capEnabled("sms")) return
        val parts = Telephony.Sms.Intents.getMessagesFromIntent(intent) ?: return
        if (parts.isEmpty()) return
        val body = parts.joinToString("") { it.messageBody ?: "" }
        val first = parts[0]
        val msg = JSONObject()
            .put("address", first.originatingAddress ?: "")
            .put("body", body)
            .put("date", first.timestampMillis)
            .put("type", "in")
        LiveHub.publish("sms", JSONObject().put("event", "received").put("message", msg))
    }
}
