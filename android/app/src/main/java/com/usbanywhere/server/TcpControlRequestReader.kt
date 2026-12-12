package com.usbanywhere.server

import java.io.ByteArrayOutputStream
import java.io.IOException
import java.net.Socket
import java.net.SocketTimeoutException
import java.nio.charset.StandardCharsets
import java.util.concurrent.TimeUnit

internal object TcpControlRequestReader {
    const val DEFAULT_MAX_BYTES = 8192
    const val DEFAULT_TIMEOUT_MILLIS = 2500L

    fun readLine(
        socket: Socket,
        acceptedAtNanos: Long = System.nanoTime(),
        timeoutMillis: Long = DEFAULT_TIMEOUT_MILLIS,
        maxBytes: Int = DEFAULT_MAX_BYTES,
    ): String? {
        require(timeoutMillis > 0) { "timeoutMillis must be positive" }
        require(maxBytes > 0) { "maxBytes must be positive" }

        val deadline = acceptedAtNanos + TimeUnit.MILLISECONDS.toNanos(timeoutMillis)
        val input = socket.getInputStream()
        val request = ByteArrayOutputStream()
        while (true) {
            val remainingNanos = deadline - System.nanoTime()
            if (remainingNanos <= 0) {
                throw SocketTimeoutException("TCP control request deadline exceeded")
            }
            val remainingMillis =
                ((remainingNanos + 999_999L) / 1_000_000L)
                    .coerceAtMost(Int.MAX_VALUE.toLong())
                    .toInt()
                    .coerceAtLeast(1)
            socket.soTimeout = remainingMillis

            val next = input.read()
            if (deadline - System.nanoTime() <= 0) {
                throw SocketTimeoutException("TCP control request deadline exceeded")
            }
            if (next < 0) {
                return if (request.size() == 0) null
                else request.toString(StandardCharsets.UTF_8.name())
            }
            if (next == '\n'.code) {
                return request.toString(StandardCharsets.UTF_8.name())
            }
            if (request.size() >= maxBytes) {
                throw IOException("TCP control request exceeds $maxBytes bytes")
            }
            request.write(next)
        }
    }
}
