package com.usbanywhere.server

import java.io.DataOutputStream
import java.util.concurrent.ConcurrentHashMap

/** Keeps pending-URB transitions ordered with response frames written to the same stream. */
internal class PendingResponses<T>(private val output: DataOutputStream) {
    private val entries = ConcurrentHashMap<Int, T>()

    operator fun get(seqNum: Int): T? = entries[seqNum]

    fun putIfAbsent(seqNum: Int, pending: T): T? = entries.putIfAbsent(seqNum, pending)

    fun values(): Collection<T> = entries.values

    fun clear() = entries.clear()

    fun complete(seqNum: Int, expected: T, respond: () -> Unit): Boolean =
        synchronized(output) {
            if (!entries.remove(seqNum, expected)) {
                false
            } else {
                respond()
                true
            }
        }

    fun unlink(seqNum: Int, respond: (T?) -> Unit) {
        synchronized(output) {
            respond(entries.remove(seqNum))
        }
    }
}
