package com.usbanywhere.server

import java.nio.ByteBuffer
import java.nio.ByteOrder
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Test

class GamepadUdpBridgeTest {

    private fun testKey(): ByteArray = ByteArray(32) { (it + 1).toByte() }

    @Test
    fun encodeInputFrame_producesValid56ByteAuthenticatedDatagram() {
        val key = testKey()
        val frame =
            GamepadUdpBridge.encodeInputFrame(
                msgType = GamepadUdpBridge.MSG_STATE,
                slotIndex = 1,
                sessionEpoch = 777L,
                sequenceNumber = 1,
                buttons = 0x1001,
                leftTrigger = 200,
                rightTrigger = 255,
                lx = -12000,
                ly = 32000,
                rx = 4000,
                ry = -500,
                sharedKey = key,
            )

        assertEquals(GamepadUdpBridge.INPUT_FRAME_LENGTH, frame.size)
        assertEquals(0x45.toByte(), frame[0])
        assertEquals(0x42.toByte(), frame[1])
        assertEquals(0x01.toByte(), frame[2])
        assertEquals(GamepadUdpBridge.MSG_STATE, frame[3])
        assertEquals(1.toByte(), frame[4])

        // Recompute HMAC-SHA256 tag independently to verify wire compatibility with EtherBus.Core
        val mac =
            Mac.getInstance("HmacSHA256").apply {
                init(SecretKeySpec(key, "HmacSHA256"))
            }
        val expectedTag = mac.doFinal(frame.copyOfRange(0, 40)).copyOfRange(0, 16)
        assertArrayEquals(expectedTag, frame.copyOfRange(40, 56))
    }

    @Test
    fun decodeRumbleFrame_verifiesHmacAndRejectsTampering() {
        val key = testKey()
        val buf =
            ByteBuffer.allocate(GamepadUdpBridge.RUMBLE_FRAME_LENGTH).order(ByteOrder.LITTLE_ENDIAN)
        buf.put(0x45.toByte())
        buf.put(0x42.toByte())
        buf.put(0x01.toByte())
        buf.put(GamepadUdpBridge.MSG_RUMBLE)
        buf.put(2.toByte())
        buf.put(180.toByte())
        buf.put(90.toByte())
        buf.put(0)
        buf.putLong(42L)
        buf.putInt(9)
        val raw = buf.array()
        val mac = Mac.getInstance("HmacSHA256").apply { init(SecretKeySpec(key, "HmacSHA256")) }
        System.arraycopy(mac.doFinal(raw.copyOfRange(0, 20)), 0, raw, 20, 16)

        val decoded = GamepadUdpBridge.decodeRumbleFrame(raw, key)
        assertNotNull(decoded)
        assertEquals(2, decoded!!.slotIndex)
        assertEquals(180, decoded.largeMotor)
        assertEquals(90, decoded.smallMotor)
        assertEquals(42L, decoded.sessionEpoch)
        assertEquals(9, decoded.sequenceNumber)

        // Flip 1 bit -> must reject
        raw[5] = (raw[5].toInt() xor 1).toByte()
        assertNull(GamepadUdpBridge.decodeRumbleFrame(raw, key))
    }

    @Test
    fun buildXInputRumbleReport_matchesStandard8ByteFormat() {
        val report = GamepadUdpBridge.buildXInputRumbleReport(255, 128)
        assertEquals(8, report.size)
        assertEquals(0x00.toByte(), report[0])
        assertEquals(0x08.toByte(), report[1])
        assertEquals(0xFF.toByte(), report[3])
        assertEquals(0x80.toByte(), report[4])
    }

    @Test
    fun parseXInputReport_decodesButtonsDpadTriggersAndSticks() {
        val report = ByteArray(20)
        report[0] = 0x00
        report[1] = 0x14
        report[2] = (0x10 or 0x01).toByte() // Start + D-Pad Up
        report[3] = 0x10.toByte() // A button
        report[4] = 200.toByte() // LT
        report[5] = 128.toByte() // RT
        report[6] = 0x39.toByte() // LX lo
        report[7] = 0x30.toByte() // LX hi -> 12345
        report[8] = 0xC7.toByte() // LY lo
        report[9] = 0xCF.toByte() // LY hi -> -12345

        val parsed = UsbGamepadStreamManager.parseXInputReport(report, report.size)
        assertNotNull(parsed)
        assertEquals(0x0001 or 0x0080 or 0x1000, parsed!!.buttons)
        assertEquals(200, parsed.leftTrigger)
        assertEquals(128, parsed.rightTrigger)
        assertEquals(12345.toShort(), parsed.leftStickX)
        assertEquals((-12345).toShort(), parsed.leftStickY)

        assertNull(UsbGamepadStreamManager.parseXInputReport(byteArrayOf(0x01, 0x02), 2))
    }
}
