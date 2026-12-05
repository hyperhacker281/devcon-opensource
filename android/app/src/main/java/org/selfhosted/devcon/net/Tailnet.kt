package org.selfhosted.devcon.net

import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import org.selfhosted.devcon.DevConApp
import java.net.Inet4Address
import java.net.Inet6Address
import java.net.InetAddress

/**
 * Finds this device's Tailscale addresses (PROTOCOL §1.1): 100.64.0.0/10 and fd7a:115c:a1e0::/48.
 * Mobile carriers use 100.64.0.0/10 for CGNAT too, so an address only counts when it sits on a VPN network
 * (NetworkCapabilities.TRANSPORT_VPN) whose interface is a tun device - never on the cellular/Wi-Fi interface.
 */
object Tailnet {
    /** This phone's private IPv4 LAN addresses as "a.b.c.d/prefix" (Wi-Fi/Ethernet, not the VPN). */
    fun lanV4(ctx: android.content.Context): List<String> {
        val out = ArrayList<String>()
        try {
            val cm = ctx.getSystemService(android.net.ConnectivityManager::class.java)
            for (n in cm.allNetworks) {
                val caps = cm.getNetworkCapabilities(n) ?: continue
                if (caps.hasTransport(android.net.NetworkCapabilities.TRANSPORT_VPN)) continue
                if (!caps.hasTransport(android.net.NetworkCapabilities.TRANSPORT_WIFI) && !caps.hasTransport(android.net.NetworkCapabilities.TRANSPORT_ETHERNET)) continue
                for (la in cm.getLinkProperties(n)?.linkAddresses ?: emptyList()) {
                    val a = la.address as? java.net.Inet4Address ?: continue
                    if (a.isSiteLocalAddress) out.add("${a.hostAddress}/${la.prefixLength}")
                }
            }
        } catch (_: Exception) {}
        return out
    }

    /** Tailnet addresses that connected to this host recently (for "Add device" suggestions). */
    val seen: MutableSet<String> = java.util.concurrent.ConcurrentHashMap.newKeySet()
    fun noteSeen(a: java.net.InetAddress?) { if (a != null && isTailnet(a) && seen.size < 64) seen.add(show(a)) }

    /** True if [a] is in the tailnet ranges (100.64.0.0/10 or fd7a:115c:a1e0::/48). Says nothing about the interface. */
    fun isTailnet(a: InetAddress): Boolean {
        val b = a.address
        return when (a) {
            is Inet4Address -> (b[0].toInt() and 0xff) == 100 && (b[1].toInt() and 0xc0) == 64
            is Inet6Address -> b.size == 16 && (b[0].toInt() and 0xff) == 0xfd && (b[1].toInt() and 0xff) == 0x7a &&
                (b[2].toInt() and 0xff) == 0x11 && (b[3].toInt() and 0xff) == 0x5c &&
                (b[4].toInt() and 0xff) == 0xa1 && (b[5].toInt() and 0xff) == 0xe0
            else -> false
        }
    }

    /** Tailnet-range addresses of VPN networks on a tun interface (Tailscale's tun0). IPv4 first. */
    fun addresses(): List<InetAddress> {
        val out = ArrayList<InetAddress>()
        try {
            val cm = DevConApp.instance.getSystemService(ConnectivityManager::class.java) ?: return out
            @Suppress("DEPRECATION")
            val networks = cm.allNetworks
            for (n in networks) {
                val caps = cm.getNetworkCapabilities(n) ?: continue
                if (!caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN)) continue
                val lp = cm.getLinkProperties(n) ?: continue
                val ifName = lp.interfaceName ?: continue
                if (!ifName.startsWith("tun")) continue
                for (la in lp.linkAddresses) {
                    val a = la.address
                    if (isTailnet(a) && out.none { show(it) == show(a) }) out.add(a)
                }
            }
        } catch (_: Exception) {}
        return out.sortedBy { if (it is Inet4Address) 0 else 1 }
    }

    /** True if [a] is one of this device's tailnet addresses on the VPN interface (see [addresses]). */
    fun isOwnVpnAddress(a: InetAddress?): Boolean {
        if (a == null || !isTailnet(a)) return false
        val s = show(a)
        return addresses().any { show(it) == s }
    }

    fun ipv4(): InetAddress? = addresses().firstOrNull { it is Inet4Address }

    /** Display form, IPv6 without scope id. */
    fun show(a: InetAddress): String = (a.hostAddress ?: "").substringBefore('%')
}
