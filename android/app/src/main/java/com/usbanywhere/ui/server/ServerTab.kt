package com.usbanywhere.ui.server

import android.content.pm.PackageManager
import android.util.Log
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.background
import androidx.compose.foundation.focusGroup
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.defaultMinSize
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.CheckCircle
import androidx.compose.material.icons.filled.PlayArrow
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material.icons.filled.Stop
import androidx.compose.material.icons.filled.Usb
import androidx.compose.material.icons.filled.Warning
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.SwitchDefaults
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.core.content.ContextCompat
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.usbanywhere.data.ServerRuntimeStats
import com.usbanywhere.data.UsbExportedDevice
import com.usbanywhere.server.UsbHostManager
import com.usbanywhere.theme.AccentError
import com.usbanywhere.theme.AccentWarning
import com.usbanywhere.theme.CardBorder
import com.usbanywhere.theme.DeepDarkBg
import com.usbanywhere.theme.NeonCyan
import com.usbanywhere.theme.NeonGreen
import com.usbanywhere.theme.SurfaceDark
import com.usbanywhere.ui.components.CategoryBadge
import com.usbanywhere.ui.components.TvSwitch
import com.usbanywhere.ui.components.tvFocusRing

@Composable
fun ServerTab(viewModel: ServerViewModel) {
    val stats by viewModel.serverStats.collectAsStateWithLifecycle()
    val devices by viewModel.connectedDevices.collectAsStateWithLifecycle()
    val isRefreshing by viewModel.isRefreshing.collectAsStateWithLifecycle()
    val context = LocalContext.current
    val videoPermission = remember(context) { UsbHostManager.resolveVideoDevicePermission(context) }
    var pendingBusIdForCamera by remember { mutableStateOf<String?>(null) }

    val cameraPermissionLauncher =
        rememberLauncherForActivityResult(
            ActivityResultContracts.RequestPermission(),
        ) { granted ->
            val busId = pendingBusIdForCamera
            pendingBusIdForCamera = null
            Log.i(
                "ServerTab",
                "Video permission ($videoPermission) granted=$granted for busId=$busId",
            )
            if (granted && busId != null) {
                viewModel.requestPermission(busId)
            }
        }
    val notificationPermissionLauncher =
        rememberLauncherForActivityResult(
            ActivityResultContracts.RequestPermission(),
        ) {
            if (!viewModel.serverStats.value.isRunning) viewModel.toggleServer()
        }

    // Returning from the system USB-permission dialog resumes the activity: re-read state
    androidx.lifecycle.compose.LifecycleResumeEffect(Unit) {
        viewModel.refreshDevices()
        onPauseOrDispose {}
    }

    LazyColumn(
        modifier =
            Modifier.fillMaxSize()
                .background(DeepDarkBg)
                .padding(horizontal = 20.dp, vertical = 12.dp),
        verticalArrangement = Arrangement.spacedBy(10.dp),
    ) {
        // Hero Server Status Card
        item {
            ServerStatusHeroCard(
                stats = stats,
                onToggle = {
                    if (
                        !stats.isRunning &&
                            android.os.Build.VERSION.SDK_INT >=
                                android.os.Build.VERSION_CODES.TIRAMISU &&
                            ContextCompat.checkSelfPermission(
                                context,
                                android.Manifest.permission.POST_NOTIFICATIONS,
                            ) != PackageManager.PERMISSION_GRANTED
                    ) {
                        notificationPermissionLauncher.launch(
                            android.Manifest.permission.POST_NOTIFICATIONS,
                        )
                    } else {
                        viewModel.toggleServer()
                    }
                },
            )
        }

        // Section Header: Devices + Refresh
        item {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Text(
                    text = "USB Devices (${devices.size})",
                    color = com.usbanywhere.theme.TextSecondary,
                    fontSize = 12.sp,
                    fontWeight = FontWeight.SemiBold,
                    letterSpacing = 0.4.sp,
                )

                IconButton(
                    onClick = { viewModel.refreshDevices() },
                    enabled = !isRefreshing,
                    modifier = Modifier.tvFocusRing(CircleShape),
                ) {
                    Icon(
                        imageVector = Icons.Default.Refresh,
                        contentDescription = "Refresh USB devices",
                        tint = NeonCyan,
                    )
                }
            }
        }

        if (devices.isEmpty()) {
            item {
                EmptyDevicesCard()
            }
        } else {
            val gamingDevices = devices.filter {
                it.category == com.usbanywhere.catalog.UsbCategory.CONTROLLER ||
                    it.category == com.usbanywhere.catalog.UsbCategory.STEERING_WHEEL
            }
            val storageDevices = devices.filter {
                it.category == com.usbanywhere.catalog.UsbCategory.STORAGE
            }
            val peripheralDevices = devices.filter { it !in gamingDevices && it !in storageDevices }

            fun renderDevicePermission(busId: String) {
                if (
                    viewModel.requiresCameraPermission(busId) &&
                        ContextCompat.checkSelfPermission(context, videoPermission) !=
                            PackageManager.PERMISSION_GRANTED
                ) {
                    pendingBusIdForCamera = busId
                    cameraPermissionLauncher.launch(videoPermission)
                } else {
                    viewModel.requestPermission(busId)
                }
            }

            if (gamingDevices.isNotEmpty()) {
                item(key = "hdr_gaming") {
                    Text(
                        text = "CONTROLLERS & GAMING (${gamingDevices.size})",
                        color = NeonGreen,
                        fontSize = 12.sp,
                        fontWeight = FontWeight.Bold,
                        letterSpacing = 1.sp,
                    )
                }
                items(gamingDevices, key = { it.busId }) { device ->
                    OtgDeviceCard(
                        device = device,
                        hasPermission = device.hasPermission,
                        onRequestPermission = { renderDevicePermission(device.busId) },
                        onToggleShare = { viewModel.toggleShare(device.busId) },
                    )
                }
            }

            if (peripheralDevices.isNotEmpty()) {
                item(key = "hdr_peripherals") {
                    Text(
                        text = "PERIPHERALS (${peripheralDevices.size})",
                        color = NeonCyan,
                        fontSize = 12.sp,
                        fontWeight = FontWeight.Bold,
                        letterSpacing = 1.sp,
                    )
                }
                items(peripheralDevices, key = { it.busId }) { device ->
                    OtgDeviceCard(
                        device = device,
                        hasPermission = device.hasPermission,
                        onRequestPermission = { renderDevicePermission(device.busId) },
                        onToggleShare = { viewModel.toggleShare(device.busId) },
                    )
                }
            }

            if (storageDevices.isNotEmpty()) {
                item(key = "hdr_storage") {
                    var storageExpanded by remember { mutableStateOf(false) }
                    Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                        OutlinedButton(
                            onClick = { storageExpanded = !storageExpanded },
                            shape = RoundedCornerShape(10.dp),
                            contentPadding = PaddingValues(horizontal = 14.dp, vertical = 10.dp),
                            modifier =
                                Modifier.fillMaxWidth()
                                    .tvFocusRing(RoundedCornerShape(10.dp), zoom = 1.02f),
                        ) {
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.SpaceBetween,
                                verticalAlignment = Alignment.CenterVertically,
                            ) {
                                Text(
                                    text = "Storage & Drives (${storageDevices.size})",
                                    color = com.usbanywhere.theme.TextSecondary,
                                    fontSize = 12.sp,
                                    fontWeight = FontWeight.SemiBold,
                                )
                                Text(
                                    text = if (storageExpanded) "Hide" else "Show",
                                    color = AccentWarning,
                                    fontSize = 12.sp,
                                    fontWeight = FontWeight.SemiBold,
                                )
                            }
                        }
                        if (storageExpanded) {
                            storageDevices.forEach { device ->
                                OtgDeviceCard(
                                    device = device,
                                    hasPermission = device.hasPermission,
                                    onRequestPermission = { renderDevicePermission(device.busId) },
                                    onToggleShare = { viewModel.toggleShare(device.busId) },
                                )
                            }
                        }
                    }
                }
            }
        }
    }
}

