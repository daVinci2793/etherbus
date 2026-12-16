package com.etherbus.core

/**
 * Pure, sanitized counter snapshot returned over authenticated TLS 3246 `AUTH <token> METRICS` on
 * Android TV hosts. Only Android-observable directional counters are emitted (Linux-only fields
 * such as gamepadPacketsReceived and kernelReclaimErrors are omitted cleanly).
 */
data class RemoteHostMetricsSnapshot(
    val uptimeSeconds: Long,
    val activeSessions: Int,
    val exportedDevices: Int,
    val gamepadPacketsSent: Long,
    val rumblePacketsHandled: Long,
    val authRejections: Long,
    val usbUrbErrors: Long? = null,
) {
    fun toJsonLine(): String {
        val safeUptime = uptimeSeconds.coerceAtLeast(0L)
        val safeSessions = activeSessions.coerceAtLeast(0)
        val safeExported = exportedDevices.coerceAtLeast(0)
        val safeSent = gamepadPacketsSent.coerceAtLeast(0L)
        val safeRumble = rumblePacketsHandled.coerceAtLeast(0L)
        val safeRejects = authRejections.coerceAtLeast(0L)
        val urbPart = usbUrbErrors?.let { ",\"usbUrbErrors\":${it.coerceAtLeast(0L)}" }.orEmpty()
        return "{\"status\":\"OK\",\"platform\":\"android\",\"uptimeSeconds\":$safeUptime," +
            "\"activeSessions\":$safeSessions,\"exportedDevices\":$safeExported," +
            "\"gamepadPacketsSent\":$safeSent,\"rumblePacketsHandled\":$safeRumble," +
            "\"authRejections\":$safeRejects$urbPart}"
    }
}
