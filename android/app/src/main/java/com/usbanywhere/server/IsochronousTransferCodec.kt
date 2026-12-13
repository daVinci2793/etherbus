package com.usbanywhere.server

import com.usbanywhere.protocol.UsbIpConstants
import java.nio.ByteBuffer
import java.nio.ByteOrder

/**
 * Pure USB/IP isochronous descriptor validation, compaction, and error-descriptor framing helpers.
 */
internal object IsochronousTransferCodec {

    fun validateIsoDescriptors(
        cmdDescriptors: ByteArray?,
        numPackets: Int,
        bufferLength: Int,
    ): Boolean {
        if (numPackets !in 1..1024 || bufferLength < 0 || bufferLength > 1024 * 1024) return false
        if (cmdDescriptors == null || cmdDescriptors.size < numPackets * 16) return false
        val bb = ByteBuffer.wrap(cmdDescriptors).order(ByteOrder.BIG_ENDIAN)
        var totalLen = 0L
        for (i in 0 until numPackets) {
            val offset = bb.int
            val length = bb.int
            bb.int // actual_length (unused in CMD_SUBMIT)
            bb.int // status (unused in CMD_SUBMIT)
            if (offset < 0 || length < 0) return false
            if (offset.toLong() + length.toLong() > bufferLength.toLong()) return false
            totalLen += length.toLong()
            if (totalLen > 1024L * 1024L) return false
        }
        return true
    }

    fun packIsoInCompact(
        rawBuffer: ByteArray,
        packetLengths: IntArray,
        packetActualLengths: IntArray,
    ): ByteArray {
        val n = minOf(packetLengths.size, packetActualLengths.size)
        var totalActual = 0
        for (i in 0 until n) {
            val len = packetLengths[i].coerceAtLeast(0)
            val act = packetActualLengths[i].coerceIn(0, len)
            totalActual += act
        }
        if (totalActual == 0) return ByteArray(0)
        val out = ByteArray(totalActual)
        var srcCursor = 0
        var dstCursor = 0
        for (i in 0 until n) {
            val len = packetLengths[i].coerceAtLeast(0)
            val act = packetActualLengths[i].coerceIn(0, len)
            if (act > 0 && srcCursor + act <= rawBuffer.size && dstCursor + act <= out.size) {
                System.arraycopy(rawBuffer, srcCursor, out, dstCursor, act)
                dstCursor += act
            }
            srcCursor += len
        }
        return if (dstCursor == out.size) out else out.copyOf(dstCursor)
    }

    /** Builds the RET_SUBMIT iso descriptors for an ISO URB that cannot be executed. */
    fun failedIsoDescriptors(cmdDescriptors: ByteArray, count: Int): ByteArray {
        val src = ByteBuffer.wrap(cmdDescriptors).order(ByteOrder.BIG_ENDIAN)
        val dst = ByteBuffer.allocate(count * 16).order(ByteOrder.BIG_ENDIAN)
        for (i in 0 until count) {
            var offset = 0
            var length = 0
            if (src.remaining() >= 16) {
                offset = src.int
                length = src.int
                src.int
                src.int
            }
            dst.putInt(offset).putInt(length).putInt(0).putInt(UsbIpConstants.EXDEV)
        }
        return dst.array()
    }
}
