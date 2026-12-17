package com.usbanywhere.protocol

import java.io.DataInputStream
import java.io.DataOutputStream

data class UsbIpCmdSubmit(
    val command: Int,
    val seqNum: Int,
    val devId: Int,
    val direction: Int, // 0 = OUT, 1 = IN
    val endpoint: Int,
    val transferFlags: Int,
    val transferBufferLength: Int,
    val startFrame: Int,
    val numberOfPackets: Int,
    val interval: Int,
    val setup: ByteArray, // 8 bytes setup packet for control transfers
) {
    override fun equals(other: Any?): Boolean {
        if (this === other) return true
        if (javaClass != other?.javaClass) return false
        other as UsbIpCmdSubmit
        return seqNum == other.seqNum && devId == other.devId && command == other.command
    }

    override fun hashCode(): Int {
        var result = command
        result = 31 * result + seqNum
        result = 31 * result + devId
        return result
    }
}

object UsbIpUrb {
    private val headerBuffer = ThreadLocal.withInitial { ByteArray(48) }

    private fun putBe32(buf: ByteArray, offset: Int, value: Int) {
        buf[offset] = (value ushr 24).toByte()
        buf[offset + 1] = (value ushr 16).toByte()
        buf[offset + 2] = (value ushr 8).toByte()
        buf[offset + 3] = value.toByte()
    }

    /** Reads a 48-byte USBIP_CMD_SUBMIT header. */
    fun readCmdSubmit(input: DataInputStream): UsbIpCmdSubmit {
        val command = input.readInt()
        val seqNum = input.readInt()
        val devId = input.readInt()
        val direction = input.readInt()
        val endpoint = input.readInt()
        val transferFlags = input.readInt()
        val transferBufferLength = input.readInt()
        val startFrame = input.readInt()
        val numberOfPackets = input.readInt()
        val interval = input.readInt()
        val setup = ByteArray(8)
        input.readFully(setup)

        return UsbIpCmdSubmit(
            command = command,
            seqNum = seqNum,
            devId = devId,
            direction = direction,
            endpoint = endpoint,
            transferFlags = transferFlags,
            transferBufferLength = transferBufferLength,
            startFrame = startFrame,
            numberOfPackets = numberOfPackets,
            interval = interval,
            setup = setup,
        )
    }

    /** Writes a 48-byte USBIP_RET_SUBMIT header followed by payload (if direction == IN). */
    fun writeRetSubmit(
        output: DataOutputStream,
        seqNum: Int,
        direction: Int,
        status: Int,
        actualLength: Int,
        startFrame: Int,
        numberOfPackets: Int,
        errorCount: Int,
        data: ByteArray?,
        isoDescriptors: ByteArray? = null,
    ) {
        if (direction == UsbIpConstants.USBIP_DIR_IN && actualLength > 0) {
            if (data == null || data.size < actualLength) {
                throw java.io.IOException(
                    "Refusing to write truncated USBIP_RET_SUBMIT IN frame: actualLength=$actualLength, dataSize=${data?.size ?: 0}",
                )
            }
        }

        val header = headerBuffer.get()!!
        header.fill(0)
        putBe32(header, 0, UsbIpConstants.USBIP_RET_SUBMIT)
        putBe32(header, 4, seqNum)
        putBe32(header, 20, status)
        putBe32(header, 24, actualLength)
        putBe32(header, 28, startFrame)
        putBe32(header, 32, numberOfPackets)
        putBe32(header, 36, errorCount)
        output.write(header, 0, 48)

        // If Device -> Host transfer (IN) and length > 0, write received payload
        if (direction == UsbIpConstants.USBIP_DIR_IN && actualLength > 0 && data != null) {
            output.write(data, 0, actualLength)
        }
        // ISO transfers: iso_packet_descriptor array (16 bytes each) follows the payload
        if (isoDescriptors != null && isoDescriptors.isNotEmpty()) {
            output.write(isoDescriptors)
        }
        output.flush()
    }

    /** Writes a 48-byte USBIP_RET_UNLINK header. */
    fun writeRetUnlink(
        output: DataOutputStream,
        seqNum: Int,
        status: Int,
    ) {
        val header = headerBuffer.get()!!
        header.fill(0)
        putBe32(header, 0, UsbIpConstants.USBIP_RET_UNLINK)
        putBe32(header, 4, seqNum)
        putBe32(header, 20, status)
        output.write(header, 0, 48)
        output.flush()
    }
}
