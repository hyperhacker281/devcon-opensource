package org.selfhosted.devcon.client

import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyPermanentlyInvalidatedException
import android.security.keystore.KeyProperties
import androidx.biometric.BiometricManager
import androidx.biometric.BiometricPrompt
import androidx.core.content.ContextCompat
import androidx.fragment.app.FragmentActivity
import org.selfhosted.devcon.util.Crypto
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/**
 * Optional: a peer's connection password stored encrypted with a Keystore AES key that needs a strong
 * biometric (fingerprint) for every use. Re-enrolling fingerprints invalidates the key.
 */
object BioVault {
    private const val ALIAS = "devcon_bio"

    fun available(activity: FragmentActivity): Boolean =
        BiometricManager.from(activity).canAuthenticate(BiometricManager.Authenticators.BIOMETRIC_STRONG) == BiometricManager.BIOMETRIC_SUCCESS

    private fun key(create: Boolean): SecretKey? {
        val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (ks.getKey(ALIAS, null) as? SecretKey)?.let { return it }
        if (!create) return null
        val kg = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore")
        kg.init(KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
            .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
            .setKeySize(256)
            .setUserAuthenticationRequired(true)
            .setUserAuthenticationParameters(0, KeyProperties.AUTH_BIOMETRIC_STRONG)
            .setInvalidatedByBiometricEnrollment(true)
            .build())
        return kg.generateKey()
    }

    private fun deleteKey() {
        try { KeyStore.getInstance("AndroidKeyStore").apply { load(null) }.deleteEntry(ALIAS) } catch (_: Exception) {}
    }

    private fun prompt(activity: FragmentActivity, title: String, cipher: Cipher, done: (Cipher?, String?) -> Unit) {
        val info = BiometricPrompt.PromptInfo.Builder()
            .setTitle(title)
            .setSubtitle("DevCon")
            .setNegativeButtonText("Cancel")
            .setAllowedAuthenticators(BiometricManager.Authenticators.BIOMETRIC_STRONG)
            .build()
        val bp = BiometricPrompt(activity, ContextCompat.getMainExecutor(activity), object : BiometricPrompt.AuthenticationCallback() {
            override fun onAuthenticationSucceeded(result: BiometricPrompt.AuthenticationResult) {
                done(result.cryptoObject?.cipher, null)
            }
            override fun onAuthenticationError(errorCode: Int, errString: CharSequence) {
                done(null, errString.toString())
            }
        })
        bp.authenticate(info, BiometricPrompt.CryptoObject(cipher))
    }

    /** Encrypts [password]; callback gets the stored blob (base64) or an error. Must run on the UI thread. */
    fun encrypt(activity: FragmentActivity, password: String, done: (String?, String?) -> Unit) {
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        try {
            cipher.init(Cipher.ENCRYPT_MODE, key(true))
        } catch (e: KeyPermanentlyInvalidatedException) {
            deleteKey(); cipher.init(Cipher.ENCRYPT_MODE, key(true))
        }
        prompt(activity, "Save password with fingerprint", cipher) { c, err ->
            if (c == null) { done(null, err ?: "Cancelled"); return@prompt }
            try {
                val ct = c.doFinal(password.toByteArray(Charsets.UTF_8))
                done(Crypto.b64(byteArrayOf(c.iv.size.toByte()) + c.iv + ct), null)
            } catch (e: Exception) { done(null, e.message) }
        }
    }

    /** Decrypts a blob from [encrypt]; callback gets the password or an error. Must run on the UI thread. */
    fun decrypt(activity: FragmentActivity, blob: String, done: (String?, String?) -> Unit) {
        val raw = Crypto.unb64(blob)
        val ivLen = raw[0].toInt()
        val iv = raw.copyOfRange(1, 1 + ivLen)
        val k = key(false) ?: return done(null, "Fingerprint key missing - enter the password again")
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        try {
            cipher.init(Cipher.DECRYPT_MODE, k, GCMParameterSpec(128, iv))
        } catch (e: KeyPermanentlyInvalidatedException) {
            deleteKey(); return done(null, "Fingerprints changed - enter the password again")
        }
        prompt(activity, "Unlock connection password", cipher) { c, err ->
            if (c == null) { done(null, err ?: "Cancelled"); return@prompt }
            try {
                done(String(c.doFinal(raw, 1 + ivLen, raw.size - 1 - ivLen), Charsets.UTF_8), null)
            } catch (e: Exception) { done(null, e.message) }
        }
    }
}
