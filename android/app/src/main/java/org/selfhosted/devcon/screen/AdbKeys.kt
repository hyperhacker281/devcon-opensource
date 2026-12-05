package org.selfhosted.devcon.screen

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import org.selfhosted.devcon.util.Der
import java.io.File
import java.security.KeyFactory
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.PrivateKey
import java.security.cert.CertificateFactory
import java.security.cert.X509Certificate
import java.security.spec.PKCS8EncodedKeySpec
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/**
 * The adb client key (RSA 2048, as adbd requires). adb signs its auth token with a raw RSA private-key
 * operation that AndroidKeyStore does not allow, so the key is a software key stored encrypted
 * (AES-256-GCM) under a non-exportable AndroidKeyStore wrapping key, in app-private storage.
 */
object AdbKeys {
    private const val WRAP_ALIAS = "devcon_adb_wrap"

    @Volatile private var cached: Pair<PrivateKey, X509Certificate>? = null

    @Synchronized
    fun get(ctx: Context): Pair<PrivateKey, X509Certificate> {
        cached?.let { return it }
        val keyFile = File(ctx.filesDir, "adb_key.enc")
        val certFile = File(ctx.filesDir, "adb_cert.der")
        if (keyFile.exists() && certFile.exists()) {
            try {
                val pk = KeyFactory.getInstance("RSA").generatePrivate(PKCS8EncodedKeySpec(decrypt(keyFile.readBytes())))
                val cert = CertificateFactory.getInstance("X.509").generateCertificate(certFile.inputStream()) as X509Certificate
                return (pk to cert).also { cached = it }
            } catch (_: Exception) { /* regenerate */ }
        }
        val kp = KeyPairGenerator.getInstance("RSA").apply { initialize(2048) }.generateKeyPair()
        val cert = Der.selfSignedCert("DevCon", kp.public, kp.private)
        keyFile.writeBytes(encrypt(kp.private.encoded))
        certFile.writeBytes(cert.encoded)
        return (kp.private to cert).also { cached = it }
    }

    @Synchronized
    fun reset(ctx: Context) {
        File(ctx.filesDir, "adb_key.enc").delete()
        File(ctx.filesDir, "adb_cert.der").delete()
        cached = null
    }

    private fun wrapKey(): SecretKey {
        val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (ks.getKey(WRAP_ALIAS, null) as? SecretKey)?.let { return it }
        val kg = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore")
        kg.init(KeyGenParameterSpec.Builder(WRAP_ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
            .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
            .setKeySize(256)
            .build())
        return kg.generateKey()
    }

    private fun encrypt(data: ByteArray): ByteArray {
        val c = Cipher.getInstance("AES/GCM/NoPadding")
        c.init(Cipher.ENCRYPT_MODE, wrapKey())
        val iv = c.iv
        return byteArrayOf(iv.size.toByte()) + iv + c.doFinal(data)
    }

    private fun decrypt(blob: ByteArray): ByteArray {
        val ivLen = blob[0].toInt()
        val iv = blob.copyOfRange(1, 1 + ivLen)
        val c = Cipher.getInstance("AES/GCM/NoPadding")
        c.init(Cipher.DECRYPT_MODE, wrapKey(), GCMParameterSpec(128, iv))
        return c.doFinal(blob, 1 + ivLen, blob.size - 1 - ivLen)
    }
}
