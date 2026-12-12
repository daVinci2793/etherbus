package com.usbanywhere.server

import java.io.InputStream
import java.net.Socket
import java.net.SocketTimeoutException
import java.util.concurrent.TimeUnit

internal class DeadlineSocketInputStream(
    private val socket: Socket,
    private val timeoutMillis: Long = 5000,
) : InputStream() {
    private val input = socket.getInputStream()
    private var deadline: Long? = null

    fun beginFrame() {
        deadline = System.nanoTime() + TimeUnit.MILLISECONDS.toNanos(timeoutMillis)
    }

    fun endFrame() {
        deadline = null
        socket.soTimeout = 0
    }

    private fun remainingMillis(): Int {
        val expires = deadline ?: return 0
        val remaining = expires - System.nanoTime()
        if (remaining <= 0) throw SocketTimeoutException("USB/IP frame deadline exceeded")
        return TimeUnit.NANOSECONDS.toMillis(remaining)
            .coerceAtLeast(1)
            .coerceAtMost(Int.MAX_VALUE.toLong())
            .toInt()
    }

    override fun read(): Int {
        socket.soTimeout = remainingMillis()
        val result = input.read()
        remainingMillis()
        return result
    }

    override fun read(buffer: ByteArray, offset: Int, length: Int): Int {
        socket.soTimeout = remainingMillis()
        val result = input.read(buffer, offset, length)
        remainingMillis()
        return result
    }
}