@Composable
fun ServerStatusHeroCard(
    stats: ServerRuntimeStats,
    onToggle: () -> Unit,
) {
    Card(
        modifier = Modifier.fillMaxWidth(),
        shape = RoundedCornerShape(12.dp),
        colors = CardDefaults.cardColors(containerColor = SurfaceDark),
        border = androidx.compose.foundation.BorderStroke(1.dp, CardBorder),
    ) {
        Column(modifier = Modifier.padding(horizontal = 16.dp, vertical = 12.dp)) {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Column(
                    modifier = Modifier.weight(1f).padding(end = 12.dp),
                ) {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Box(
                            modifier =
                                Modifier.size(10.dp)
                                    .clip(CircleShape)
                                    .background(if (stats.isRunning) NeonGreen else AccentError),
                        )
                        Spacer(modifier = Modifier.width(8.dp))
                        Text(
                            text = if (stats.isRunning) "SERVER ACTIVE" else "SERVER STOPPED",
                            color = if (stats.isRunning) NeonGreen else AccentError,
                            fontWeight = FontWeight.Bold,
                            fontSize = 12.sp,
                            letterSpacing = 1.sp,
                        )
                    }
                    Spacer(modifier = Modifier.height(4.dp))
                    Text(
                        text =
                            if (stats.isRunning) "${stats.listeningIp}:${stats.listeningPort}"
                            else "Idle",
                        color =
                            if (stats.isRunning) Color.White
                            else com.usbanywhere.theme.TextSecondary,
                        fontSize = 14.sp,
                        fontWeight = FontWeight.SemiBold,
                        fontFamily =
                            if (stats.isRunning) FontFamily.Monospace else FontFamily.Default,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis,
                    )
                }

                Button(
                    onClick = onToggle,
                    colors =
                        ButtonDefaults.buttonColors(
                            containerColor = if (stats.isRunning) AccentError else NeonGreen,
                            contentColor = if (stats.isRunning) Color.White else Color.Black,
                        ),
                    shape = RoundedCornerShape(12.dp),
                    contentPadding = PaddingValues(horizontal = 16.dp, vertical = 10.dp),
                    modifier =
                        Modifier.defaultMinSize(minWidth = 105.dp)
                            .tvFocusRing(RoundedCornerShape(12.dp)),
                ) {
                    Icon(
                        imageVector =
                            if (stats.isRunning) Icons.Default.Stop else Icons.Default.PlayArrow,
                        contentDescription = null,
                        modifier = Modifier.size(18.dp),
                    )
                    Spacer(modifier = Modifier.width(6.dp))
                    Text(
                        text = if (stats.isRunning) "STOP" else "START",
                        fontWeight = FontWeight.Bold,
                        maxLines = 1,
                        softWrap = false,
                    )
                }
            }

            if (stats.isRunning) {
                Spacer(modifier = Modifier.height(16.dp))
                Row(
                    modifier =
                        Modifier.fillMaxWidth()
                            .background(Color(0xFF0F141C), RoundedCornerShape(10.dp))
                            .padding(12.dp),
                    horizontalArrangement = Arrangement.SpaceAround,
                ) {
                    MetricColumn("CLIENTS", "${stats.activeClientsCount}")
                    MetricColumn("POLLING", String.format("%.0f Hz", stats.currentPollingRateHz))
                    MetricColumn("PACKETS", "${stats.totalPacketsSent}")
                }
            }

            if (stats.lastError != null) {
                Spacer(modifier = Modifier.height(10.dp))
                Text(
                    text = "Server error: ${stats.lastError}",
                    color = AccentError,
                    fontSize = 12.sp,
                )
            }

            if (stats.isRunning && stats.controlTlsError != null) {
                Spacer(modifier = Modifier.height(8.dp))
                Text(
                    text = "TLS control (:3246) unavailable: ${stats.controlTlsError}",
                    color = AccentWarning,
                    fontSize = 12.sp,
                )
            }
        }
    }
}

