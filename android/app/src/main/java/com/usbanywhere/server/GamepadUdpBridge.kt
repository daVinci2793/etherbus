package com.usbanywhere.server

import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress

data class DecodedRumbleFrame(
    val slotIndex: Int,
    val largeMotor: Int,
    val smallMotor: Int,
    val sessionEpoch: Long,
    val sequenceNumber: Int,
)

/**
 * Encodes and transmits authenticated 56-byte EtherBus UDP controller state frames and decodes
 * authenticated 36-byte reverse rumble frames matching EtherBus.Core.GamepadUdpCodec.
 */
class GamepadUdpBridge(
    private val targetHost: InetAddress,
    private val targetPort: Int = DEFAULT_UDP_PORT,
    private val sharedKey: ByteArray,
    private val sessionEpoch: Long = System.nanoTime(),
) : AutoCloseable {

    companion object {
        const val DEFAULT_UDP_PORT = 3245
        const val INPUT_FRAME_LENGTH = 56
        const val RUMBLE_FRAME_LENGTH = 36
        const val MSG_STATE: Byte = 0x01
        const val MSG_HEARTBEAT: Byte = 0x02
        const val MSG_DISCONNECT: Byte = 0x03
        const val MSG_RUMBLE: Byte = 0x10

        val totalPacketsSent = java.util.concurrent.atomic.AtomicLong(0L)
        val totalRumbleReceived = java.util.concurrent.atomic.AtomicLong(0L)

        fun buildXInputRumbleReport(largeMotor: Int, smallMotor: Int): ByteArray =
            com.etherbus.core.GamepadUdpCodec.buildXInputRumbleReport(largeMotor, smallMotor)

        fun decodeRumbleFrame(datagram: ByteArray, sharedKey: ByteArray): DecodedRumbleFrame? =
            com.etherbus.core.GamepadUdpCodec.decodeRumbleFrame(datagram, sharedKey)?.let {
                DecodedRumbleFrame(
                    it.slotIndex,
                    it.largeMotor,
                    it.smallMotor,
                    it.sessionEpoch,
                    it.sequenceNumber,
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
        ): ByteArray =
            com.etherbus.core.GamepadUdpCodec.encodeInputFrame(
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
            )
    }

    private val socket = DatagramSocket()
    private var seq = 0

    @Synchronized
    fun sendState(
        slotIndex: Int,
        buttons: Int,
        lt: Int,
        rt: Int,
        lx: Short,
        ly: Short,
        rx: Short,
        ry: Short,
        isHeartbeat: Boolean = false,
    ) {
        seq += 1
        val res =
            com.etherbus.core.GamepadUdpCodec.encodeInputFrameResult(
                msgType = if (isHeartbeat) MSG_HEARTBEAT else MSG_STATE,
                slotIndex = slotIndex,
                sessionEpoch = sessionEpoch,
                sequenceNumber = seq,
                buttons = buttons,
                leftTrigger = lt,
                rightTrigger = rt,
                lx = lx,
                ly = ly,
                rx = rx,
                ry = ry,
                sharedKey = sharedKey,
            )
        val payload = res.getOrNull() ?: return
        socket.send(DatagramPacket(payload, payload.size, targetHost, targetPort))
        totalPacketsSent.incrementAndGet()
    }

    @Synchronized
    fun sendDisconnect(slotIndex: Int) {
        seq += 1
        val res =
            com.etherbus.core.GamepadUdpCodec.encodeInputFrameResult(
                msgType = MSG_DISCONNECT,
                slotIndex = slotIndex,
                sessionEpoch = sessionEpoch,
                sequenceNumber = seq,
                buttons = 0,
                leftTrigger = 0,
                rightTrigger = 0,
                lx = 0,
                ly = 0,
                rx = 0,
                ry = 0,
                sharedKey = sharedKey,
            )
        val payload = res.getOrNull() ?: return
        socket.send(DatagramPacket(payload, payload.size, targetHost, targetPort))
        totalPacketsSent.incrementAndGet()
    }

    fun receiveRumble(timeoutMs: Int = 50): DecodedRumbleFrame? {
        return try {
            socket.soTimeout = timeoutMs
            val buf = ByteArray(RUMBLE_FRAME_LENGTH)
            val pkt = DatagramPacket(buf, buf.size)
            socket.receive(pkt)
            if (pkt.length != RUMBLE_FRAME_LENGTH) return null
            val decoded = decodeRumbleFrame(buf, sharedKey)
            if (decoded != null) {
                totalRumbleReceived.incrementAndGet()
            }
            decoded
        } catch (_: Exception) {
            null
        }
    }

    override fun close() {
        try {
            socket.close()
        } catch (_: Exception) {}
    }
}
