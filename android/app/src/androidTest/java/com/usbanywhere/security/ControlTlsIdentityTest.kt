package com.usbanywhere.security

import androidx.test.ext.junit.runners.AndroidJUnit4
import java.net.InetAddress
import java.net.InetSocketAddress
import java.security.MessageDigest
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket
import javax.net.ssl.TrustManager
import javax.net.ssl.X509TrustManager
import org.junit.Assert.assertEquals
import org.junit.Assume.assumeTrue
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class ControlTlsIdentityTest {
    @Test fun keystoreIdentitySupportsTls12() = exchange("TLSv1.2")

    @Test fun keystoreIdentitySupportsTls13WhenAvailable() = exchange("TLSv1.3")

    private fun exchange(protocol: String) {
        ControlTlsIdentity.createServerSocket().use { server ->
            assumeTrue(protocol in server.supportedProtocols)
            val fingerprint = ControlTlsIdentity.fingerprint
            server.enabledProtocols = arrayOf(protocol)
            server.soTimeout = 5000
            server.bind(InetSocketAddress(InetAddress.getLoopbackAddress(), 0))
            val executor = Executors.newSingleThreadExecutor()
            try {
                val responder = executor.submit {
                    (server.accept() as SSLSocket).use { socket ->
                        socket.soTimeout = 5000
                        socket.startHandshake()
                        check(socket.getInputStream().read() == 41)
                        socket.getOutputStream().write(42)
                        socket.getOutputStream().flush()
                    }
                }
                val context = SSLContext.getInstance("TLS")
                context.init(
                    null,
                    arrayOf<TrustManager>(
                        object : X509TrustManager {
                            override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()

                            override fun checkClientTrusted(
                                chain: Array<out X509Certificate>?,
                                authType: String?,
                            ) {
                                throw CertificateException("Client certificates are not accepted")
                            }

                            override fun checkServerTrusted(
                                chain: Array<out X509Certificate>?,
                                authType: String?,
                            ) {
                                val actual =
                                    MessageDigest.getInstance("SHA-256")
                                        .digest(checkNotNull(chain?.firstOrNull()).encoded)
                                        .joinToString("") { "%02x".format(it.toInt() and 0xff) }
                                if (actual != fingerprint)
                                    throw CertificateException("Unexpected server identity")
                            }
                        },
                    ),
                    null,
                )
                (context.socketFactory.createSocket(
                        InetAddress.getLoopbackAddress(),
                        server.localPort,
                    ) as SSLSocket)
                    .use { client ->
                        client.soTimeout = 5000
                        client.enabledProtocols = arrayOf(protocol)
                        client.startHandshake()
                        client.getOutputStream().write(41)
                        client.getOutputStream().flush()
                        assertEquals(42, client.getInputStream().read())
                        assertEquals(protocol, client.session.protocol)
                    }
                responder.get(6, TimeUnit.SECONDS)
            } finally {
                server.close()
                executor.shutdownNow()
                check(executor.awaitTermination(6, TimeUnit.SECONDS))
            }
        }
    }
}