@Composable
fun MetricColumn(label: String, value: String) {
    Column(horizontalAlignment = Alignment.CenterHorizontally) {
        Text(
            text = label,
            color = Color.Gray,
            fontSize = 10.sp,
            fontWeight = FontWeight.SemiBold,
            letterSpacing = 1.sp,
        )
        Spacer(modifier = Modifier.height(2.dp))
        Text(
            text = value,
            color = NeonCyan,
            fontSize = 16.sp,
            fontWeight = FontWeight.Bold,
            fontFamily = FontFamily.Monospace,
        )
    }
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
fun OtgDeviceCard(
    device: UsbExportedDevice,
    hasPermission: Boolean,
    onRequestPermission: () -> Unit,
    onToggleShare: () -> Unit,
) {
    val policyCtx = LocalContext.current
    val policyKey = "${device.vendorHex}:${device.productHex}"
    var handoffPolicy by
        remember(policyKey) {
            mutableStateOf(
                com.usbanywhere.data.AppPreferences.getDeviceHandoffPolicy(policyCtx, policyKey),
            )
        }
    val policyLabel =
        when (handoffPolicy) {
            com.usbanywhere.gaming.sunshine.DeviceHandoffPolicy.ALWAYS_LOCAL -> "Policy: Local"
            com.usbanywhere.gaming.sunshine.DeviceHandoffPolicy.ONLY_DURING_STREAM ->
                "Policy: Stream Only"
            com.usbanywhere.gaming.sunshine.DeviceHandoffPolicy.ALWAYS_FORWARD ->
                "Policy: Always PC"
        }

    Card(
        modifier = Modifier.fillMaxWidth().focusGroup(),
        shape = RoundedCornerShape(12.dp),
        colors = CardDefaults.cardColors(containerColor = SurfaceDark),
        border = androidx.compose.foundation.BorderStroke(1.dp, CardBorder),
    ) {
        Row(
            modifier = Modifier.fillMaxWidth().padding(horizontal = 14.dp, vertical = 10.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(12.dp),
        ) {
            Column(
                modifier = Modifier.weight(1f),
                verticalArrangement = Arrangement.spacedBy(4.dp),
            ) {
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    CategoryBadge(category = device.category)
                    Text(
                        text = device.friendlyName,
                        color = Color.White,
                        fontSize = 14.sp,
                        fontWeight = FontWeight.SemiBold,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis,
                    )
                    if (device.isAttached) {
                        BadgeText("STREAMING", NeonGreen)
                    }
                    val leaseSnap by
                        com.usbanywhere.server.UsbGamepadStreamManager.leaseState
                            .collectAsStateWithLifecycle()
                    val boundSlotIdx =
                        if (leaseSnap.status == com.usbanywhere.server.GamepadLeaseStatus.SYNCED) {
                            leaseSnap.slots
                                .firstOrNull {
                                    it.spec.hardwareId.equals(
                                        "${device.vendorHex}:${device.productHex}",
                                        ignoreCase = true,
                                    )
                                }
                                ?.spec
                                ?.slotIndex
                        } else null
                    if (boundSlotIdx != null) {
                        BadgeText("SLOT $boundSlotIdx (PC)", com.usbanywhere.theme.ElectricBlue)
                    }
                }
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    Text(
                        text = "${device.manufacturerName} · ${device.speedLabel}",
                        color = com.usbanywhere.theme.TextSecondary,
                        fontSize = 11.sp,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis,
                    )
                    BadgeText("BUS ${device.busId}", com.usbanywhere.theme.TextHardware)
                    if (hasPermission) {
                        Icon(
                            imageVector = Icons.Default.CheckCircle,
                            contentDescription = "USB Access Granted",
                            tint = NeonGreen,
                            modifier = Modifier.size(13.dp),
                        )
                        Text(
                            text = "USB Ready",
                            color = NeonGreen,
                            fontSize = 11.sp,
                            fontWeight = FontWeight.Medium,
                        )
                    }
                }
            }

            Row(
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                OutlinedButton(
                    onClick = {
                        val entries = com.usbanywhere.gaming.sunshine.DeviceHandoffPolicy.entries
                        val next = entries[(entries.indexOf(handoffPolicy) + 1) % entries.size]
                        handoffPolicy = next
                        com.usbanywhere.data.AppPreferences.setDeviceHandoffPolicy(
                            policyCtx,
                            policyKey,
                            next,
                        )
                    },
                    shape = RoundedCornerShape(8.dp),
                    contentPadding = PaddingValues(horizontal = 10.dp, vertical = 6.dp),
                    modifier =
                        Modifier.defaultMinSize(minWidth = 1.dp, minHeight = 34.dp)
                            .tvFocusRing(RoundedCornerShape(8.dp), zoom = 1.03f),
                ) {
                    Text(
                        policyLabel,
                        fontSize = 11.sp,
                        color = NeonCyan,
                        maxLines = 1,
                        softWrap = false,
                    )
                }

                if (!hasPermission) {
                    Button(
                        onClick = onRequestPermission,
                        colors =
                            ButtonDefaults.buttonColors(
                                containerColor = AccentWarning,
                                contentColor = Color.Black,
                            ),
                        shape = RoundedCornerShape(8.dp),
                        contentPadding = PaddingValues(horizontal = 12.dp, vertical = 6.dp),
                        modifier =
                            Modifier.defaultMinSize(minWidth = 1.dp, minHeight = 34.dp)
                                .tvFocusRing(RoundedCornerShape(8.dp), zoom = 1.03f),
                    ) {
                        Icon(
                            imageVector = Icons.Default.Warning,
                            contentDescription = null,
                            modifier = Modifier.size(14.dp),
                        )
                        Spacer(modifier = Modifier.width(5.dp))
                        Text(
                            "Grant USB",
                            fontWeight = FontWeight.Bold,
                            fontSize = 11.sp,
                            maxLines = 1,
                            softWrap = false,
                        )
                    }
                }

                TvSwitch(
                    checked = device.isShared,
                    onCheckedChange = { onToggleShare() },
                    colors =
                        SwitchDefaults.colors(
                            checkedThumbColor = Color.White,
                            checkedTrackColor = NeonGreen,
                        ),
                )
            }
        }
    }
}

