package com.usbanywhere.server

import java.io.Closeable
import java.io.IOException

internal class CloseableResources : Closeable {
    private val resources = mutableSetOf<Closeable>()
    private var closed = false

    fun add(resource: Closeable): Boolean {
        synchronized(this) {
            if (!closed) {
                resources.add(resource)
                return true
            }
        }
        closeQuietly(resource)
        return false
    }

    @Synchronized
    fun remove(resource: Closeable) {
        resources.remove(resource)
    }

    override fun close() {
        val owned =
            synchronized(this) {
                if (closed) return
                closed = true
                resources.toList().also { resources.clear() }
            }
        owned.forEach(::closeQuietly)
    }

    private fun closeQuietly(resource: Closeable) {
        try {
            resource.close()
        } catch (_: IOException) {
            // A failed close must not prevent the other sockets from being released.
        }
    }
}
