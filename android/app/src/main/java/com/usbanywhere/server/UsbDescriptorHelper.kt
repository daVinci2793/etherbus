package com.usbanywhere.server

/**
 * Pure USB descriptor sanitization and fallback extraction helpers used when a device stalls or
 * fails live EP0 GET_DESCRIPTOR control transfers on Android USB Host API.
 */
internal object UsbDescriptorHelper {

    private val BOOT_KEYBOARD_REPORT_DESC =
        intArrayOf(
                0x05,
                0x01,
                0x09,
                0x06,
                0xA1,
                0x01,
                0x05,
                0x07,
                0x19,
                0xE0,
                0x29,
                0xE7,
                0x15,
                0x00,
                0x25,
                0x01,
                0x75,
                0x01,
                0x95,
                0x08,
                0x81,
                0x02,
                0x95,
                0x01,
                0x75,
                0x08,
                0x81,
                0x01,
                0x95,
                0x05,
                0x75,
                0x01,
                0x05,
                0x08,
                0x19,
                0x01,
                0x29,
                0x05,
                0x91,
                0x02,
                0x95,
                0x01,
                0x75,
                0x03,
                0x91,
                0x01,
                0x95,
                0x06,
                0x75,
                0x08,
                0x15,
                0x00,
                0x25,
                0x65,
                0x05,
                0x07,
                0x19,
                0x00,
                0x29,
                0x65,
                0x81,
                0x00,
                0xC0,
            )
            .map { it.toByte() }
            .toByteArray()

    private val BOOT_MOUSE_REPORT_DESC =
        intArrayOf(
                0x05,
                0x01,
                0x09,
                0x02,
                0xA1,
                0x01,
                0x09,
                0x01,
                0xA1,
                0x00,
                0x05,
                0x09,
                0x19,
                0x01,
                0x29,
                0x03,
                0x15,
                0x00,
                0x25,
                0x01,
                0x95,
                0x03,
                0x75,
                0x01,
                0x81,
                0x02,
                0x95,
                0x01,
                0x75,
                0x05,
                0x81,
                0x01,
                0x05,
                0x01,
                0x09,
                0x30,
                0x09,
                0x31,
                0x15,
                0x81,
                0x25,
                0x7F,
                0x75,
                0x08,
                0x95,
                0x02,
                0x81,
                0x06,
                0xC0,
                0xC0,
            )
            .map { it.toByte() }
            .toByteArray()

    private val GAMEPAD_REPORT_DESC =
        intArrayOf(
                0x05,
                0x01,
                0x09,
                0x05,
                0xA1,
                0x01,
                0x05,
                0x09,
                0x19,
                0x01,
                0x29,
                0x10,
                0x15,
                0x00,
                0x25,
                0x01,
                0x75,
                0x01,
                0x95,
                0x10,
                0x81,
                0x02,
                0x05,
                0x01,
                0x09,
                0x30,
                0x09,
                0x31,
                0x09,
                0x32,
                0x09,
                0x35,
                0x15,
                0x00,
                0x26,
                0xFF,
                0x00,
                0x75,
                0x08,
                0x95,
                0x04,
                0x81,
                0x02,
                0xC0,
            )
            .map { it.toByte() }
            .toByteArray()

    /**
     * Clamps zero bInterval on Interrupt (0x03) and Isochronous (0x01) endpoints in a Configuration
     * descriptor bundle to 1 so Windows USBHUB3 validation succeeds.
     */
    fun sanitizeConfigDescriptor(raw: ByteArray): ByteArray {
        if (raw.size < 9 || (raw[1].toInt() and 0xFF) != 0x02) return raw
        var out: ByteArray? = null
        var pos = 0
        while (pos + 2 <= raw.size) {
            val bLen = raw[pos].toInt() and 0xFF
            val bType = raw[pos + 1].toInt() and 0xFF
            if (bLen < 2 || pos + bLen > raw.size) break
            if (bType == 0x05 && bLen >= 7) { // USB_DT_ENDPOINT
                val xferType = raw[pos + 3].toInt() and 0x03
                val bInterval = raw[pos + 6].toInt() and 0xFF
                if ((xferType == 1 || xferType == 3) && bInterval == 0) {
                    val copy = out ?: raw.copyOf().also { out = it }
                    copy[pos + 6] = 1
                }
            }
            pos += bLen
        }
        return out ?: raw
    }

