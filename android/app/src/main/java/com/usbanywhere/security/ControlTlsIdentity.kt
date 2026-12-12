package com.usbanywhere.security

import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import java.math.BigInteger
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.MessageDigest
import java.security.spec.ECGenParameterSpec
import java.util.Date
import javax.net.ssl.KeyManagerFactory
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLServerSocket
import javax.security.auth.x500.X500Principal

object ControlTlsIdentity {
    const val PORT = 3246
    private const val ALIAS = "etherbus-control-tls-v1"

    private val keyStore: KeyStore by lazy {
        KeyStore.getInstance("AndroidKeyStore").apply {
            load(null)
            if (!containsAlias(ALIAS)) {
                val generator =
                    KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC, "AndroidKeyStore")
                generator.initialize(
                    KeyGenParameterSpec.Builder(
                            ALIAS,
                            KeyProperties.PURPOSE_SIGN or KeyProperties.PURPOSE_VERIFY,
                        )
                        .setAlgorithmParameterSpec(ECGenParameterSpec("secp256r1"))
                        .setDigests(KeyProperties.DIGEST_NONE, KeyProperties.DIGEST_SHA256)
                        .setCertificateSubject(X500Principal("CN=EtherBus control"))
                        .setCertificateSerialNumber(BigInteger.ONE)
                        .setCertificateNotBefore(Date(0))
                        .setCertificateNotAfter(Date(4102444800000L))
                        .build(),
                )
                generator.generateKeyPair()
            }
        }
    }

    val fingerprint: String
        get() =
            MessageDigest.getInstance("SHA-256")
                .digest(checkNotNull(keyStore.getCertificate(ALIAS)).encoded)
                .joinToString("") { "%02x".format(it.toInt() and 0xff) }

    fun createServerSocket(): SSLServerSocket {
        val managers = KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm())
        managers.init(keyStore, null)
        val context = SSLContext.getInstance("TLS")
        context.init(managers.keyManagers, null, null)
        return (context.serverSocketFactory.createServerSocket() as SSLServerSocket).apply {
            enabledProtocols =
                supportedProtocols.filter { it == "TLSv1.3" || it == "TLSv1.2" }.toTypedArray()
            needClientAuth = false
        }
    }
}
