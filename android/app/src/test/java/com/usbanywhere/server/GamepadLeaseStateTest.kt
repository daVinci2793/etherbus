package com.usbanywhere.server

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class GamepadLeaseStateTest {

    private val slot1 = BoundGamepadSlotSpec(1, "2dc8:310b", "Purple Ultimate 2", "Xbox360")
    private val slot2 = BoundGamepadSlotSpec(2, "2dc8:3106", "White Ultimate", "Xbox360")

    @Test
    fun applyLease_identicalHash_returnsNoopRenewWithoutTearingDownTelemetry() {
        val initial =
            GamepadLeaseReducer.applyLease(
                current = GamepadLeaseSnapshot(),
                targetIp = "10.10.10.50",
                udpPort = 3245,
                configHash = "abc123",
                leaseTtlMs = 35_000L,
                bindings = listOf(slot2, slot1),
                nowMs = 1_000L,
            )
        assertEquals(LeaseApplyAction.RECONFIGURE, initial.action)
        assertEquals(GamepadLeaseStatus.SYNCED, initial.nextSnapshot.status)
        assertEquals(listOf(1, 2), initial.nextSnapshot.slots.map { it.spec.slotIndex })
        assertEquals(36_000L, initial.nextSnapshot.leaseExpiresAtMs)

        // Simulate live streaming telemetry on slot 1
        val streamingSnapshot =
            initial.nextSnapshot.copy(
                slots =
                    initial.nextSnapshot.slots.map {
                        if (it.spec.slotIndex == 1)
                            it.copy(status = SlotStreamStatus.STREAMING, packetsPerSecond = 250)
                        else it
                    },
            )

        // Periodic 10s renewal with identical hash MUST be NOOP_RENEW and preserve live telemetry
        val renewed =
            GamepadLeaseReducer.applyLease(
                current = streamingSnapshot,
                targetIp = "10.10.10.50",
                udpPort = 3245,
                configHash = "abc123",
                leaseTtlMs = 35_000L,
                bindings = listOf(slot1, slot2),
                nowMs = 11_000L,
            )
        assertEquals(LeaseApplyAction.NOOP_RENEW, renewed.action)
        assertEquals(46_000L, renewed.nextSnapshot.leaseExpiresAtMs)
        assertEquals(SlotStreamStatus.STREAMING, renewed.nextSnapshot.slots.first().status)
        assertEquals(250, renewed.nextSnapshot.slots.first().packetsPerSecond)
    }

    @Test
    fun applyLease_changedHashOrEmptyBindings_reconfiguresOrClears() {
        val synced =
            GamepadLeaseReducer.applyLease(
                    current = GamepadLeaseSnapshot(),
                    targetIp = "10.10.10.50",
                    udpPort = 3245,
                    configHash = "hash-v1",
                    leaseTtlMs = 35_000L,
                    bindings = listOf(slot1, slot2),
                    nowMs = 1_000L,
                )
                .nextSnapshot

        val shrunk =
            GamepadLeaseReducer.applyLease(
                current = synced,
                targetIp = "10.10.10.50",
                udpPort = 3245,
                configHash = "hash-v2",
                leaseTtlMs = 35_000L,
                bindings = listOf(slot1),
                nowMs = 5_000L,
            )
        assertEquals(LeaseApplyAction.RECONFIGURE, shrunk.action)
        assertEquals(1, shrunk.nextSnapshot.slots.size)

        val cleared =
            GamepadLeaseReducer.applyLease(
                current = shrunk.nextSnapshot,
                targetIp = "10.10.10.50",
                udpPort = 3245,
                configHash = "hash-v3",
                leaseTtlMs = 35_000L,
                bindings = emptyList(),
                nowMs = 8_000L,
            )
        assertEquals(LeaseApplyAction.CLEAR, cleared.action)
        assertEquals(GamepadLeaseStatus.IDLE, cleared.nextSnapshot.status)
        assertTrue(cleared.nextSnapshot.slots.isEmpty())
    }

    @Test
    fun tickExpiry_expiresLeaseAtTtlAndPreservesLastHostIpForUi() {
        val synced =
            GamepadLeaseReducer.applyLease(
                    current = GamepadLeaseSnapshot(),
                    targetIp = "10.10.10.50",
                    udpPort = 3245,
                    configHash = "hash-v1",
                    leaseTtlMs = 35_000L,
                    bindings = listOf(slot1),
                    nowMs = 10_000L,
                )
                .nextSnapshot

        val before = GamepadLeaseReducer.tickExpiry(synced, nowMs = 44_999L)
        assertFalse(before.expired)
        assertEquals(GamepadLeaseStatus.SYNCED, before.nextSnapshot.status)

        val after = GamepadLeaseReducer.tickExpiry(synced, nowMs = 45_000L)
        assertTrue(after.expired)
        assertEquals(GamepadLeaseStatus.EXPIRED, after.nextSnapshot.status)
        assertEquals("10.10.10.50", after.nextSnapshot.hostIp)
        assertTrue(after.nextSnapshot.slots.isEmpty())
    }

    @Test
    fun matchBoundDevices_disambiguatesBySerialAndRejectsAmbiguousIdenticalControllers() {
        val devA = AttachedUsbIdentity("/dev/bus/usb/001/010", "2dc8:310b", "SER-AAA")
        val devB = AttachedUsbIdentity("/dev/bus/usb/001/011", "2dc8:310b", "SER-BBB")

        // Without serials, two identical VID:PID controllers MUST be flagged ambiguous (FR-010)
        val amb =
            GamepadLeaseReducer.matchBoundDevices(
                bindings =
                    listOf(BoundGamepadSlotSpec(1, "2dc8:310b", "P1", "Xbox360", serial = null)),
                attached = listOf(devA, devB),
            )
        assertTrue(amb.matchedByDeviceKey.isEmpty())
        assertTrue("2dc8:310b" in amb.ambiguousHardwareIds)

        // With explicit serials, both identical controllers map deterministically to their exact
        // slots
        val exact =
            GamepadLeaseReducer.matchBoundDevices(
                bindings =
                    listOf(
                        BoundGamepadSlotSpec(1, "2dc8:310b", "P1", "Xbox360", serial = "SER-BBB"),
                        BoundGamepadSlotSpec(2, "2dc8:310b", "P2", "Xbox360", serial = "SER-AAA"),
                    ),
                attached = listOf(devA, devB),
            )
        assertTrue(exact.ambiguousHardwareIds.isEmpty())
        assertEquals(1, exact.matchedByDeviceKey[devB.deviceKey]?.slotIndex)
        assertEquals(2, exact.matchedByDeviceKey[devA.deviceKey]?.slotIndex)
    }
}
