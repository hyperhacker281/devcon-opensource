package org.selfhosted.devcon.util

import java.io.ByteArrayOutputStream
import java.math.BigInteger
import java.security.PrivateKey
import java.security.PublicKey
import java.security.Signature
import java.security.cert.CertificateFactory
import java.security.cert.X509Certificate
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import java.util.TimeZone

/** Minimal DER encoder, just enough to build a self-signed X.509 v3 certificate. */
object Der {
    private fun len(n: Int): ByteArray = when {
        n < 0x80 -> byteArrayOf(n.toByte())
        n < 0x100 -> byteArrayOf(0x81.toByte(), n.toByte())
        n < 0x10000 -> byteArrayOf(0x82.toByte(), (n shr 8).toByte(), n.toByte())
        else -> byteArrayOf(0x83.toByte(), (n shr 16).toByte(), (n shr 8).toByte(), n.toByte())
    }

    fun tlv(tag: Int, content: ByteArray): ByteArray {
        val out = ByteArrayOutputStream()
        out.write(tag)
        out.write(len(content.size))
        out.write(content)
        return out.toByteArray()
    }

    fun seq(vararg items: ByteArray): ByteArray = tlv(0x30, concat(*items))
    fun set(vararg items: ByteArray): ByteArray = tlv(0x31, concat(*items))
    fun int(v: BigInteger): ByteArray = tlv(0x02, v.toByteArray())
    fun int(v: Long): ByteArray = int(BigInteger.valueOf(v))
    fun nul(): ByteArray = byteArrayOf(0x05, 0x00)
    fun utf8(s: String): ByteArray = tlv(0x0c, s.toByteArray(Charsets.UTF_8))
    fun bitString(data: ByteArray): ByteArray = tlv(0x03, byteArrayOf(0) + data)
    fun explicit(tagNo: Int, content: ByteArray): ByteArray = tlv(0xa0 or tagNo, content)

    fun oid(dotted: String): ByteArray {
        val parts = dotted.split('.').map { it.toLong() }
        val out = ByteArrayOutputStream()
        out.write((parts[0] * 40 + parts[1]).toInt())
        for (i in 2 until parts.size) {
            var v = parts[i]
            val stack = ArrayList<Int>()
            stack.add((v and 0x7f).toInt())
            v = v shr 7
            while (v > 0) {
                stack.add(((v and 0x7f) or 0x80).toInt())
                v = v shr 7
            }
            for (j in stack.indices.reversed()) out.write(stack[j])
        }
        return tlv(0x06, out.toByteArray())
    }

    fun utcTime(d: Date): ByteArray {
        val f = SimpleDateFormat("yyMMddHHmmss'Z'", Locale.US)
        f.timeZone = TimeZone.getTimeZone("UTC")
        return tlv(0x17, f.format(d).toByteArray(Charsets.US_ASCII))
    }

    fun concat(vararg items: ByteArray): ByteArray {
        val out = ByteArrayOutputStream()
        for (i in items) out.write(i)
        return out.toByteArray()
    }

    private fun name(cn: String): ByteArray = seq(set(seq(oid("2.5.4.3"), utf8(cn))))

    /**
     * Builds a self-signed X.509 v3 certificate (no extensions) for [publicKey], signed by [privateKey].
     * [privateKey] may be an AndroidKeyStore key (signing happens inside the keystore).
     */
    fun selfSignedCert(cn: String, publicKey: PublicKey, privateKey: PrivateKey): X509Certificate {
        val isEc = publicKey.algorithm.equals("EC", true)
        val sigAlgName = if (isEc) "SHA256withECDSA" else "SHA256withRSA"
        val sigAlgId = if (isEc) seq(oid("1.2.840.10045.4.3.2")) else seq(oid("1.2.840.113549.1.1.11"), nul())
        val serial = BigInteger(1, Crypto.randomBytes(16)).setBit(126).clearBit(127)
        val notBefore = Date(System.currentTimeMillis() - 24L * 3600 * 1000)
        val notAfter = Date(2524607999000L) // 2049-12-31T23:59:59Z, still UTCTime
        val tbs = seq(
            explicit(0, int(2)),
            int(serial),
            sigAlgId,
            name(cn),
            seq(utcTime(notBefore), utcTime(notAfter)),
            name(cn),
            publicKey.encoded, // SubjectPublicKeyInfo DER
        )
        val sig = Signature.getInstance(sigAlgName).run {
            initSign(privateKey)
            update(tbs)
            sign()
        }
        val der = seq(tbs, sigAlgId, bitString(sig))
        return CertificateFactory.getInstance("X.509").generateCertificate(der.inputStream()) as X509Certificate
    }
}
