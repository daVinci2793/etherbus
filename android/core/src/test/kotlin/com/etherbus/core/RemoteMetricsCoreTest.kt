package com.etherbus.core

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class RemoteMetricsCoreTest {
    @Test
    fun toJsonLine_emitsBoundedAndroidSnapshot_andOmitsLinuxOnlyFields() {
        val json =
            RemoteHostMetricsSnapshot(
                    uptimeSeconds = 1234L,
                    activeSessions = 1,
                    exportedDevices = 2,
                    gamepadPacketsSent = 50000L,
                    rumblePacketsHandled = 42L,
                    authRejections = 3L,
                    usbUrbErrors = null,
                )
                .toJsonLine()

        assertTrue(json.length <= 4096)
        assertTrue(json.contains("\"status\":\"OK\""))
        assertTrue(json.contains("\"platform\":\"android\""))
        assertTrue(json.contains("\"gamepadPacketsSent\":50000"))
        assertFalse(json.contains("usbUrbErrors"))
        assertFalse(json.contains("gamepadPacketsReceived"))
        assertFalse(json.contains("kernelReclaimErrors"))
        assertFalse(json.contains("\n"))
    }

    @Test
    fun toJsonLine_clampsNegativeInputsToZero() {
        val json =
            RemoteHostMetricsSnapshot(
                    uptimeSeconds = -5L,
                    activeSessions = -1,
                    exportedDevices = -2,
                    gamepadPacketsSent = -10L,
                    rumblePacketsHandled = -3L,
                    authRejections = -4L,
                    usbUrbErrors = -1L,
                )
                .toJsonLine()

        assertTrue(json.contains("\"uptimeSeconds\":0"))
        assertTrue(json.contains("\"activeSessions\":0"))
        assertTrue(json.contains("\"exportedDevices\":0"))
        assertTrue(json.contains("\"gamepadPacketsSent\":0"))
    }
}
