package com.usbanywhere.ui.settings

import android.app.Activity
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.view.WindowManager
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.material.icons.filled.Share
import androidx.compose.ui.platform.LocalContext
import com.usbanywhere.BuildConfig
import com.usbanywhere.ui.components.TvSwitch
import com.usbanywhere.ui.components.tvFocusRing
import androidx.compose.foundation.background
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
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
import androidx.compose.foundation.border
import androidx.compose.material.icons.filled.Bolt
import androidx.compose.material.icons.filled.ContentCopy
import androidx.compose.material.icons.filled.Delete
import androidx.compose.material.icons.filled.Headset
import androidx.compose.material.icons.filled.Key
import androidx.compose.material.icons.filled.Lan
import androidx.compose.material.icons.filled.Lock
import androidx.compose.material.icons.filled.Notifications
import androidx.compose.material.icons.filled.PowerSettingsNew
import androidx.compose.material.icons.filled.QrCode2
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material.icons.filled.Router
import androidx.compose.material.icons.filled.Security
import androidx.compose.material.icons.filled.Shield
import androidx.compose.material.icons.filled.Terminal
import androidx.compose.material.icons.filled.Tune
import androidx.compose.material.icons.filled.Tv
import androidx.compose.material.icons.filled.Usb
import androidx.compose.material.icons.filled.Vibration
import androidx.compose.material.icons.filled.VpnLock
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.FilterChip
import androidx.compose.material3.FilterChipDefaults
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.Switch
import androidx.compose.material3.SwitchDefaults
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.usbanywhere.audio.UsbAudioBridge
import com.usbanywhere.net.wan.CyberQrGenerator
import com.usbanywhere.net.wan.WanInterfaceDetector
import com.usbanywhere.net.wan.WanPairingToken
import com.usbanywhere.theme.CardBorder
import com.usbanywhere.theme.DeepDarkBg
import com.usbanywhere.theme.ElectricBlue
import com.usbanywhere.theme.NeonCyan
import com.usbanywhere.theme.NeonGreen
import com.usbanywhere.theme.SurfaceDark