    /**
     * Fallback descriptor extraction from Android's cached raw descriptors plus USB String
     * Descriptor synthesis from UsbDevice metadata.
     */
    fun extractDescriptorFallback(
        raw: ByteArray?,
        bmRequestType: Int,
        bRequest: Int,
        wValue: Int,
        wIndex: Int,
        wLength: Int,
        manufacturer: String? = null,
        product: String? = null,
        serialNumber: String? = null,
    ): ByteArray? {
        if (bRequest != 0x06 || wLength <= 0 || raw == null || raw.size < 18) return null
        val descType = (wValue ushr 8) and 0xFF
        val descIndex = wValue and 0xFF

        when (descType) {
            0x01 -> { // USB_DT_DEVICE
                if ((raw[1].toInt() and 0xFF) == 0x01) {
                    val len = minOf(raw[0].toInt() and 0xFF, raw.size, wLength)
                    return raw.copyOfRange(0, len)
                }
            }
            0x02 -> { // USB_DT_CONFIG
                var pos = 0
                var cfgIdx = 0
                while (pos + 2 <= raw.size) {
                    val bLen = raw[pos].toInt() and 0xFF
                    val bType = raw[pos + 1].toInt() and 0xFF
                    if (bLen < 2 || pos + bLen > raw.size) break
                    if (bType == 0x02 && pos + 4 <= raw.size) {
                        if (cfgIdx == descIndex) {
                            val totalLen =
                                (raw[pos + 2].toInt() and 0xFF) or
                                    ((raw[pos + 3].toInt() and 0xFF) shl 8)
                            val end = minOf(raw.size, pos + totalLen, pos + wLength)
                            return sanitizeConfigDescriptor(raw.copyOfRange(pos, end))
                        }
                        cfgIdx++
                    }
                    pos += bLen
                }
            }
            0x03 -> { // USB_DT_STRING
                if (descIndex == 0) {
                    val langId = byteArrayOf(4, 0x03, 0x09, 0x04) // en-US (0x0409)
                    return langId.copyOf(minOf(langId.size, wLength))
                }
                val iMfg = raw[14].toInt() and 0xFF
                val iProd = raw[15].toInt() and 0xFF
                val iSer = raw[16].toInt() and 0xFF
                val text =
                    when (descIndex) {
                        iSer -> serialNumber
                        iProd -> product
                        iMfg -> manufacturer
                        else -> null
                    }
                if (!text.isNullOrEmpty()) {
                    val utf16 = text.toByteArray(Charsets.UTF_16LE)
                    val bodyLen = minOf(utf16.size, 252)
                    val bLen = 2 + bodyLen
                    val out = ByteArray(bLen)
                    out[0] = bLen.toByte()
                    out[1] = 0x03
                    System.arraycopy(utf16, 0, out, 2, bodyLen)
                    return out.copyOf(minOf(out.size, wLength))
                }
            }
            0x21,
            0x22 -> { // HID_DT_HID (0x21) or HID_DT_REPORT (0x22)
                var pos = 0
                var curIface = -1
                var curProtocol = 0
                var hidReportLen = -1
                while (pos + 2 <= raw.size) {
                    val bLen = raw[pos].toInt() and 0xFF
                    val bType = raw[pos + 1].toInt() and 0xFF
                    if (bLen < 2 || pos + bLen > raw.size) break
                    if (bType == 0x04 && bLen >= 9) {
                        curIface = raw[pos + 2].toInt() and 0xFF
                        curProtocol = raw[pos + 7].toInt() and 0xFF
                    } else if (bType == 0x21 && curIface == (wIndex and 0xFF)) {
                        if (descType == 0x21) {
                            val end = minOf(raw.size, pos + bLen, pos + wLength)
                            return raw.copyOfRange(pos, end)
                        }
                        if (bLen >= 9) {
                            hidReportLen =
                                (raw[pos + 7].toInt() and 0xFF) or
                                    ((raw[pos + 8].toInt() and 0xFF) shl 8)
                            break
                        }
                    }
                    pos += bLen
                }
                if (descType == 0x22) {
                    val template =
                        when (curProtocol) {
                            1 -> BOOT_KEYBOARD_REPORT_DESC
                            2 -> BOOT_MOUSE_REPORT_DESC
                            else -> GAMEPAD_REPORT_DESC
                        }
                    val targetLen =
                        if (hidReportLen > 0) minOf(hidReportLen, wLength)
                        else minOf(template.size, wLength)
                    return if (targetLen <= template.size) {
                        template.copyOf(targetLen)
                    } else {
                        ByteArray(targetLen).also { out ->
                            System.arraycopy(template, 0, out, 0, template.size)
                        }
                    }
                }
            }
        }
        return null
    }
}
