package org.selfhosted.devcon.util

import android.util.Base64
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.cert.X509Certificate
import javax.crypto.SecretKeyFactory
import javax.crypto.spec.PBEKeySpec

object Crypto {
    val random = SecureRandom()

    fun sha256(data: ByteArray): ByteArray = MessageDigest.getInstance("SHA-256").digest(data)

    fun hex(data: ByteArray): String {
        val sb = StringBuilder(data.size * 2)
        for (b in data) {
            val v = b.toInt() and 0xff
            sb.append("0123456789abcdef"[v ushr 4]).append("0123456789abcdef"[v and 15])
        }
        return sb.toString()
    }

    fun randomBytes(n: Int): ByteArray = ByteArray(n).also { random.nextBytes(it) }

    fun b64url(data: ByteArray): String =
        Base64.encodeToString(data, Base64.URL_SAFE or Base64.NO_PADDING or Base64.NO_WRAP)

    fun b64(data: ByteArray): String = Base64.encodeToString(data, Base64.NO_WRAP)
    fun unb64(s: String): ByteArray = Base64.decode(s, Base64.NO_WRAP)

    /** PROTOCOL §1.2: fingerprint = full SHA-256 of the certificate DER, lowercase hex. */
    fun fingerprint(cert: X509Certificate): String = hex(sha256(cert.encoded))

    /** PROTOCOL §1.2: device id = first 16 hex chars of SHA-256(SubjectPublicKeyInfo DER). */
    fun deviceId(cert: X509Certificate): String = hex(sha256(cert.publicKey.encoded)).substring(0, 16)

    /** PROTOCOL §1.4: 6-digit pairing code from both fingerprints, shown as "123 456". */
    fun pairingCode(fpA: String, fpB: String): String {
        val joined = listOf(fpA.lowercase(), fpB.lowercase()).sorted().joinToString(":")
        val h = sha256(joined.toByteArray(Charsets.UTF_8))
        val v = ((h[0].toLong() and 0xff) shl 24) or ((h[1].toLong() and 0xff) shl 16) or
            ((h[2].toLong() and 0xff) shl 8) or (h[3].toLong() and 0xff)
        val n = (v % 1_000_000L).toString().padStart(6, '0')
        return n.substring(0, 3) + " " + n.substring(3)
    }

    const val PBKDF2_ITERATIONS = 310_000

    fun pbkdf2(password: String, salt: ByteArray, iterations: Int = PBKDF2_ITERATIONS): ByteArray {
        val spec = PBEKeySpec(password.toCharArray(), salt, iterations, 256)
        try {
            return SecretKeyFactory.getInstance("PBKDF2WithHmacSHA256").generateSecret(spec).encoded
        } finally {
            spec.clearPassword()
        }
    }

    fun constantTimeEquals(a: ByteArray, b: ByteArray): Boolean = MessageDigest.isEqual(a, b)
}
