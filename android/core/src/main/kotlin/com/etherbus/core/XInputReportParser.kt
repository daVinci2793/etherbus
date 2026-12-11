package com.etherbus.core

data class DecodedXInputReport(
    val buttons: Int,
    val leftTrigger: Int,
    val rightTrigger: Int,
    val leftStickX: Short,
    val leftStickY: Short,
    val rightStickX: Short,
    val rightStickY: Short
) {
    companion object {
        val NEUTRAL = DecodedXInputReport(0, 0, 0, 0, 0, 0, 0)
    }
}

/**
 * Pure JVM parser for standard 20-byte USB XInput interrupt IN reports ([0x00, 0x14, ...]).
 */
object XInputReportParser {
    fun parse(data: ByteArray, length: Int): DecodedXInputReport? {
        if (length < 14 || data.size < length) return null
        if (data[0] != 0x00.toByte() || data[1] != 0x14.toByte()) return null

        val b2 = data[2].toInt() and 0xFF
        val b3 = data[3].toInt() and 0xFF

        var buttons = 0
        if ((b3 and 0x10) != 0) buttons = buttons or 0x0001 // A
        if ((b3 and 0x20) != 0) buttons = buttons or 0x0002 // B
        if ((b3 and 0x40) != 0) buttons = buttons or 0x0004 // X
        if ((b3 and 0x80) != 0) buttons = buttons or 0x0008 // Y
        if ((b3 and 0x01) != 0) buttons = buttons or 0x0010 // LB
        if ((b3 and 0x02) != 0) buttons = buttons or 0x0020 // RB
        if ((b3 and 0x04) != 0) buttons = buttons or 0x0100 // Guide
        if ((b2 and 0x20) != 0) buttons = buttons or 0x0040 // Back
        if ((b2 and 0x10) != 0) buttons = buttons or 0x0080 // Start
        if ((b2 and 0x40) != 0) buttons = buttons or 0x0200 // LS
        if ((b2 and 0x80) != 0) buttons = buttons or 0x0400 // RS
        if ((b2 and 0x01) != 0) buttons = buttons or 0x1000 // D-Pad Up
        if ((b2 and 0x02) != 0) buttons = buttons or 0x2000 // D-Pad Down
        if ((b2 and 0x04) != 0) buttons = buttons or 0x4000 // D-Pad Left
        if ((b2 and 0x08) != 0) buttons = buttons or 0x8000 // D-Pad Right

        val lt = data[4].toInt() and 0xFF
        val rt = data[5].toInt() and 0xFF
        val lx = ((data[6].toInt() and 0xFF) or ((data[7].toInt() and 0xFF) shl 8)).toShort()
        val ly = ((data[8].toInt() and 0xFF) or ((data[9].toInt() and 0xFF) shl 8)).toShort()
        val rx = ((data[10].toInt() and 0xFF) or ((data[11].toInt() and 0xFF) shl 8)).toShort()
        val ry = ((data[12].toInt() and 0xFF) or ((data[13].toInt() and 0xFF) shl 8)).toShort()

        return DecodedXInputReport(buttons, lt, rt, lx, ly, rx, ry)
    }

    /**
     * Pure safety predicate: returns true if a physical USB gamepad has stopped sending reports
     * for at least [staleReadThreshold] consecutive reads while buttons, triggers, or sticks
     * remain deflected beyond the resting deadzone.
     */
    fun isStaleHeldInput(
        state: DecodedXInputReport,
        consecutiveReadErrors: Int,
        staleReadThreshold: Int = 40,
        stickThreshold: Int = 8000
    ): Boolean {
        if (consecutiveReadErrors < staleReadThreshold) return false
        return state.buttons != 0 ||
            state.leftTrigger != 0 ||
            state.rightTrigger != 0 ||
            kotlin.math.abs(state.leftStickX.toInt()) > stickThreshold ||
            kotlin.math.abs(state.leftStickY.toInt()) > stickThreshold ||
            kotlin.math.abs(state.rightStickX.toInt()) > stickThreshold ||
            kotlin.math.abs(state.rightStickY.toInt()) > stickThreshold
    }
}
