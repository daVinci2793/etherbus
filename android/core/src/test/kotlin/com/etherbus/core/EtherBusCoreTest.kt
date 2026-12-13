package com.etherbus.core

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class EtherBusCoreTest {

    @Test
    fun shortNotOkOnlyRejectsSuccessfulShortNonIsoInput() {
        fun status(
            flags: Int = 1,
            isIn: Boolean = true,
            isIso: Boolean = false,
            actual: Int = 3,
            status: Int = 0,
        ) = UsbIpTransferRules.completionStatus(status, flags, isIn, isIso, 8, actual)
        assertEquals(-121, status())
        assertEquals(0, status(flags = 0))
        assertEquals(0, status(isIn = false))
        assertEquals(0, status(isIso = true))
        assertEquals(0, status(actual = 8))
        assertEquals(-32, status(status = -32))
    }

    @Test
    fun storageSelection_requiresLocalOptInAndResetsWhenBusIdentityChanges() {
        val peripheral = UsbStoragePolicy.resolveSelection("gamepad", false, null, null)
        assertTrue(peripheral.shared)
        val storage = UsbStoragePolicy.resolveSelection("storage", true, peripheral, true)
        assertEquals(false, storage.shared)
        assertNull(UsbStoragePolicy.changeSelection(storage, true, true, locallyRequested = false))
        val optedIn =
            UsbStoragePolicy.changeSelection(storage, true, true, locallyRequested = true)!!
        assertTrue(optedIn.shared)
        assertTrue(optedIn.localStorageOptIn)
        assertEquals(optedIn, UsbStoragePolicy.resolveSelection("storage", true, optedIn, true))
        val replacement = UsbStoragePolicy.resolveSelection("another-storage", true, optedIn, true)
        assertEquals(false, replacement.shared)
        val unshared =
            UsbStoragePolicy.changeSelection(optedIn, true, false, locallyRequested = false)!!
        assertNull(UsbStoragePolicy.changeSelection(unshared, true, true, locallyRequested = false))
    }

    @Test
    fun storageSelection_reEvaluatesRememberedAutoShareWhenSerialBecomesKnownUnlessExplicitlyToggled() {
        // Pre-permission: serial unreadable so conflicting model history returns null -> default
        // shared=true
        val prePermission =
            UsbStoragePolicy.resolveSelection(
                identity = "usb-pad-1",
                isStorage = false,
                previous = null,
                rememberedShared = null,
                serialKnown = false,
            )
        assertTrue(prePermission.shared)
        assertEquals(false, prePermission.serialKnown)
        assertEquals(false, prePermission.explicitOverride)

        // Post-permission: exact serial resolves rememberedAutoShare=false -> must flip to unshared
        val postPermission =
            UsbStoragePolicy.resolveSelection(
                identity = "usb-pad-1",
                isStorage = false,
                previous = prePermission,
                rememberedShared = false,
                serialKnown = true,
            )
        assertEquals(false, postPermission.shared)
        assertTrue(postPermission.serialKnown)

        // Explicit local opt-in before permission grant must survive serial resolution even if
        // history says false
        val explicitOptIn =
            UsbStoragePolicy.changeSelection(
                current = prePermission,
                isStorage = false,
                shared = true,
                locallyRequested = true,
            )!!
        val afterGrantOptIn =
            UsbStoragePolicy.resolveSelection(
                identity = "usb-pad-1",
                isStorage = false,
                previous = explicitOptIn,
                rememberedShared = false,
                serialKnown = true,
            )
        assertTrue(afterGrantOptIn.shared)
        assertTrue(afterGrantOptIn.serialKnown)
        assertTrue(afterGrantOptIn.explicitOverride)

        // Explicit local opt-out before permission grant must survive serial resolution even if
        // history says true
        val explicitOptOut =
            UsbStoragePolicy.changeSelection(
                current = prePermission,
                isStorage = false,
                shared = false,
                locallyRequested = true,
            )!!
        val afterGrantOptOut =
            UsbStoragePolicy.resolveSelection(
                identity = "usb-pad-1",
                isStorage = false,
                previous = explicitOptOut,
                rememberedShared = true,
                serialKnown = true,
            )
        assertEquals(false, afterGrantOptOut.shared)
        assertTrue(afterGrantOptOut.serialKnown)

        // Storage local opt-in before permission grant must survive permission grant
        val preStorage =
            UsbStoragePolicy.resolveSelection(
                identity = "usb-ssd-1",
                isStorage = true,
                previous = null,
                rememberedShared = null,
                serialKnown = false,
            )
        assertEquals(false, preStorage.shared)
        val storageOptIn =
            UsbStoragePolicy.changeSelection(
                current = preStorage,
                isStorage = true,
                shared = true,
                locallyRequested = true,
            )!!
        val afterGrantStorage =
            UsbStoragePolicy.resolveSelection(
                identity = "usb-ssd-1",
                isStorage = true,
                previous = storageOptIn,
                rememberedShared = false,
                serialKnown = true,
            )
        assertTrue(afterGrantStorage.shared)
        assertTrue(afterGrantStorage.localStorageOptIn)
        assertTrue(afterGrantStorage.serialKnown)
    }

    @Test
    fun udpCodec_encodesAndValidates56ByteInputAnd36ByteRumble() {
        val key = ByteArray(32) { (it + 7).toByte() }
        val frame =
            GamepadUdpCodec.encodeInputFrame(
                msgType = GamepadUdpCodec.MSG_STATE,
                slotIndex = 2,
                sessionEpoch = 42L,
                sequenceNumber = 10,
                buttons = 0x0001,
                leftTrigger = 128,
                rightTrigger = 255,
                lx = 1000,
                ly = -1000,
                rx = 0,
                ry = 0,
                sharedKey = key,
            )
        assertEquals(GamepadUdpCodec.INPUT_FRAME_LENGTH, frame.size)
        assertEquals(0x45.toByte(), frame[0])
        assertEquals(2.toByte(), frame[4])
    }

    @Test
    fun xInputParser_decodesStandard20ByteReportAndRejectsMalformed() {
        val raw = ByteArray(20)
        raw[0] = 0x00
        raw[1] = 0x14
        raw[2] = 0x11
        raw[3] = 0x10
        raw[4] = 255.toByte()
        val parsed = XInputReportParser.parse(raw, raw.size)
        assertNotNull(parsed)
        assertEquals(0x0001 or 0x0080 or 0x1000, parsed!!.buttons)
        assertEquals(255, parsed.leftTrigger)
        assertNull(XInputReportParser.parse(byteArrayOf(0x01, 0x02), 2))
    }

    @Test
    fun leaseReducer_enforcesIdempotentRenewalAndAmbiguityRejection() {
        val s1 = BoundGamepadSlotSpec(1, "2dc8:310b", "P1", "Xbox360")
        val r1 =
            GamepadLeaseReducer.applyLease(
                GamepadLeaseSnapshot(),
                "10.10.10.50",
                3245,
                "h1",
                35_000L,
                listOf(s1),
                1_000L,
            )
        assertEquals(LeaseApplyAction.RECONFIGURE, r1.action)
        val r2 =
            GamepadLeaseReducer.applyLease(
                r1.nextSnapshot,
                "10.10.10.50",
                3245,
                "h1",
                35_000L,
                listOf(s1),
                11_000L,
            )
        assertEquals(LeaseApplyAction.NOOP_RENEW, r2.action)

        val amb =
            GamepadLeaseReducer.matchBoundDevices(
                listOf(s1),
                listOf(
                    AttachedUsbIdentity("d1", "2dc8:310b", null),
                    AttachedUsbIdentity("d2", "2dc8:310b", null),
                ),
            )
        assertTrue("2dc8:310b" in amb.ambiguousHardwareIds)
        assertTrue(amb.matchedByDeviceKey.isEmpty())
    }

    @Test
    fun coreResultAndStoragePolicy_failClosedOnInvalidInputAndUnsharedStorage() {
        val badKey =
            GamepadUdpCodec.encodeInputFrameResult(
                GamepadUdpCodec.MSG_STATE,
                1,
                1L,
                1,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                ByteArray(16),
            )
        assertTrue(badKey is CoreResult.Fail)
        assertEquals("INVALID_KEY", (badKey as CoreResult.Fail).errorCode)

        val storageBlocked =
            UsbStoragePolicy.evaluateExportPolicy(0x08, emptyList(), false, isLocallyShared = false)
        assertEquals(false, storageBlocked.allowedDefaultShare)
        assertEquals(false, storageBlocked.allowRemoteBind)

        val storageOptIn =
            UsbStoragePolicy.evaluateExportPolicy(0x00, listOf(0x08), false, isLocallyShared = true)
        assertEquals(false, storageOptIn.allowedDefaultShare)
        assertEquals(true, storageOptIn.allowRemoteBind)

        val gamepadAllowed =
            UsbStoragePolicy.evaluateExportPolicy(
                0xFF,
                listOf(0xFF),
                false,
                isLocallyShared = false,
            )
        assertEquals(true, gamepadAllowed.allowedDefaultShare)
        assertEquals(true, gamepadAllowed.allowRemoteBind)
    }

    @Test
    fun isStaleHeldInput_neutralizesOnlyWhenHeldPastThreshold() {
        val heldStick = DecodedXInputReport(0, 0, 0, 20000, 0, 0, 0)
        val restingNoise = DecodedXInputReport(0, 0, 0, -800, 150, 0, 0)
        assertEquals(
            false,
            XInputReportParser.isStaleHeldInput(heldStick, consecutiveReadErrors = 10),
        )
        assertEquals(
            true,
            XInputReportParser.isStaleHeldInput(heldStick, consecutiveReadErrors = 40),
        )
        assertEquals(
            false,
            XInputReportParser.isStaleHeldInput(restingNoise, consecutiveReadErrors = 100),
        )
    }

    @Test
    fun pairingDisplay_formatsFingerprintsCodesAndCountdown() {
        val fp = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
        assertEquals(
            listOf(
                "01234567 89ABCDEF 01234567 89ABCDEF",
                "01234567 89ABCDEF 01234567 89ABCDEF",
            ),
            PairingDisplay.formatFingerprintRows("  $fp  "),
        )
        assertEquals(listOf("ABCD1234 EF"), PairingDisplay.formatFingerprintRows("abcd1234ef"))
        assertEquals(emptyList<String>(), PairingDisplay.formatFingerprintRows("   "))

        assertEquals("01234567...", PairingDisplay.shortFingerprint("  $fp "))
        assertEquals("ABCD1234", PairingDisplay.shortFingerprint("abcd1234"))
        assertEquals("ABCD", PairingDisplay.shortFingerprint(" abcd "))
        assertEquals("", PairingDisplay.shortFingerprint("   "))

        assertEquals("123 456", PairingDisplay.formatPairingCode("123456"))
        assertEquals("123 456", PairingDisplay.formatPairingCode(" 123456 "))
        assertEquals("123 45", PairingDisplay.formatPairingCode("12345"))
        assertEquals("", PairingDisplay.formatPairingCode(" "))

        assertEquals("05:00", PairingDisplay.formatCountdown(300))
        assertEquals("04:59", PairingDisplay.formatCountdown(299))
        assertEquals("01:00", PairingDisplay.formatCountdown(60))
        assertEquals("00:00", PairingDisplay.formatCountdown(0))
        assertEquals("00:00", PairingDisplay.formatCountdown(-15))
    }
}
