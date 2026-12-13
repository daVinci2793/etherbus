package com.usbanywhere.server

import android.Manifest
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.hardware.usb.UsbDevice
import android.os.Build
import android.util.Log
import androidx.core.app.NotificationCompat
import androidx.core.content.ContextCompat
import com.usbanywhere.data.AppPreferences

internal object UsbStartRequest {
    const val NOTIFICATION_ID = 3242
    private const val CHANNEL_ID = "etherbus_usb_start"

    fun handle(context: Context, device: UsbDevice) {
        if (
            !AppPreferences.isAutostartOnUsb(context) ||
                UsbIpServerService.serverStats.value.isRunning
        )
            return
        if (!UsbHostManager.get(context).isEligibleForAutoStart(device)) return
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.S) {
            UsbIpServerService.startService(context)
            return
        }
        if (
            Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
                ContextCompat.checkSelfPermission(
                    context,
                    Manifest.permission.POST_NOTIFICATIONS,
                ) != PackageManager.PERMISSION_GRANTED
        ) {
            Log.i(
                "UsbStartRequest",
                "Open EtherBus to start sharing; USB attach notifications are disabled.",
            )
            return
        }
        val manager = context.getSystemService(NotificationManager::class.java)
        manager.createNotificationChannel(
            NotificationChannel(
                CHANNEL_ID,
                "USB sharing requests",
                NotificationManager.IMPORTANCE_DEFAULT,
            ),
        )
        val start =
            PendingIntent.getForegroundService(
                context,
                NOTIFICATION_ID,
                Intent(context, UsbIpServerService::class.java)
                    .setAction(UsbIpServerService.ACTION_START),
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE,
            )
        manager.notify(
            NOTIFICATION_ID,
            NotificationCompat.Builder(context, CHANNEL_ID)
                .setSmallIcon(android.R.drawable.stat_sys_upload)
                .setContentTitle("USB device connected")
                .setContentText("Tap to start EtherBus sharing.")
                .setContentIntent(start)
                .setAutoCancel(true)
                .build(),
        )
    }
}
