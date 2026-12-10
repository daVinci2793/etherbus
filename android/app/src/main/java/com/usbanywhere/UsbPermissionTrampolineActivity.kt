package com.usbanywhere

import android.app.Activity
import android.content.Intent
import android.hardware.usb.UsbDevice
import android.hardware.usb.UsbManager
import android.os.Build
import android.os.Bundle
import android.util.Log
import com.usbanywhere.data.AppPreferences
import com.usbanywhere.server.UsbHostManager
import com.usbanywhere.server.UsbIpServerService

/**
 * Invisible Theme.NoDisplay trampoline for USB_DEVICE_ATTACHED.
 *
 * When a user checks "Always open EtherBus when this USB device is connected" once,
 * Android silently grants UsbManager permission whenever a controller dongle wakes from
 * sleep and re-enumerates on a new Bus ID (e.g. 8BitDo Ultimate 2 2dc8:6013 -> 2dc8:310b)
 * without pulling MainActivity over Moonlight or interrupting gameplay.
 */
class UsbPermissionTrampolineActivity : Activity() {

    companion object {
        private const val TAG = "UsbTrampoline"
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)

        val device: UsbDevice? = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            intent?.getParcelableExtra(UsbManager.EXTRA_DEVICE, UsbDevice::class.java)
        } else {
            @Suppress("DEPRECATION")
            intent?.getParcelableExtra(UsbManager.EXTRA_DEVICE)
        }

        if (device != null) {
            Log.i(
                TAG,
                "Silent USB_DEVICE_ATTACHED received: %04x:%04x (%s)"
                    .format(device.vendorId, device.productId, device.deviceName)
            )
            UsbHostManager.get(applicationContext).refreshDevices()

            if (AppPreferences.isAutostartOnUsb(applicationContext) &&
                !UsbIpServerService.serverStats.value.isRunning
            ) {
                val svcIntent = Intent(applicationContext, UsbIpServerService::class.java).apply {
                    action = UsbIpServerService.ACTION_START
                }
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                    startForegroundService(svcIntent)
                } else {
                    startService(svcIntent)
                }
            }
        }

        finish()
    }
}