@Composable
fun SettingsTab(viewModel: SettingsViewModel) {
    val esports8000Hz by viewModel.isEsports8000HzEnabled.collectAsStateWithLifecycle()
    val keepAwake by viewModel.isKeepAwakeEnabled.collectAsStateWithLifecycle()
    val oledDimMode by viewModel.isOledDimModeEnabled.collectAsStateWithLifecycle()
    val autostartOnUsb by viewModel.isAutostartOnUsbEnabled.collectAsStateWithLifecycle()
    val autostartOnBoot by viewModel.isAutostartOnBootEnabled.collectAsStateWithLifecycle()
    val kioskMode by viewModel.isKioskModeEnabled.collectAsStateWithLifecycle()
    val serverPort by viewModel.serverPort.collectAsStateWithLifecycle()
    val sunshinePort by viewModel.sunshinePort.collectAsStateWithLifecycle()
    val notificationsEnabled by viewModel.isNotificationsEnabled.collectAsStateWithLifecycle()
    val hapticFeedbackEnabled by viewModel.isHapticFeedbackEnabled.collectAsStateWithLifecycle()
    val isRootAvailable by viewModel.isRootAvailable.collectAsStateWithLifecycle()
    val bindAddress by viewModel.bindAddress.collectAsStateWithLifecycle()
    val updateState by viewModel.updateState.collectAsStateWithLifecycle()
    val logs by viewModel.logs.collectAsStateWithLifecycle()
    val diagnosticExportStatus by viewModel.diagnosticExportStatus.collectAsStateWithLifecycle()
    val rememberedDevices by viewModel.rememberedDevices.collectAsStateWithLifecycle()
    val isNativeUsbfsAvailable by viewModel.isNativeUsbfsAvailable.collectAsStateWithLifecycle()
    val context = LocalContext.current

    LaunchedEffect(Unit) {
        viewModel.refreshRememberedDevices()
    }

    LaunchedEffect(keepAwake, oledDimMode) {
        val win = (context as? Activity)?.window ?: return@LaunchedEffect
        if (keepAwake) {
            win.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        } else {
            win.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        }
        val lp = win.attributes
        lp.screenBrightness = com.usbanywhere.MainActivity.computeScreenBrightness(
            keepAwake = keepAwake,
            oledDimMode = oledDimMode,
            temporarilyAwake = false
        )
        win.attributes = lp
    }

    var showNetworkSection by remember { mutableStateOf(false) }
    var showSecondarySection by remember { mutableStateOf(false) }
    var showDiagnosticsSection by remember { mutableStateOf(false) }

    LazyColumn(
        modifier = Modifier
            .fillMaxSize()
            .background(DeepDarkBg)
            .padding(horizontal = 20.dp, vertical = 12.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        // TIER 1: Essential Server & Startup Controls
        item(key = "hdr_core") {
            Text(
                text = "SERVER & STARTUP",
                color = com.usbanywhere.theme.TextSecondary,
                fontSize = 11.sp,
                fontWeight = FontWeight.Bold,
                letterSpacing = 1.sp
            )
        }

        item(key = "card_core") {
            Card(
                modifier = Modifier.fillMaxWidth(),
                shape = RoundedCornerShape(12.dp),
                colors = CardDefaults.cardColors(containerColor = SurfaceDark),
                border = androidx.compose.foundation.BorderStroke(1.dp, CardBorder)
            ) {
                Column(modifier = Modifier.padding(horizontal = 16.dp, vertical = 12.dp)) {
                    SettingToggleRow(
                        icon = Icons.Default.Bolt,
                        iconColor = NeonGreen,
                        title = "Low-Latency Mode",
                        subtitle = "TCP_NODELAY and 64 KB URB ring buffers",
                        checked = esports8000Hz,
                        onCheckedChange = { viewModel.toggleEsports8000Hz() }
                    )

                    Spacer(modifier = Modifier.height(10.dp))
                    Box(modifier = Modifier.fillMaxWidth().height(1.dp).background(CardBorder))
                    Spacer(modifier = Modifier.height(10.dp))

                    SettingToggleRow(
                        icon = Icons.Default.Tune,
                        iconColor = NeonCyan,
                        title = "Keep Awake",
                        subtitle = "Hold WakeLock and High-Perf Wi-Fi while sharing",
                        checked = keepAwake,
                        onCheckedChange = { viewModel.toggleKeepAwake() }
                    )

                    Spacer(modifier = Modifier.height(10.dp))
                    Box(modifier = Modifier.fillMaxWidth().height(1.dp).background(CardBorder))
                    Spacer(modifier = Modifier.height(10.dp))

                    SettingToggleRow(
                        icon = Icons.Default.PowerSettingsNew,
                        iconColor = ElectricBlue,
                        title = "Start on Boot",
                        subtitle = "Run server automatically when Android starts",
                        checked = autostartOnBoot,
                        onCheckedChange = { viewModel.toggleAutostartOnBoot() }
                    )

                    Spacer(modifier = Modifier.height(10.dp))
                    Box(modifier = Modifier.fillMaxWidth().height(1.dp).background(CardBorder))
                    Spacer(modifier = Modifier.height(10.dp))

                    SettingToggleRow(
                        icon = Icons.Default.Usb,
                        iconColor = NeonCyan,
                        title = "Start on USB Attach",
                        subtitle = "Start server when a non-storage USB device connects",
                        checked = autostartOnUsb,
                        onCheckedChange = { viewModel.toggleAutostartOnUsb() }
                    )

                    Spacer(modifier = Modifier.height(10.dp))
                    Box(modifier = Modifier.fillMaxWidth().height(1.dp).background(CardBorder))
                    Spacer(modifier = Modifier.height(10.dp))

                    val pm = remember(context) { context.getSystemService(Context.POWER_SERVICE) as? android.os.PowerManager }
                    var isIgnoringBattery by remember { mutableStateOf(pm?.isIgnoringBatteryOptimizations(context.packageName) == true) }
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Row(modifier = Modifier.weight(1f), verticalAlignment = Alignment.CenterVertically) {
                            Icon(imageVector = Icons.Default.Shield, contentDescription = null, tint = NeonGreen, modifier = Modifier.size(22.dp))
                            Spacer(modifier = Modifier.width(12.dp))
                            Column {
                                Text("Unrestricted Background", color = Color.White, fontSize = 14.sp, fontWeight = FontWeight.SemiBold)
                                Text(
                                    text = if (isIgnoringBattery) "Exempt from Android Doze throttling" else "Allow background sockets during sleep",
                                    color = com.usbanywhere.theme.TextSecondary,
                                    fontSize = 11.sp
                                )
                            }
                        }
                        if (isIgnoringBattery) {
                            Text("Active", color = NeonGreen, fontSize = 12.sp, fontWeight = FontWeight.SemiBold)
                        } else {
                            Button(
                                onClick = {
                                    try {
                                        val intent = android.content.Intent(
                                            android.provider.Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS,
                                            android.net.Uri.parse("package:${context.packageName}")
                                        )
                                        context.startActivity(intent)
                                        isIgnoringBattery = pm?.isIgnoringBatteryOptimizations(context.packageName) == true
                                    } catch (_: Exception) {}
                                },
                                colors = ButtonDefaults.buttonColors(containerColor = ElectricBlue, contentColor = Color.White),
                                shape = RoundedCornerShape(8.dp),
                                modifier = Modifier.tvFocusRing(RoundedCornerShape(8.dp), zoom = 1.03f)
                            ) {
                                Text("Allow", fontSize = 12.sp, fontWeight = FontWeight.Bold)
                            }
                        }
                    }
                }
            }
        }

        // TIER 1: Remembered USB Devices
        item(key = "hdr_remembered") {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text(
                    text = "REMEMBERED USB DEVICES (${rememberedDevices.size})",
                    color = com.usbanywhere.theme.TextSecondary,
                    fontSize = 11.sp,
                    fontWeight = FontWeight.Bold,
                    letterSpacing = 1.sp
                )
                if (rememberedDevices.isNotEmpty()) {
                    Button(
                        onClick = { viewModel.clearRememberedDevices() },
                        colors = ButtonDefaults.buttonColors(containerColor = Color(0xFF1E293B), contentColor = Color.White),
                        shape = RoundedCornerShape(8.dp),
                        contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp),
                        modifier = Modifier.height(28.dp).tvFocusRing(RoundedCornerShape(8.dp), zoom = 1.03f)
                    ) {
                        Text("Clear All", fontSize = 11.sp)
                    }
                }
            }
        }

        item(key = "card_remembered") {
            Card(
                modifier = Modifier.fillMaxWidth(),
                shape = RoundedCornerShape(12.dp),
                colors = CardDefaults.cardColors(containerColor = SurfaceDark),
                border = androidx.compose.foundation.BorderStroke(1.dp, CardBorder)
            ) {
                Column(modifier = Modifier.padding(14.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    if (rememberedDevices.isEmpty()) {
                        Text(
                            text = "No remembered USB devices yet. Toggling Share on a device saves its preference across reconnects.",
                            color = com.usbanywhere.theme.TextSecondary,
                            fontSize = 12.sp
                        )
                    } else {
                        rememberedDevices.forEach { dev ->
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.SpaceBetween,
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Column(modifier = Modifier.weight(1f)) {
                                    Text(
                                        text = dev.displayName,
                                        color = Color.White,
                                        fontSize = 13.sp,
                                        fontWeight = FontWeight.SemiBold
                                    )
                                    val serialSuffix = if (dev.serial.isNotEmpty()) " · SN: ${dev.serial}" else ""
                                    Text(
                                        text = "%04X:%04X%s".format(dev.vendorId, dev.productId, serialSuffix),
                                        color = com.usbanywhere.theme.TextSecondary,
                                        fontSize = 11.sp,
                                        fontFamily = FontFamily.Monospace
                                    )
                                }
                                Row(verticalAlignment = Alignment.CenterVertically) {
                                    Box(
                                        modifier = Modifier
                                            .background(
                                                if (dev.autoShare) NeonGreen.copy(alpha = 0.16f) else Color(0xFF334155),
                                                RoundedCornerShape(6.dp)
                                            )
                                            .padding(horizontal = 8.dp, vertical = 3.dp)
                                    ) {
                                        Text(
                                            text = if (dev.autoShare) "Auto-Share" else "Blocked",
                                            color = if (dev.autoShare) NeonGreen else Color.LightGray,
                                            fontSize = 11.sp,
                                            fontWeight = FontWeight.Medium
                                        )
                                    }
                                    IconButton(
                                        onClick = { viewModel.forgetRememberedDevice(dev.vendorId, dev.productId) },
                                        modifier = Modifier.tvFocusRing(CircleShape)
                                    ) {
                                        Icon(
                                            imageVector = Icons.Default.Delete,
                                            contentDescription = "Forget device",
                                            tint = Color.LightGray,
                                            modifier = Modifier.size(18.dp)
                                        )
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        // TIER 2 (NN/g Progressive Disclosure): Advanced & Secondary Sections
        item(key = "hdr_advanced") {
            Text(
                text = "ADVANCED & DIAGNOSTICS",
                color = com.usbanywhere.theme.TextSecondary,
                fontSize = 11.sp,
                fontWeight = FontWeight.Bold,
                letterSpacing = 1.sp
            )
        }

        // Disclosure 1: Network, Ports & Updates
        item(key = "disc_network") {
            val bindLabel = if (bindAddress.isBlank()) "0.0.0.0" else bindAddress
            SettingsDisclosureRow(
                title = "Network, Ports & Updates",
                summary = "USB/IP :$serverPort · Sunshine :$sunshinePort · Bind $bindLabel · v${BuildConfig.VERSION_NAME}",
                expanded = showNetworkSection,
                onToggle = { showNetworkSection = !showNetworkSection }
            )
        }

        if (showNetworkSection) {
            item(key = "card_network") {
                Card(
                    modifier = Modifier.fillMaxWidth(),
                    shape = RoundedCornerShape(12.dp),
                    colors = CardDefaults.cardColors(containerColor = SurfaceDark),
                    border = androidx.compose.foundation.BorderStroke(1.dp, CardBorder)
                ) {
                    Column(modifier = Modifier.padding(16.dp)) {
                        PortSettingRow(
                            icon = Icons.Default.Lan,
                            iconColor = NeonCyan,
                            title = "USB/IP Server Port",
                            subtitle = "Standard USB/IP listening socket",
                            port = serverPort,
                            defaultPort = com.usbanywhere.data.AppPreferences.DEFAULT_SERVER_PORT,
                            onReset = { viewModel.setServerPort(com.usbanywhere.data.AppPreferences.DEFAULT_SERVER_PORT) }
                        )

                        Spacer(modifier = Modifier.height(10.dp))
                        Box(modifier = Modifier.fillMaxWidth().height(1.dp).background(CardBorder))
                        Spacer(modifier = Modifier.height(10.dp))

                        PortSettingRow(
                            icon = Icons.Default.Router,
                            iconColor = ElectricBlue,
                            title = "Sunshine Handoff Webhook Port",
                            subtitle = "Local HTTP endpoint for Moonlight/Sunshine auto-handoff",
                            port = sunshinePort,
                            defaultPort = com.usbanywhere.data.AppPreferences.DEFAULT_SUNSHINE_PORT,
                            onReset = { viewModel.setSunshinePort(com.usbanywhere.data.AppPreferences.DEFAULT_SUNSHINE_PORT) }
                        )

                        Spacer(modifier = Modifier.height(10.dp))
                        Box(modifier = Modifier.fillMaxWidth().height(1.dp).background(CardBorder))
                        Spacer(modifier = Modifier.height(10.dp))

                        var bindInput by remember(bindAddress) { mutableStateOf(bindAddress) }
                        Text(
                            text = "BIND INTERFACE IP (EMPTY = ALL INTERFACES)",
                            color = com.usbanywhere.theme.TextSecondary,
                            fontSize = 10.sp,
                            fontWeight = FontWeight.Bold
                        )
                        Spacer(modifier = Modifier.height(6.dp))
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(8.dp)
                        ) {
                            androidx.compose.material3.OutlinedTextField(
                                value = bindInput,
                                onValueChange = { bindInput = it },
                                singleLine = true,
                                placeholder = { Text("0.0.0.0 (all interfaces)", fontSize = 12.sp) },
                                modifier = Modifier.weight(1f)
                            )
                            Button(
                                onClick = { viewModel.setBindAddress(bindInput) },
                                colors = ButtonDefaults.buttonColors(containerColor = ElectricBlue, contentColor = Color.White),
                                shape = RoundedCornerShape(8.dp),
                                modifier = Modifier.tvFocusRing(RoundedCornerShape(8.dp), zoom = 1.03f)
                            ) {
                                Text("Save", fontSize = 12.sp, fontWeight = FontWeight.Bold)
                            }
                        }

                        Spacer(modifier = Modifier.height(10.dp))
                        Box(modifier = Modifier.fillMaxWidth().height(1.dp).background(CardBorder))
                        Spacer(modifier = Modifier.height(10.dp))

                        when (val st = updateState) {
                            is UpdateUiState.Idle, is UpdateUiState.UpToDate, is UpdateUiState.Error -> {
                                val label = when (st) {
                                    is UpdateUiState.UpToDate -> "Up to date (v${st.currentVersion}) - Check Again"
                                    is UpdateUiState.Error -> "Update check failed: ${st.message} - Retry"
                                    else -> "Check for Updates (GitHub Releases)"
                                }
                                Button(
                                    onClick = { viewModel.checkForUpdates() },
                                    colors = ButtonDefaults.buttonColors(containerColor = Color(0xFF1E293B), contentColor = Color.White),
                                    shape = RoundedCornerShape(8.dp),
                                    modifier = Modifier.tvFocusRing(RoundedCornerShape(8.dp), zoom = 1.03f)
                                ) {
                                    Text(label, fontSize = 12.sp)
                                }
                            }
                            is UpdateUiState.Checking -> Text("Checking GitHub Releases...", color = NeonCyan, fontSize = 12.sp)
                            is UpdateUiState.Available -> {
                                Row(
                                    modifier = Modifier.fillMaxWidth(),
                                    horizontalArrangement = Arrangement.SpaceBetween,
                                    verticalAlignment = Alignment.CenterVertically
                                ) {
                                    Text("v${st.info.latestVersion} available", color = NeonGreen, fontSize = 12.sp, fontWeight = FontWeight.Bold)
                                    Button(
                                        onClick = { viewModel.downloadAndInstallUpdate(st.info) },
                                        colors = ButtonDefaults.buttonColors(containerColor = NeonGreen, contentColor = Color.Black),
                                        shape = RoundedCornerShape(8.dp),
                                        modifier = Modifier.tvFocusRing(RoundedCornerShape(8.dp), zoom = 1.03f)
                                    ) {
                                        Text("Download & Install", fontSize = 12.sp, fontWeight = FontWeight.Bold)
                                    }
                                }
                            }
                            is UpdateUiState.Downloading -> Text("Downloading & verifying SHA-256: ${st.progress}%", color = NeonCyan, fontSize = 12.sp)
                            is UpdateUiState.ReadyToInstall -> Text("Verified v${st.version}, installer launched.", color = NeonGreen, fontSize = 12.sp)
                        }
                    }
                }
            }
        }

        // Disclosure 2: Display, Audio & Remote Mesh
        item(key = "disc_secondary") {
            SettingsDisclosureRow(
                title = "Display, Audio & Remote Mesh",
                summary = "OLED Dim, Kiosk Mode, HUD Toasts, Haptics, WAN Mesh, UAC2 Audio Bridge",
                expanded = showSecondarySection,
                onToggle = { showSecondarySection = !showSecondarySection }
            )
        }

        if (showSecondarySection) {
            item(key = "card_secondary_toggles") {
                Card(
                    modifier = Modifier.fillMaxWidth(),
                    shape = RoundedCornerShape(12.dp),
                    colors = CardDefaults.cardColors(containerColor = SurfaceDark),
                    border = androidx.compose.foundation.BorderStroke(1.dp, CardBorder)
                ) {
                    Column(modifier = Modifier.padding(16.dp)) {
                        SettingToggleRow(
                            icon = Icons.Default.Tune,
                            iconColor = NeonCyan,
                            title = "OLED Dim Mode",
                            subtitle = "Dims display during long headless sessions",
                            checked = oledDimMode,
                            onCheckedChange = { viewModel.toggleOledDimMode() }
                        )
                        Spacer(modifier = Modifier.height(10.dp))
                        Box(modifier = Modifier.fillMaxWidth().height(1.dp).background(CardBorder))
                        Spacer(modifier = Modifier.height(10.dp))
                        SettingToggleRow(
                            icon = Icons.Default.Tv,
                            iconColor = NeonCyan,
                            title = "Kiosk Mode",
                            subtitle = "Prevents accidental exits on dedicated TV setups",
                            checked = kioskMode,
                            onCheckedChange = { viewModel.toggleKioskMode() }
                        )
                        Spacer(modifier = Modifier.height(10.dp))
                        Box(modifier = Modifier.fillMaxWidth().height(1.dp).background(CardBorder))
                        Spacer(modifier = Modifier.height(10.dp))
                        SettingToggleRow(
                            icon = Icons.Default.Notifications,
                            iconColor = ElectricBlue,
                            title = "Mode Transition HUD Toasts",
                            subtitle = "Alerts when switching between PC streaming and local TV control",
                            checked = notificationsEnabled,
                            onCheckedChange = { viewModel.toggleNotifications() }
                        )
                        Spacer(modifier = Modifier.height(10.dp))
                        Box(modifier = Modifier.fillMaxWidth().height(1.dp).background(CardBorder))
                        Spacer(modifier = Modifier.height(10.dp))
                        SettingToggleRow(
                            icon = Icons.Default.Vibration,
                            iconColor = NeonGreen,
                            title = "Haptic Feedback & Rumble",
                            subtitle = "Triggers controller vibration during hardware tests",
                            checked = hapticFeedbackEnabled,
                            onCheckedChange = { viewModel.toggleHapticFeedback() }
                        )
                    }
                }
            }
            item(key = "card_wan") { WanMeshCard() }
            item(key = "card_audio") { UsbAudioBridgeCard() }
        }

        // Disclosure 3: System Info & Diagnostics
        item(key = "disc_diag") {
            val modeText = if (isRootAvailable) "Root VHCI" else "Userspace (No-Root)"
            val usbfsText = if (isNativeUsbfsAvailable) "Native usbfs active" else "Java fallback"
            SettingsDisclosureRow(
                title = "System Info & Diagnostics",
                summary = "$modeText · $usbfsText · ${logs.size} log entries",
                expanded = showDiagnosticsSection,
                onToggle = { showDiagnosticsSection = !showDiagnosticsSection }
            )
        }

        if (showDiagnosticsSection) {
            item(key = "card_diag") {
                Card(
                    modifier = Modifier.fillMaxWidth(),
                    shape = RoundedCornerShape(12.dp),
                    colors = CardDefaults.cardColors(containerColor = SurfaceDark),
                    border = androidx.compose.foundation.BorderStroke(1.dp, CardBorder)
                ) {
                    Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Row(verticalAlignment = Alignment.CenterVertically) {
                                Icon(
                                    imageVector = Icons.Default.Security,
                                    contentDescription = null,
                                    tint = if (isRootAvailable) NeonGreen else NeonCyan,
                                    modifier = Modifier.size(18.dp)
                                )
                                Spacer(modifier = Modifier.width(8.dp))
                                Text(
                                    text = if (isRootAvailable) "Root Privileges Detected" else "Userspace USB Host API (No-Root)",
                                    color = Color.White,
                                    fontSize = 13.sp,
                                    fontWeight = FontWeight.SemiBold
                                )
                            }
                            Row(horizontalArrangement = Arrangement.spacedBy(6.dp), verticalAlignment = Alignment.CenterVertically) {
                                Button(
                                    onClick = { viewModel.exportDiagnostics() },
                                    colors = ButtonDefaults.buttonColors(containerColor = Color(0xFF1E293B), contentColor = NeonCyan),
                                    shape = RoundedCornerShape(8.dp),
                                    contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp),
                                    modifier = Modifier.height(30.dp).tvFocusRing(RoundedCornerShape(8.dp), zoom = 1.03f)
                                ) {
                                    Icon(imageVector = Icons.Default.Share, contentDescription = null, modifier = Modifier.size(14.dp))
                                    Spacer(modifier = Modifier.width(5.dp))
                                    Text("Export", fontSize = 11.sp, fontWeight = FontWeight.Bold)
                                }
                                IconButton(
                                    onClick = {
                                        val cm = context.getSystemService(Context.CLIPBOARD_SERVICE) as? ClipboardManager
                                        cm?.setPrimaryClip(ClipData.newPlainText("EtherBus Diagnostics", viewModel.buildClipboardDiagnosticText()))
                                        viewModel.addLog("Diagnostics summary copied to clipboard.")
                                    },
                                    modifier = Modifier.tvFocusRing(CircleShape)
                                ) {
                                    Icon(imageVector = Icons.Default.ContentCopy, contentDescription = "Copy", tint = NeonCyan, modifier = Modifier.size(18.dp))
                                }
                                IconButton(onClick = { viewModel.clearLogs() }, modifier = Modifier.tvFocusRing(CircleShape)) {
                                    Icon(imageVector = Icons.Default.Delete, contentDescription = "Clear", tint = Color.Gray, modifier = Modifier.size(18.dp))
                                }
                            }
                        }

                        if (diagnosticExportStatus != null) {
                            Text(text = diagnosticExportStatus!!, color = NeonCyan, fontSize = 11.sp)
                        }

                        Box(
                            modifier = Modifier
                                .fillMaxWidth()
                                .background(Color(0xFF0A0D12), RoundedCornerShape(8.dp))
                                .border(1.dp, CardBorder, RoundedCornerShape(8.dp))
                                .padding(10.dp)
                        ) {
                            Column(verticalArrangement = Arrangement.spacedBy(2.dp)) {
                                logs.take(15).forEach { logLine ->
                                    Text(
                                        text = logLine,
                                        color = if (logLine.contains("Error", true)) Color(0xFFFF5252) else NeonGreen,
                                        fontSize = 11.sp,
                                        fontFamily = FontFamily.Monospace
                                    )
                                }
                            }
                        }
                    }
                }
            }
        }
    }
}

@Composable
private fun SettingsDisclosureRow(
    title: String,
    summary: String,
    expanded: Boolean,
    onToggle: () -> Unit
) {
    androidx.compose.material3.OutlinedButton(
        onClick = onToggle,
        shape = RoundedCornerShape(10.dp),
        contentPadding = PaddingValues(horizontal = 14.dp, vertical = 10.dp),
        modifier = Modifier
            .fillMaxWidth()
            .tvFocusRing(RoundedCornerShape(10.dp), zoom = 1.02f)
    ) {
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically
        ) {
            Column(modifier = Modifier.weight(1f)) {
                Text(text = title, color = Color.White, fontSize = 13.sp, fontWeight = FontWeight.SemiBold)
                Text(text = summary, color = com.usbanywhere.theme.TextSecondary, fontSize = 11.sp)
            }
            Text(
                text = if (expanded) "Hide" else "Show",
                color = NeonCyan,
                fontSize = 12.sp,
                fontWeight = FontWeight.SemiBold
            )
        }
    }
}

@Composable
fun SettingToggleRow(
    icon: androidx.compose.ui.graphics.vector.ImageVector,
    iconColor: Color,
    title: String,
    subtitle: String,
    checked: Boolean,
    badgeText: String? = null,
    onCheckedChange: (Boolean) -> Unit
) {
    Row(
        modifier = Modifier.fillMaxWidth(),
        horizontalArrangement = Arrangement.SpaceBetween,
        verticalAlignment = Alignment.CenterVertically
    ) {
        Row(
            modifier = Modifier.weight(1f),
            verticalAlignment = Alignment.CenterVertically
        ) {
            Icon(
                imageVector = icon,
                contentDescription = null,
                tint = iconColor,
                modifier = Modifier.size(24.dp)
            )
            Spacer(modifier = Modifier.width(14.dp))
            Column(modifier = Modifier.weight(1f)) {
                Text(
                    text = title,
                    color = Color.White,
                    fontSize = 14.sp,
                    fontWeight = FontWeight.Bold
                )
                if (badgeText != null) {
                    Spacer(modifier = Modifier.height(3.dp))
                    Box(
                        modifier = Modifier
                            .background(Color(0xFF1E293B), RoundedCornerShape(4.dp))
                            .border(1.dp, CardBorder, RoundedCornerShape(4.dp))
                            .padding(horizontal = 6.dp, vertical = 2.dp)
                    ) {
                        Text(
                            text = badgeText,
                            color = if (checked) NeonGreen else Color.Gray,
                            fontSize = 9.sp,
                            fontWeight = FontWeight.Bold
                        )
                    }
                }
                Spacer(modifier = Modifier.height(2.dp))
                Text(
                    text = subtitle,
                    color = Color.LightGray,
                    fontSize = 11.sp,
                    lineHeight = 15.sp
                )
            }
        }

        Spacer(modifier = Modifier.width(12.dp))

        TvSwitch(
            checked = checked,
            onCheckedChange = onCheckedChange,
            colors = SwitchDefaults.colors(
                checkedThumbColor = Color.White,
                checkedTrackColor = iconColor
            )
        )
    }
}

@Composable
fun PortSettingRow(
    icon: androidx.compose.ui.graphics.vector.ImageVector,
    iconColor: Color,
    title: String,
    subtitle: String,
    port: Int,
    defaultPort: Int,
    onReset: () -> Unit
) {
    Row(
        modifier = Modifier.fillMaxWidth(),
        horizontalArrangement = Arrangement.SpaceBetween,
        verticalAlignment = Alignment.CenterVertically
    ) {
        Row(
            modifier = Modifier.weight(1f),
            verticalAlignment = Alignment.CenterVertically
        ) {
            Icon(
                imageVector = icon,
                contentDescription = null,
                tint = iconColor,
                modifier = Modifier.size(24.dp)
            )
            Spacer(modifier = Modifier.width(14.dp))
            Column {
                Text(
                    text = title,
                    color = Color.White,
                    fontSize = 14.sp,
                    fontWeight = FontWeight.Bold
                )
                Spacer(modifier = Modifier.height(2.dp))
                Text(
                    text = subtitle,
                    color = Color.LightGray,
                    fontSize = 11.sp,
                    lineHeight = 15.sp
                )
            }
        }

        Spacer(modifier = Modifier.width(12.dp))

        Row(verticalAlignment = Alignment.CenterVertically) {
            Box(
                modifier = Modifier
                    .background(Color(0xFF0F172A), RoundedCornerShape(8.dp))
                    .border(1.dp, CardBorder, RoundedCornerShape(8.dp))
                    .padding(horizontal = 10.dp, vertical = 6.dp)
            ) {
                Text(
                    text = ":$port",
                    color = NeonCyan,
                    fontSize = 13.sp,
                    fontWeight = FontWeight.Bold,
                    fontFamily = FontFamily.Monospace
                )
            }
            if (port != defaultPort) {
                Spacer(modifier = Modifier.width(6.dp))
                IconButton(onClick = onReset, modifier = Modifier.size(28.dp).tvFocusRing(CircleShape)) {
                    Icon(
                        imageVector = Icons.Default.Refresh,
                        contentDescription = "Reset port",
                        tint = Color.Gray,
                        modifier = Modifier.size(16.dp)
                    )
                }
            }
        }
    }
}

@Composable
fun WanMeshCard() {
    val netInfo by WanInterfaceDetector.networkInfo.collectAsStateWithLifecycle()
    var showQr by remember { mutableStateOf(false) }
    var pairingCode by remember { mutableStateOf(com.usbanywhere.security.PairingCodeManager.createCode()) }

    val host = netInfo.meshIp ?: "127.0.0.1"
    val token = remember(host, pairingCode) {
        WanPairingToken.PairingData(
            host = host,
            port = 3240,
            serverName = "EtherBus-Android",
            isTlsEnabled = true,
            tlsPort = 3243,
            pairingCode = pairingCode,
            tlsFingerprint = ""
        ).toUa2Token()
    }

    Card(
        modifier = Modifier.fillMaxWidth(),
        shape = RoundedCornerShape(16.dp),
        colors = CardDefaults.cardColors(containerColor = SurfaceDark),
        border = androidx.compose.foundation.BorderStroke(1.dp, CardBorder)
    ) {
        Column(modifier = Modifier.padding(18.dp)) {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Icon(
                        imageVector = Icons.Default.VpnLock,
                        contentDescription = null,
                        tint = if (netInfo.isVpnActive) NeonGreen else ElectricBlue,
                        modifier = Modifier.size(22.dp)
                    )
                    Spacer(modifier = Modifier.width(10.dp))
                    Column {
                        Text(
                            text = "WAN MESH & TAILSCALE ZERO-CONFIG",
                            color = Color.White,
                            fontSize = 13.sp,
                            fontWeight = FontWeight.Bold,
                            letterSpacing = 0.5.sp
                        )
                        Text(
                            text = netInfo.networkTypeDesc,
                            color = if (netInfo.isVpnActive) NeonGreen else Color.Gray,
                            fontSize = 11.sp,
                            fontWeight = FontWeight.SemiBold
                        )
                    }
                }

                IconButton(onClick = { WanInterfaceDetector.refresh() }, modifier = Modifier.tvFocusRing(CircleShape)) {
                    Icon(imageVector = Icons.Default.Refresh, contentDescription = "Refresh", tint = Color.Gray, modifier = Modifier.size(18.dp))
                }
            }

            Spacer(modifier = Modifier.height(12.dp))
            Text(
                text = "Play remotely from outside your home over Tailscale (100.x.y.z) or WireGuard without port forwarding.",
                color = Color.LightGray,
                fontSize = 11.sp
            )

            Spacer(modifier = Modifier.height(14.dp))

            // Token Box
            Column(
                modifier = Modifier
                    .fillMaxWidth()
                    .background(Color(0xFF0D1117), RoundedCornerShape(8.dp))
                    .padding(10.dp)
            ) {
                Text(text = "PAIRING CODE: ${pairingCode.chunked(3).joinToString(" ")}  •  UA2 TOKEN:", color = NeonGreen, fontSize = 10.sp, fontWeight = FontWeight.Bold)
                Spacer(modifier = Modifier.height(2.dp))
                Text(
                    text = token,
                    color = NeonCyan,
                    fontSize = 11.sp,
                    fontFamily = FontFamily.Monospace,
                    maxLines = 1
                )
            }

            Spacer(modifier = Modifier.height(10.dp))

            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                Button(
                    onClick = { showQr = !showQr },
                    colors = ButtonDefaults.buttonColors(containerColor = Color(0xFF1E293B)),
                    shape = RoundedCornerShape(8.dp),
                    modifier = Modifier.tvFocusRing(RoundedCornerShape(8.dp))
                ) {
                    Icon(imageVector = Icons.Default.QrCode2, contentDescription = null, modifier = Modifier.size(16.dp))
                    Spacer(modifier = Modifier.width(6.dp))
                    Text(text = if (showQr) "Hide QR Code" else "Show QR Code", fontSize = 11.sp)
                }
                Button(
                    onClick = { pairingCode = com.usbanywhere.security.PairingCodeManager.createCode() },
                    colors = ButtonDefaults.buttonColors(containerColor = Color(0xFF1E293B)),
                    shape = RoundedCornerShape(8.dp),
                    modifier = Modifier.tvFocusRing(RoundedCornerShape(8.dp))
                ) {
                    Icon(imageVector = Icons.Default.Refresh, contentDescription = null, modifier = Modifier.size(16.dp))
                    Spacer(modifier = Modifier.width(6.dp))
                    Text(text = "New 6-Digit Code", fontSize = 11.sp)
                }
            }

            if (showQr) {
                Spacer(modifier = Modifier.height(14.dp))
                Box(
                    modifier = Modifier.fillMaxWidth(),
                    contentAlignment = Alignment.Center
                ) {
                    CyberQrMatrixView(data = token)
                }
            }
        }
    }
}