@Composable
fun BadgeText(text: String, color: Color) {
    Box(
        modifier =
            Modifier.background(Color(0xFF18191E), RoundedCornerShape(6.dp))
                .padding(horizontal = 8.dp, vertical = 4.dp),
    ) {
        Text(
            text = text,
            color = color,
            fontSize = 11.sp,
            fontFamily = FontFamily.Monospace,
            fontWeight = FontWeight.SemiBold,
            maxLines = 1,
            softWrap = false,
            overflow = TextOverflow.Ellipsis,
        )
    }
}

@Composable
fun EmptyDevicesCard() {
    Card(
        modifier = Modifier.fillMaxWidth(),
        shape = RoundedCornerShape(14.dp),
        colors = CardDefaults.cardColors(containerColor = SurfaceDark),
        border = androidx.compose.foundation.BorderStroke(1.dp, CardBorder),
    ) {
        Column(
            modifier = Modifier.fillMaxWidth().padding(32.dp),
            horizontalAlignment = Alignment.CenterHorizontally,
        ) {
            Icon(
                imageVector = Icons.Default.Usb,
                contentDescription = null,
                tint = Color.Gray,
                modifier = Modifier.size(48.dp),
            )
            Spacer(modifier = Modifier.height(12.dp))
            Text(
                text = "No USB OTG Devices Detected",
                color = Color.White,
                fontSize = 16.sp,
                fontWeight = FontWeight.Bold,
            )
            Spacer(modifier = Modifier.height(4.dp))
            Text(
                text =
                    "Plug in a controller, mouse, or USB device using an OTG adapter or USB-C hub.",
                color = Color.Gray,
                fontSize = 12.sp,
                textAlign = androidx.compose.ui.text.style.TextAlign.Center,
            )
        }
    }
}
