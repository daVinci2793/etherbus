package com.etherbus.core

import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.MessageDigest
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

data class DecodedRumbleFrame(
    val slotIndex: Int,
    val largeMotor: Int,
    val smallMotor: Int,
    val sessionEpoch: Long,
    val sequenceNumber: Int,
)

/**
 * Pure JVM binary codec for authenticated 56-byte EtherBus UDP gamepad input frames and 36-byte
 * reverse rumble frames (128-bit truncated HMAC-SHA256, RFC 2104).
 */
object GamepadUdpCodec {
    const val DEFAULT_UDP_PORT = 3245
    const val INPUT_FRAME_LENGTH = 56
    const val RUMBLE_FRAME_LENGTH = 36
    const val MSG_STATE: Byte = 0x01
    const val MSG_HEARTBEAT: Byte = 0x02
    const val MSG_DISCONNECT: Byte = 0x03
    const val MSG_RUMBLE: Byte = 0x10

    fun buildXInputRumbleReport(largeMotor: Int, smallMotor: Int): ByteArray =
        byteArrayOf(
            0x00,
            0x08,
            0x00,
            (largeMotor and 0xFF).toByte(),
            (smallMotor and 0xFF).toByte(),
            0x00,
            0x00,
            0x00,
        )

    fun decodeRumbleFrame(datagram: ByteArray, sharedKey: ByteArray): DecodedRumbleFrame? {
        if (sharedKey.size != 32 || datagram.size != RUMBLE_FRAME_LENGTH) return null
        if (
            datagram[0] != 0x45.toByte() ||
                datagram[1] != 0x42.toByte() ||
                datagram[2] != 0x01.toByte() ||
                datagram[3] != MSG_RUMBLE
        )
            return null

        val mac =
            Mac.getInstance("HmacSHA256").apply {
                init(SecretKeySpec(sharedKey, "HmacSHA256"))
            }
        val expectedTag = mac.doFinal(datagram.copyOfRange(0, 20)).copyOfRange(0, 16)
        val actualTag = datagram.copyOfRange(20, 36)
        if (!MessageDigest.isEqual(expectedTag, actualTag)) return null

        val buf = ByteBuffer.wrap(datagram).order(ByteOrder.LITTLE_ENDIAN)
        val slotIndex = buf.get(4).toInt() and 0xFF
        if (slotIndex !in 1..4) return null
        return DecodedRumbleFrame(
            slotIndex = slotIndex,
            largeMotor = buf.get(5).toInt() and 0xFF,
            smallMotor = buf.get(6).toInt() and 0xFF,
            sessionEpoch = buf.getLong(8),
            sequenceNumber = buf.getInt(16),
        )
    }

    fun encodeInputFrameResult(
        msgType: Byte,
        slotIndex: Int,
        sessionEpoch: Long,
        sequenceNumber: Int,
        buttons: Int,
        leftTrigger: Int,
        rightTrigger: Int,
        lx: Short,
        ly: Short,
        rx: Short,
        ry: Short,
        sharedKey: ByteArray,
    ): CoreResult<ByteArray> {
        if (sharedKey.size != 32)
            return CoreResult.Fail("INVALID_KEY", "Shared key must be 32 bytes.")
        if (slotIndex !in 1..4) return CoreResult.Fail("INVALID_SLOT", "SlotIndex must be 1..4.")
        return CoreResult.Ok(
            encodeInputFrame(
                msgType,
                slotIndex,
                sessionEpoch,
                sequenceNumber,
                buttons,
                leftTrigger,
                rightTrigger,
                lx,
                ly,
                rx,
                ry,
                sharedKey,
            ),
        )
    }

    fun encodeInputFrame(
        msgType: Byte,
        slotIndex: Int,
        sessionEpoch: Long,
        sequenceNumber: Int,
        buttons: Int,
        leftTrigger: Int,
        rightTrigger: Int,
        lx: Short,
        ly: Short,
        rx: Short,
        ry: Short,
        sharedKey: ByteArray,
    ): ByteArray {
        require(sharedKey.size == 32) { "Shared key must be 32 bytes" }
        require(slotIndex in 1..4) { "SlotIndex must be 1..4" }

        val buf = ByteBuffer.allocate(INPUT_FRAME_LENGTH).order(ByteOrder.LITTLE_ENDIAN)
        buf.put(0x45.toByte())
        buf.put(0x42.toByte())
        buf.put(0x01.toByte())
        buf.put(msgType)
        buf.put(slotIndex.toByte())
        buf.put(0)
        buf.put(0)
        buf.put(0)
        buf.putLong(sessionEpoch)
        buf.putInt(sequenceNumber)
        buf.putInt(buttons)
        buf.put(leftTrigger.toByte())
        buf.put(rightTrigger.toByte())
        buf.putShort(lx)
        buf.putShort(ly)
        buf.putShort(rx)
        buf.putShort(ry)
        for (i in 0 until 6) buf.put(0)

        val raw = buf.array()
        val mac =
            Mac.getInstance("HmacSHA256").apply {
                init(SecretKeySpec(sharedKey, "HmacSHA256"))
            }
        val fullTag = mac.doFinal(raw.copyOfRange(0, 40))
        System.arraycopy(fullTag, 0, raw, 40, 16)
        return raw
    }
}
