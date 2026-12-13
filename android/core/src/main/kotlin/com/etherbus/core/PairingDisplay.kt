package com.etherbus.core

import java.util.Locale

/** Pure formatting helpers for 10-foot TV pairing displays and status labels. */
object PairingDisplay {

    fun formatFingerprintRows(fingerprint: String): List<String> {
        val normalized = fingerprint.trim().uppercase(Locale.ROOT)
        if (normalized.isEmpty()) return emptyList()
        return normalized.chunked(8).chunked(4).map { it.joinToString(" ") }
    }

    fun shortFingerprint(fingerprint: String): String {
        val normalized = fingerprint.trim().uppercase(Locale.ROOT)
        return if (normalized.length <= 8) normalized else "${normalized.take(8)}..."
    }

    fun formatPairingCode(code: String): String {
        val trimmed = code.trim()
        if (trimmed.isEmpty()) return ""
        return trimmed.chunked(3).joinToString(" ")
    }

    fun formatCountdown(remainingSeconds: Int): String {
        val clamped = remainingSeconds.coerceAtLeast(0)
        val minutes = clamped / 60
        val seconds = clamped % 60
        return String.format(Locale.US, "%02d:%02d", minutes, seconds)
    }
}