@Composable
fun UsbAudioBridgeCard() {
    val isEnabled by UsbAudioBridge.isEnabled.collectAsStateWithLifecycle()
    val latency by UsbAudioBridge.latencyProfile.collectAsStateWithLifecycle()
    val stats by UsbAudioBridge.stats.collectAsStateWithLifecycle()

    Card(
        modifier = Modifier.fillMaxWidth(),
        shape = RoundedCornerShape(16.dp),
        colors = CardDefaults.cardColors(containerColor = SurfaceDark),
        border = androidx.compose.foundation.BorderStroke(1.dp, CardBorder)
    ) {
        Column(modifier = Modifier.padding(18.dp)) {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Icon(
                        imageVector = Icons.Default.Headset,
                        contentDescription = null,
                        tint = if (isEnabled) NeonGreen else Color.Gray,
                        modifier = Modifier.size(22.dp)
                    )
                    Spacer(modifier = Modifier.width(10.dp))
                    Column {
                        Text(
                            text = "UAC2 USB AUDIO & MIC BRIDGE",
                            color = Color.White,
                            fontSize = 13.sp,
                            fontWeight = FontWeight.Bold,
                            letterSpacing = 0.5.sp
                        )
                        Text(
                            text = if (isEnabled) "48 kHz • 16-bit PCM Stereo / Voice Chat" else "Audio Bridge Disabled",
                            color = if (isEnabled) NeonGreen else Color.Gray,
                            fontSize = 11.sp
                        )
                    }
                }

                TvSwitch(
                    checked = isEnabled,
                    onCheckedChange = { UsbAudioBridge.setEnabled(it) },
                    colors = SwitchDefaults.colors(checkedThumbColor = Color.Black, checkedTrackColor = NeonGreen)
                )
            }

            if (isEnabled) {
                Spacer(modifier = Modifier.height(14.dp))
                Text(text = "JITTER BUFFER LATENCY TARGET:", color = Color.Gray, fontSize = 10.sp, fontWeight = FontWeight.Bold)
                Spacer(modifier = Modifier.height(6.dp))
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    UsbAudioBridge.AudioBufferLatency.values().forEach { profile ->
                        FilterChip(
                            selected = latency == profile,
                            onClick = { UsbAudioBridge.setLatencyProfile(profile) },
                            modifier = Modifier.tvFocusRing(RoundedCornerShape(8.dp)),
                            label = { Text(text = "${profile.ms}ms", fontSize = 11.sp, fontWeight = FontWeight.Bold) },
                            colors = FilterChipDefaults.filterChipColors(
                                selectedContainerColor = ElectricBlue,
                                selectedLabelColor = Color.Black
                            )
                        )
                    }
                }
            }
        }
    }
}

@Composable
fun CyberQrMatrixView(data: String) {
    var matrix by remember(data) { mutableStateOf<Array<BooleanArray>?>(null) }
    LaunchedEffect(data) {
        matrix = kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.Default) {
            CyberQrGenerator.generateMatrix(data)
        }
    }
    val resolved = matrix ?: return
    val size = CyberQrGenerator.MATRIX_SIZE

    androidx.compose.foundation.Canvas(
        modifier = Modifier
            .size(150.dp)
            .background(Color.White, RoundedCornerShape(8.dp))
            .padding(10.dp)
    ) {
        val cellSize = this.size.width / size
        for (r in 0 until size) {
            for (c in 0 until size) {
                if (resolved[r][c]) {
                    drawRect(
                        color = Color.Black,
                        topLeft = androidx.compose.ui.geometry.Offset(c * cellSize, r * cellSize),
                        size = androidx.compose.ui.geometry.Size(cellSize, cellSize)
                    )
                }
            }
        }
    }
}
