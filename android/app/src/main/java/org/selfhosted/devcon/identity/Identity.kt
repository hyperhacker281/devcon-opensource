package org.selfhosted.devcon.identity

import android.content.Context
import android.content.pm.PackageManager
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.security.keystore.StrongBoxUnavailableException
import android.util.Log
import org.selfhosted.devcon.util.Crypto
import org.selfhosted.devcon.util.Der
import java.io.File
import java.net.Socket
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.Principal
import java.security.PrivateKey
import java.security.cert.CertificateException
import java.security.cert.CertificateFactory
import java.security.cert.X509Certificate
import java.security.spec.ECGenParameterSpec
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLEngine
import javax.net.ssl.X509ExtendedKeyManager
import javax.net.ssl.X509ExtendedTrustManager

/**
 * The device's long-lived identity (PROTOCOL §1.2): EC P-256 key in AndroidKeyStore (StrongBox when
 * available) and a self-signed certificate whose CN is the device id.
 */
object Identity {
    private const val TAG = "DevCon/Identity"
    private const val ALIAS = "devcon_identity"

    @Volatile private var loaded: Triple<PrivateKey, X509Certificate, Boolean>? = null

    lateinit var certificate: X509Certificate private set
    lateinit var fingerprint: String private set
    lateinit var deviceId: String private set
    var strongBox: Boolean = false
        private set

    @Synchronized
    fun init(context: Context) {
        if (loaded != null) return
        val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        val certFile = File(context.filesDir, "identity_cert.der")
        var key = ks.getKey(ALIAS, null) as? PrivateKey
        var sb = context.getSharedPreferences("devcon", Context.MODE_PRIVATE).getBoolean("id_strongbox", false)
        if (key == null) {
            certFile.delete()
            sb = generate(context)
            context.getSharedPreferences("devcon", Context.MODE_PRIVATE).edit().putBoolean("id_strongbox", sb).apply()
            key = ks.getKey(ALIAS, null) as PrivateKey
        }
        var cert: X509Certificate? = null
        if (certFile.exists()) {
            cert = try {
                CertificateFactory.getInstance("X.509").generateCertificate(certFile.inputStream()) as X509Certificate
            } catch (e: Exception) { null }
            val ksPub = ks.getCertificate(ALIAS)?.publicKey
            if (cert != null && ksPub != null && !cert.publicKey.encoded.contentEquals(ksPub.encoded)) cert = null
        }
        if (cert == null) {
            val pub = ks.getCertificate(ALIAS).publicKey
            val id = Crypto.hex(Crypto.sha256(pub.encoded)).substring(0, 16)
            cert = Der.selfSignedCert(id, pub, key)
            certFile.writeBytes(cert.encoded)
            try {
                // Keep the keystore's chain in sync (optional; the file is the source of truth).
                ks.setKeyEntry(ALIAS, key, null, arrayOf(cert))
            } catch (e: Exception) {
                Log.w(TAG, "could not update keystore chain: $e")
            }
        }
        certificate = cert
        fingerprint = Crypto.fingerprint(cert)
        deviceId = Crypto.deviceId(cert)
        strongBox = sb
        loaded = Triple(key, cert, sb)
    }

    private fun generate(context: Context): Boolean {
        val hasStrongBox = context.packageManager.hasSystemFeature(PackageManager.FEATURE_STRONGBOX_KEYSTORE)
        if (hasStrongBox) {
            try {
                gen(true)
                return true
            } catch (e: StrongBoxUnavailableException) {
                Log.w(TAG, "StrongBox unavailable, using TEE")
            } catch (e: Exception) {
                Log.w(TAG, "StrongBox key generation failed, using TEE: $e")
            }
        }
        gen(false)
        return false
    }

