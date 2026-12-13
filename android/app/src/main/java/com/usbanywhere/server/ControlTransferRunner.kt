package com.usbanywhere.server

import android.hardware.usb.UsbDeviceConnection
import android.util.Log
import com.usbanywhere.protocol.UsbIpCmdSubmit
import com.usbanywhere.protocol.UsbIpConstants

internal data class ControlTransferResult(
    val status: Int,
    val inData: ByteArray?,
    val actualOutLength: Int?,
)

/**
 * Executes EP0 USB control transfers for a single attached device, intercepting SET_CONFIGURATION,
 * SET_INTERFACE, and CLEAR_HALT as required by the Linux USB/IP stub contract.
 */
internal class ControlTransferRunner(
    private val busId: String,
    private val connection: UsbDeviceConnection,
    private val hostManager: UsbHostManager,
    private val fd: Int,
    private val onFatal: () -> Unit,
) {
    companion object {
        private const val TAG = "ControlTransferRunner"
        const val CONTROL_TIMEOUT_MS = 5000

        const val ACTION_PASSTHROUGH = 0
        const val ACTION_SET_CONFIGURATION = 1
        const val ACTION_SET_INTERFACE = 2
        const val ACTION_CLEAR_HALT = 3

        /** Requests the stub must not forward to the device as a raw control transfer. */
        fun classifyControl(setup: ByteArray): Int {
            val bmRequestType = setup[0].toInt() and 0xFF
            val bRequest = setup[1].toInt() and 0xFF
            val wValue = (setup[2].toInt() and 0xFF) or ((setup[3].toInt() and 0xFF) shl 8)
            return when {
                bmRequestType == 0x00 && bRequest == 0x09 -> ACTION_SET_CONFIGURATION
                bmRequestType == 0x01 && bRequest == 0x0B -> ACTION_SET_INTERFACE
                bmRequestType == 0x02 && bRequest == 0x01 && wValue == 0x0000 -> ACTION_CLEAR_HALT
                else -> ACTION_PASSTHROUGH
            }
        }

        /**
         * USB 2.0 section 9.4.7 / 9.4.10: standard SET_CONFIGURATION / SET_INTERFACE require the
         * high byte of wValue to be zero.
         */
        fun isValidStandardWValue(wValue: Int): Boolean = (wValue ushr 8) == 0

        /**
         * Returns true when a native submit error indicates device removal or revoked USB
         * permission.
         */
        fun isFatalDeviceGoneError(rc: Int): Boolean =
            rc == UsbIpConstants.ENODEV ||
                rc == UsbIpConstants.ESHUTDOWN ||
                rc == UsbIpConstants.EACCES ||
                rc == UsbIpConstants.EPERM
    }

    fun execute(cmd: UsbIpCmdSubmit, outPayload: ByteArray?): ControlTransferResult {
        val s = cmd.setup
        val bmRequestType = s[0].toInt() and 0xFF
        val bRequest = s[1].toInt() and 0xFF
        val wValue = (s[2].toInt() and 0xFF) or ((s[3].toInt() and 0xFF) shl 8)
        val wIndex = (s[4].toInt() and 0xFF) or ((s[5].toInt() and 0xFF) shl 8)
        val wLength = (s[6].toInt() and 0xFF) or ((s[7].toInt() and 0xFF) shl 8)

        when (classifyControl(s)) {
            ACTION_SET_CONFIGURATION -> {
                if (!isValidStandardWValue(wValue)) {
                    Log.w(
                        TAG,
                        "SET_CONFIGURATION(0x${wValue.toString(16)}) rejected on $busId: high byte non-zero",
                    )
                    return ControlTransferResult(UsbIpConstants.EPIPE, null, 0)
                }
                if (!hostManager.isCurrentConfiguration(busId, wValue)) {
                    Log.w(
                        TAG,
                        "SET_CONFIGURATION($wValue) on $busId: only the default configuration is supported, faking success",
                    )
                }
                hostManager.resetAltSettings(busId)
                return ControlTransferResult(UsbIpConstants.USBIP_STATUS_OK, null, 0)
            }
            ACTION_SET_INTERFACE -> {
                if (!isValidStandardWValue(wValue)) {
                    Log.w(
                        TAG,
                        "SET_INTERFACE(if=$wIndex alt=0x${wValue.toString(16)}) rejected on $busId: high byte non-zero",
                    )
                    return ControlTransferResult(UsbIpConstants.EPIPE, null, 0)
                }
                val ok = hostManager.setInterface(busId, connection, wIndex, wValue)
                if (!ok) Log.w(TAG, "SET_INTERFACE(if=$wIndex alt=$wValue) failed on $busId")
                return ControlTransferResult(
                    if (ok) UsbIpConstants.USBIP_STATUS_OK else UsbIpConstants.EPIPE,
                    null,
                    0,
                )
            }
            ACTION_CLEAR_HALT -> {
                val rc =
                    if (NativeUsbfsBridge.isAvailable && fd >= 0) {
                        NativeUsbfsBridge.nativeClearHalt(fd, wIndex and 0xFF)
                    } else {
                        UsbIpConstants.EOPNOTSUPP
                    }
                if (isFatalDeviceGoneError(rc)) onFatal()
                // A raw CLEAR_FEATURE cannot reset the host controller's data toggle.
                return ControlTransferResult(rc, null, 0)
            }
        }

        val isIn = (bmRequestType and 0x80) != 0
        return if (isIn) {
            executeControlIn(cmd, bmRequestType, bRequest, wValue, wIndex, wLength)
        } else {
            executeControlOut(bmRequestType, bRequest, wValue, wIndex, wLength, outPayload)
        }
    }

    private fun executeControlIn(
        cmd: UsbIpCmdSubmit,
        bmRequestType: Int,
        bRequest: Int,
        wValue: Int,
        wIndex: Int,
        wLength: Int,
    ): ControlTransferResult {
        val buffer = ByteArray(wLength)
        val n =
            connection.controlTransfer(
                bmRequestType,
                bRequest,
                wValue,
                wIndex,
                buffer,
                wLength,
                CONTROL_TIMEOUT_MS,
            )
        if (n >= 0) {
            val actual = minOf(n, cmd.transferBufferLength.coerceAtLeast(0))
            val payload = buffer.copyOf(actual)
            val sanitized =
                if (bRequest == 0x06 && ((wValue ushr 8) and 0xFF) == 0x02) {
                    UsbDescriptorHelper.sanitizeConfigDescriptor(payload)
                } else {
                    payload
                }
            return ControlTransferResult(UsbIpConstants.USBIP_STATUS_OK, sanitized, null)
        }

        val nativeDev = hostManager.findNativeDevice(busId)
        val mfg =
            try {
                nativeDev?.manufacturerName
            } catch (_: Exception) {
                null
            }
        val prod =
            try {
                nativeDev?.productName
            } catch (_: Exception) {
                null
            }
        val ser =
            try {
                nativeDev?.serialNumber
            } catch (_: Exception) {
                null
            }
        val fallback =
            try {
                UsbDescriptorHelper.extractDescriptorFallback(
                    connection.rawDescriptors,
                    bmRequestType,
                    bRequest,
                    wValue,
                    wIndex,
                    wLength,
                    manufacturer = mfg,
                    product = prod,
                    serialNumber = ser,
                )
            } catch (_: Exception) {
                null
            }
        if (fallback != null) {
            val actual = minOf(fallback.size, cmd.transferBufferLength.coerceAtLeast(0))
            Log.i(
                TAG,
                "Control IN served via rawDescriptors fallback: type=0x%02x req=0x%02x val=0x%04x idx=0x%04x (%d bytes)"
                    .format(bmRequestType, bRequest, wValue, wIndex, actual),
            )
            return ControlTransferResult(
                UsbIpConstants.USBIP_STATUS_OK,
                fallback.copyOf(actual),
                null,
            )
        }
        Log.w(
            TAG,
            "Control IN failed: type=0x%02x req=0x%02x val=0x%04x idx=0x%04x len=%d"
                .format(bmRequestType, bRequest, wValue, wIndex, wLength),
        )
        return ControlTransferResult(UsbIpConstants.EPIPE, null, 0)
    }

    private fun executeControlOut(
        bmRequestType: Int,
        bRequest: Int,
        wValue: Int,
        wIndex: Int,
        wLength: Int,
        outPayload: ByteArray?,
    ): ControlTransferResult {
        val payload = outPayload ?: ByteArray(0)
        val len = minOf(wLength, payload.size)
        val n =
            connection.controlTransfer(
                bmRequestType,
                bRequest,
                wValue,
                wIndex,
                payload,
                len,
                CONTROL_TIMEOUT_MS,
            )
        if (n >= 0) {
            val actualOut =
                if (bmRequestType == 0x02 && bRequest == 0x01 && wValue == 0x0000) 0 else n
            return ControlTransferResult(UsbIpConstants.USBIP_STATUS_OK, null, actualOut)
        }
        Log.w(
            TAG,
            "Control OUT failed: type=0x%02x req=0x%02x val=0x%04x idx=0x%04x len=%d"
                .format(bmRequestType, bRequest, wValue, wIndex, wLength),
        )
        return ControlTransferResult(UsbIpConstants.EPIPE, null, 0)
    }
}
