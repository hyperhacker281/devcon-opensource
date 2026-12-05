package org.selfhosted.devcon.host

import org.selfhosted.devcon.DevConApp
import org.selfhosted.devcon.host.api.InfoApi
import org.selfhosted.devcon.net.Response
import org.selfhosted.devcon.net.WsConn
import org.json.JSONObject
import java.util.Collections
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

/** Live channel /v1/ws (§4): text frames {topic, data}; client sends {"sub":[...]}. */
object LiveHub {
    private class Sub(val ws: WsConn, val token: String, val topics: MutableSet<String>)

    private val subs = CopyOnWriteArrayList<Sub>()
    private val sender = Executors.newSingleThreadExecutor { r -> Thread(r, "devcon-live").apply { isDaemon = true } }
    private val ticker = Executors.newSingleThreadScheduledExecutor { r -> Thread(r, "devcon-tick").apply { isDaemon = true } }

    init {
        ticker.scheduleWithFixedDelay({
            try {
                // an open live channel counts as activity (like Windows): it keeps its session from idling out
                for (s in subs) if (!s.ws.closed) Auth.touch(s.token)
                Auth.activeSessions() // enforces idle/absolute expiry, closing sockets of dead sessions
                if (subs.any { "info" in it.topics } && Capabilities.usable(DevConApp.instance, "info")) {
                    publish("info", InfoApi.info(DevConApp.instance))
                }
            } catch (_: Exception) {}
        }, 30, 30, TimeUnit.SECONDS)
    }

    fun open(call: Call): Response = WsConn.upgrade(call.req) { ws ->
        val sub = Sub(ws, call.session.token, Collections.synchronizedSet(HashSet()))
        subs.add(sub)
        try {
            while (!ws.closed) {
                val msg = ws.read() ?: break
                if (!Auth.isAlive(sub.token)) break
                Auth.touch(sub.token)
                if (!msg.text) continue
                val o = try { JSONObject(msg.string()) } catch (e: Exception) { continue }
                o.optJSONArray("sub")?.let { arr ->
                    sub.topics.clear()
                    for (i in 0 until arr.length()) sub.topics.add(arr.optString(i))
                    if ("info" in sub.topics && Capabilities.usable(DevConApp.instance, "info")) {
                        send(sub, "info", InfoApi.info(DevConApp.instance))
                    }
                }
            }
        } finally {
            subs.remove(sub)
        }
    }

    private fun capFor(topic: String): String? = when (topic) {
        "notifications" -> "notifications"; "sms" -> "sms"; "info" -> "info"; else -> null
    }

    private fun send(sub: Sub, topic: String, data: Any) {
        val text = JSONObject().put("topic", topic).put("data", data).toString()
        sender.execute {
            try { sub.ws.sendText(text) } catch (_: Exception) { subs.remove(sub); sub.ws.close() }
        }
    }

    fun publish(topic: String, data: Any) {
        val cap = capFor(topic)
        if (cap != null && !Capabilities.usable(DevConApp.instance, cap)) return
        for (s in subs) if (topic in s.topics) send(s, topic, data)
    }

    /** §4 topic `session`: {event:"ending", reason}, then the socket closes. */
    fun sessionEnding(token: String, reason: String) {
        for (s in subs) if (s.token == token) {
            val text = JSONObject().put("topic", "session").put("data", JSONObject().put("event", "ending").put("reason", reason)).toString()
            sender.execute {
                try { s.ws.sendText(text) } catch (_: Exception) {}
                s.ws.close(1000)
                subs.remove(s)
            }
        }
    }
}