    private fun gen(strongBox: Boolean) {
        val spec = KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_SIGN or KeyProperties.PURPOSE_VERIFY)
            .setAlgorithmParameterSpec(ECGenParameterSpec("secp256r1"))
            // NONE is needed because TLS stacks hash first and ask the key for a raw signature.
            .setDigests(KeyProperties.DIGEST_NONE, KeyProperties.DIGEST_SHA256)
            .setIsStrongBoxBacked(strongBox)
            .build()
        KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC, "AndroidKeyStore").apply {
            initialize(spec)
            generateKeyPair()
        }
    }

    private fun privateKey(): PrivateKey = loaded!!.first

    fun keyManager(): X509ExtendedKeyManager = IdentityKeyManager(privateKey(), arrayOf(certificate))

    /** TLS 1.3 server context: presents our cert, requests any client cert (authorised later by fingerprint). */
    fun serverContext(): SSLContext = SSLContext.getInstance("TLSv1.3").apply {
        init(arrayOf(keyManager()), arrayOf(AcceptAnyClientTrustManager), Crypto.random)
    }

    /** TLS 1.3 client context pinned to [expectedFp] (null = first contact, record only). */
    fun clientContext(pin: PinningTrustManager): SSLContext = SSLContext.getInstance("TLSv1.3").apply {
        init(arrayOf(keyManager()), arrayOf(pin), Crypto.random)
    }

    fun reset(context: Context) {
        val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        ks.deleteEntry(ALIAS)
        File(context.filesDir, "identity_cert.der").delete()
        loaded = null
    }
}

private class IdentityKeyManager(
    private val key: PrivateKey,
    private val chain: Array<X509Certificate>,
) : X509ExtendedKeyManager() {
    private val alias = "devcon"
    override fun getClientAliases(keyType: String?, issuers: Array<out Principal>?) = arrayOf(alias)
    override fun chooseClientAlias(keyType: Array<out String>?, issuers: Array<out Principal>?, socket: Socket?) = alias
    override fun getServerAliases(keyType: String?, issuers: Array<out Principal>?) = arrayOf(alias)
    override fun chooseServerAlias(keyType: String?, issuers: Array<out Principal>?, socket: Socket?) = alias
    override fun chooseEngineClientAlias(keyType: Array<out String>?, issuers: Array<out Principal>?, engine: SSLEngine?) = alias
    override fun chooseEngineServerAlias(keyType: String?, issuers: Array<out Principal>?, engine: SSLEngine?) = alias
    override fun getCertificateChain(alias: String?): Array<X509Certificate> = chain
    override fun getPrivateKey(alias: String?): PrivateKey = key
}

/** Host side: any client certificate passes TLS; authorisation is by fingerprint in app code (§1.3). */
object AcceptAnyClientTrustManager : X509ExtendedTrustManager() {
    override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {
        if (chain.isNullOrEmpty()) throw CertificateException("client certificate required")
    }
    override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?, socket: Socket?) = checkClientTrusted(chain, authType)
    override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?, engine: SSLEngine?) = checkClientTrusted(chain, authType)
    override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) = throw CertificateException("not a client")
    override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?, socket: Socket?) = throw CertificateException("not a client")
    override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?, engine: SSLEngine?) = throw CertificateException("not a client")
    override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
}

/**
 * Client side: pins the host certificate fingerprint (§1.3). With [expectedFp] == null (first contact,
 * before pairing) the certificate is accepted and recorded in [seen]; the pairing code then confirms it.
 */
class PinningTrustManager(private val expectedFp: String?) : X509ExtendedTrustManager() {
    @Volatile var seen: X509Certificate? = null
        private set

    override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
        if (chain.isNullOrEmpty()) throw CertificateException("no server certificate")
        val fp = Crypto.fingerprint(chain[0])
        if (expectedFp != null && !fp.equals(expectedFp, ignoreCase = true)) {
            throw CertificateException("DevCon: host certificate does not match the paired fingerprint")
        }
        seen = chain[0]
    }
    override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?, socket: Socket?) = checkServerTrusted(chain, authType)
    override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?, engine: SSLEngine?) = checkServerTrusted(chain, authType)
    override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) = throw CertificateException("not a server")
    override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?, socket: Socket?) = throw CertificateException("not a server")
    override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?, engine: SSLEngine?) = throw CertificateException("not a server")
    override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
}
