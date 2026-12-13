package com.usbanywhere.ui.settings

import android.app.Activity
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.view.WindowManager
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.ContentCopy
import androidx.compose.material.icons.filled.Delete
import androidx.compose.material.icons.filled.Lan
import androidx.compose.material.icons.filled.PowerSettingsNew
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material.icons.filled.Security
import androidx.compose.material.icons.filled.Share
import androidx.compose.material.icons.filled.Shield
import androidx.compose.material.icons.filled.Tune
import androidx.compose.material.icons.filled.Usb
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.SwitchDefaults
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.usbanywhere.BuildConfig
import com.usbanywhere.theme.CardBorder
import com.usbanywhere.theme.DeepDarkBg
import com.usbanywhere.theme.ElectricBlue
import com.usbanywhere.theme.NeonCyan
import com.usbanywhere.theme.NeonGreen
import com.usbanywhere.theme.SurfaceDark
import com.usbanywhere.ui.components.TvSwitch
import com.usbanywhere.ui.components.tvFocusRing

@Composable
fun SettingsTab(viewModel: SettingsViewModel) {
    val keepAwake by viewModel.isKeepAwakeEnabled.collectAsStateWithLifecycle()
    val oledDimMode by viewModel.isOledDimModeEnabled.collectAsStateWithLifecycle()
    val autostartOnUsb by viewModel.isAutostartOnUsbEnabled.collectAsStateWithLifecycle()
    val autostartOnBoot by viewModel.isAutostartOnBootEnabled.collectAsStateWithLifecycle()
    val serverPort by viewModel.serverPort.collectAsStateWithLifecycle()
    val isRootAvailable by viewModel.isRootAvailable.collectAsStateWithLifecycle()
    val bindAddress by viewModel.bindAddress.collectAsStateWithLifecycle()
    val updateState by viewModel.updateState.collectAsStateWithLifecycle()
    val logs by viewModel.logs.collectAsStateWithLifecycle()
    val diagnosticExportStatus by viewModel.diagnosticExportStatus.collectAsStateWithLifecycle()
    val rememberedDevices by viewModel.rememberedDevices.collectAsStateWithLifecycle()
    val isNativeUsbfsAvailable by viewModel.isNativeUsbfsAvailable.collectAsStateWithLifecycle()
    val context = LocalContext.current
    val notificationPermissionLauncher =
        rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) {}
    val installPermissionLauncher =
        rememberLauncherForActivityResult(ActivityResultContracts.StartActivityForResult()) {
            val pending = viewModel.updateState.value as? UpdateUiState.InstallPermissionRequired
            if (pending != null) viewModel.launchVerifiedUpdate(pending.version, pending.apk)
        }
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
        lp.screenBrightness =
            com.usbanywhere.MainActivity.computeScreenBrightness(
                keepAwake = keepAwake,
                oledDimMode = oledDimMode,
                temporarilyAwake = false,
            )
        win.attributes = lp
    }

    var showNetworkSection by remember { mutableStateOf(false) }
    var showSecondarySection by remember { mutableStateOf(false) }
    var showDiagnosticsSection by remember { mutableStateOf(false) }

    LazyColumn(
        modifier =
            Modifier.fillMaxSize()
                .background(DeepDarkBg)
                .padding(horizontal = 20.dp, vertical = 12.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        item(key = "hdr_pairing") {
            Text(
                text = "CONTROL PAIRING",
                color = com.usbanywhere.theme.TextSecondary,
                fontSize = 11.sp,
                fontWeight = FontWeight.Bold,
                letterSpacing = 1.sp,
            )
        }
        item(key = "pairing") {
            PairingSettingsCard()
        }
        // TIER 1: Essential Server & Startup Controls
        item(key = "hdr_core") {
            Text(
                text = "SERVER & STARTUP",
                color = com.usbanywhere.theme.TextSecondary,
                fontSize = 11.sp,
                fontWeight = FontWeight.Bold,
                letterSpacing = 1.sp,
            )
        }

        item(key = "card_core") {
            Card(
                modifier = Modifier.fillMaxWidth(),
                shape = RoundedCornerShape(12.dp),
                colors = CardDefaults.cardColors(containerColor = SurfaceDark),
                border = androidx.compose.foundation.BorderStroke(1.dp, CardBorder),
            ) {
                Column(modifier = Modifier.padding(horizontal = 16.dp, vertical = 12.dp)) {
                    SettingToggleRow(
                        icon = Icons.Default.Tune,
                        iconColor = NeonCyan,
                        title = "Keep Screen Awake",
                        subtitle = "Keep the display on while EtherBus is visible",
                        checked = keepAwake,
                        onCheckedChange = { viewModel.toggleKeepAwake() },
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
                        onCheckedChange = { viewModel.toggleAutostartOnBoot() },
                    )

                    Spacer(modifier = Modifier.height(10.dp))
                    Box(modifier = Modifier.fillMaxWidth().height(1.dp).background(CardBorder))
                    Spacer(modifier = Modifier.height(10.dp))

                    SettingToggleRow(
                        icon = Icons.Default.Usb,
                        iconColor = NeonCyan,
                        title = "USB Attach Startup",
                        subtitle =
                            "Android 12+: tap a notification to start; older versions start automatically",
                        checked = autostartOnUsb,
                        onCheckedChange = {
                            viewModel.toggleAutostartOnUsb()
                            if (
                                !autostartOnUsb &&
                                    android.os.Build.VERSION.SDK_INT >=
                                        android.os.Build.VERSION_CODES.TIRAMISU
                            ) {
                                notificationPermissionLauncher.launch(
                                    android.Manifest.permission.POST_NOTIFICATIONS,
                                )
                            }
                        },
                    )

                    Spacer(modifier = Modifier.height(10.dp))
                    Box(modifier = Modifier.fillMaxWidth().height(1.dp).background(CardBorder))
                    Spacer(modifier = Modifier.height(10.dp))

                    val pm =
                        remember(context) {
                            context.getSystemService(Context.POWER_SERVICE)
                                as? android.os.PowerManager
                        }
                    var isIgnoringBattery by remember {
                        mutableStateOf(
                            pm?.isIgnoringBatteryOptimizations(context.packageName) == true,
                        )
                    }
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Row(
                            modifier = Modifier.weight(1f),
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Icon(
                                imageVector = Icons.Default.Shield,
                                contentDescription = null,
                                tint = NeonGreen,
                                modifier = Modifier.size(22.dp),
                            )
                            Spacer(modifier = Modifier.width(12.dp))
                            Column {
                                Text(
                                    "Unrestricted Background",
                                    color = Color.White,
                                    fontSize = 14.sp,
                                    fontWeight = FontWeight.SemiBold,
                                )
                                Text(
                                    text =
                                        if (isIgnoringBattery) "Exempt from Android Doze throttling"
                                        else "Allow background sockets during sleep",
                                    color = com.usbanywhere.theme.TextSecondary,
                                    fontSize = 11.sp,
                                )
                            }
                        }
                        if (isIgnoringBattery) {
                            Text(
                                "Active",
                                color = NeonGreen,
                                fontSize = 12.sp,
                                fontWeight = FontWeight.SemiBold,
                            )
                        } else {
                            Button(
                                onClick = {
                                    try {
                                        val intent =
                                            android.content.Intent(
                                                android.provider.Settings
                                                    .ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS,
                                                android.net.Uri.parse(
                                                    "package:${context.packageName}",
                                                ),
                                            )
                                        context.startActivity(intent)
                                        isIgnoringBattery =
                                            pm?.isIgnoringBatteryOptimizations(
                                                context.packageName,
                                            ) == true
                                    } catch (_: Exception) {}
                                },
                                colors =
                                    ButtonDefaults.buttonColors(
                                        containerColor = ElectricBlue,
                                        contentColor = Color.White,
                                    ),
                                shape = RoundedCornerShape(8.dp),
                                modifier =
                                    Modifier.tvFocusRing(RoundedCornerShape(8.dp), zoom = 1.03f),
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
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Text(
                    text = "REMEMBERED USB DEVICES (${rememberedDevices.size})",
                    color = com.usbanywhere.theme.TextSecondary,
                    fontSize = 11.sp,
                    fontWeight = FontWeight.Bold,
                    letterSpacing = 1.sp,
                )
                if (rememberedDevices.isNotEmpty()) {
                    Button(
                        onClick = { viewModel.clearRememberedDevices() },
                        colors =
                            ButtonDefaults.buttonColors(
                                containerColor = Color(0xFF1E293B),
                                contentColor = Color.White,
                            ),
                        shape = RoundedCornerShape(8.dp),
                        contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp),
                        modifier =
                            Modifier.height(28.dp)
                                .tvFocusRing(RoundedCornerShape(8.dp), zoom = 1.03f),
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
                border = androidx.compose.foundation.BorderStroke(1.dp, CardBorder),
            ) {
                Column(
                    modifier = Modifier.padding(14.dp),
                    verticalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    if (rememberedDevices.isEmpty()) {
                        Text(
                            text =
                                "Share preferences are remembered for peripherals. Storage requires local approval on each connection.",
                            color = com.usbanywhere.theme.TextSecondary,
                            fontSize = 12.sp,
                        )
                    } else {
                        rememberedDevices.forEach { dev ->
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.SpaceBetween,
                                verticalAlignment = Alignment.CenterVertically,
                            ) {
                                Column(modifier = Modifier.weight(1f)) {
                                    Text(
                                        text = dev.displayName,
                                        color = Color.White,
                                        fontSize = 13.sp,
                                        fontWeight = FontWeight.SemiBold,
                                    )
                                    val serialSuffix =
                                        if (dev.serial.isNotEmpty()) " · SN: ${dev.serial}" else ""
                                    Text(
                                        text =
                                            "%04X:%04X%s"
                                                .format(dev.vendorId, dev.productId, serialSuffix),
                                        color = com.usbanywhere.theme.TextSecondary,
                                        fontSize = 11.sp,
                                        fontFamily = FontFamily.Monospace,
                                    )
                                }
                                Row(verticalAlignment = Alignment.CenterVertically) {
                                    Box(
                                        modifier =
                                            Modifier.background(
                                                    if (dev.autoShare) NeonGreen.copy(alpha = 0.16f)
                                                    else Color(0xFF334155),
                                                    RoundedCornerShape(6.dp),
                                                )
                                                .padding(horizontal = 8.dp, vertical = 3.dp),
                                    ) {
                                        Text(
                                            text = if (dev.autoShare) "Auto-Share" else "Blocked",
                                            color =
                                                if (dev.autoShare) NeonGreen else Color.LightGray,
                                            fontSize = 11.sp,
                                            fontWeight = FontWeight.Medium,
                                        )
                                    }
                                    IconButton(
                                        onClick = {
                                            viewModel.forgetRememberedDevice(
                                                dev.vendorId,
                                                dev.productId,
                                            )
                                        },
                                        modifier = Modifier.tvFocusRing(CircleShape),
                                    ) {
                                        Icon(
                                            imageVector = Icons.Default.Delete,
                                            contentDescription = "Forget device",
                                            tint = Color.LightGray,
                                            modifier = Modifier.size(18.dp),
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
                letterSpacing = 1.sp,
            )
        }

        // Disclosure 1: Network, Ports & Updates
        item(key = "disc_network") {
            val bindLabel = if (bindAddress.isBlank()) "0.0.0.0" else bindAddress
            SettingsDisclosureRow(
                title = "Network, Ports & Updates",
                summary = "USB/IP :$serverPort · Bind $bindLabel · v${BuildConfig.VERSION_NAME}",
                expanded = showNetworkSection,
                onToggle = { showNetworkSection = !showNetworkSection },
            )
        }

        if (showNetworkSection) {
            item(key = "card_network") {
                Card(
                    modifier = Modifier.fillMaxWidth(),
                    shape = RoundedCornerShape(12.dp),
                    colors = CardDefaults.cardColors(containerColor = SurfaceDark),
                    border = androidx.compose.foundation.BorderStroke(1.dp, CardBorder),
                ) {
                    Column(modifier = Modifier.padding(16.dp)) {
                        PortSettingRow(
                            icon = Icons.Default.Lan,
                            iconColor = NeonCyan,
                            title = "USB/IP Server Port",
                            subtitle = "Standard USB/IP listening socket",
                            port = serverPort,
                            defaultPort = com.usbanywhere.data.AppPreferences.DEFAULT_SERVER_PORT,
                            onReset = {
                                viewModel.setServerPort(
                                    com.usbanywhere.data.AppPreferences.DEFAULT_SERVER_PORT,
                                )
                            },
                        )

                        Spacer(modifier = Modifier.height(10.dp))
                        Box(modifier = Modifier.fillMaxWidth().height(1.dp).background(CardBorder))
                        Spacer(modifier = Modifier.height(10.dp))

                        var bindInput by remember(bindAddress) { mutableStateOf(bindAddress) }
                        Text(
                            text = "BIND INTERFACE IP (EMPTY = ALL INTERFACES)",
                            color = com.usbanywhere.theme.TextSecondary,
                            fontSize = 10.sp,
                            fontWeight = FontWeight.Bold,
                        )
                        Spacer(modifier = Modifier.height(6.dp))
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                        ) {
                            androidx.compose.material3.OutlinedTextField(
                                value = bindInput,
                                onValueChange = { bindInput = it },
                                singleLine = true,
                                placeholder = {
                                    Text("0.0.0.0 (all interfaces)", fontSize = 12.sp)
                                },
                                modifier = Modifier.weight(1f),
                            )
                            Button(
                                onClick = { viewModel.setBindAddress(bindInput) },
                                colors =
                                    ButtonDefaults.buttonColors(
                                        containerColor = ElectricBlue,
                                        contentColor = Color.White,
                                    ),
                                shape = RoundedCornerShape(8.dp),
                                modifier =
                                    Modifier.tvFocusRing(RoundedCornerShape(8.dp), zoom = 1.03f),
                            ) {
                                Text("Save", fontSize = 12.sp, fontWeight = FontWeight.Bold)
                            }
                        }

                        Spacer(modifier = Modifier.height(10.dp))
                        Box(modifier = Modifier.fillMaxWidth().height(1.dp).background(CardBorder))
                        Spacer(modifier = Modifier.height(10.dp))

                        when (val st = updateState) {
                            is UpdateUiState.Idle,
                            is UpdateUiState.UpToDate,
                            is UpdateUiState.Error -> {
                                val label =
                                    when (st) {
                                        is UpdateUiState.UpToDate ->
                                            "Up to date (v${st.currentVersion}) - Check Again"
                                        is UpdateUiState.Error ->
                                            "Update check failed: ${st.message} - Retry"
                                        else -> "Check for Updates (GitHub Releases)"
                                    }
                                Button(
                                    onClick = { viewModel.checkForUpdates() },
                                    colors =
                                        ButtonDefaults.buttonColors(
                                            containerColor = Color(0xFF1E293B),
                                            contentColor = Color.White,
                                        ),
                                    shape = RoundedCornerShape(8.dp),
                                    modifier =
                                        Modifier.tvFocusRing(
                                            RoundedCornerShape(8.dp),
                                            zoom = 1.03f,
                                        ),
                                ) {
                                    Text(label, fontSize = 12.sp)
                                }
                            }
                            is UpdateUiState.Checking ->
                                Text(
                                    "Checking GitHub Releases...",
                                    color = NeonCyan,
                                    fontSize = 12.sp,
                                )
                            is UpdateUiState.Available -> {
                                Row(
                                    modifier = Modifier.fillMaxWidth(),
                                    horizontalArrangement = Arrangement.SpaceBetween,
                                    verticalAlignment = Alignment.CenterVertically,
                                ) {
                                    Text(
                                        "v${st.info.latestVersion} available",
                                        color = NeonGreen,
                                        fontSize = 12.sp,
                                        fontWeight = FontWeight.Bold,
                                    )
                                    Button(
                                        onClick = { viewModel.downloadAndInstallUpdate(st.info) },
                                        colors =
                                            ButtonDefaults.buttonColors(
                                                containerColor = NeonGreen,
                                                contentColor = Color.Black,
                                            ),
                                        shape = RoundedCornerShape(8.dp),
                                        modifier =
                                            Modifier.tvFocusRing(
                                                RoundedCornerShape(8.dp),
                                                zoom = 1.03f,
                                            ),
                                    ) {
                                        Text(
                                            "Download & Install",
                                            fontSize = 12.sp,
                                            fontWeight = FontWeight.Bold,
                                        )
                                    }
                                }
                            }
                            is UpdateUiState.Downloading ->
                                Text(
                                    "Downloading & verifying SHA-256: ${st.progress}%",
                                    color = NeonCyan,
                                    fontSize = 12.sp,
                                )
                            is UpdateUiState.ReadyToInstall ->
                                Text(
                                    "Verified v${st.version}, installer launched.",
                                    color = NeonGreen,
                                    fontSize = 12.sp,
                                )
                            is UpdateUiState.InstallPermissionRequired -> {
                                Text(
                                    "Allow updates from EtherBus in Android settings to install v${st.version}.",
                                    color = NeonCyan,
                                    fontSize = 12.sp,
                                )
                                Button(
                                    onClick = {
                                        try {
                                            installPermissionLauncher.launch(
                                                android.content.Intent(
                                                    android.provider.Settings
                                                        .ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                                                    android.net.Uri.parse(
                                                        "package:${context.packageName}",
                                                    ),
                                                ),
                                            )
                                        } catch (e: Exception) {
                                            viewModel.reportUpdateError(
                                                e.message
                                                    ?: "Android installation settings are unavailable.",
                                            )
                                        }
                                    },
                                    modifier = Modifier.tvFocusRing(RoundedCornerShape(8.dp)),
                                ) {
                                    Text("Open installation settings")
                                }
                            }
                        }
                    }
                }
            }
        }

        item(key = "disc_secondary") {
            SettingsDisclosureRow(
                title = "Display",
                summary = "OLED dimming while the screen is kept awake",
                expanded = showSecondarySection,
                onToggle = { showSecondarySection = !showSecondarySection },
            )
        }

        if (showSecondarySection) {
            item(key = "card_secondary_toggles") {
                Card(
                    modifier = Modifier.fillMaxWidth(),
                    shape = RoundedCornerShape(12.dp),
                    colors = CardDefaults.cardColors(containerColor = SurfaceDark),
                    border = androidx.compose.foundation.BorderStroke(1.dp, CardBorder),
                ) {
                    Column(modifier = Modifier.padding(16.dp)) {
                        SettingToggleRow(
                            icon = Icons.Default.Tune,
                            iconColor = NeonCyan,
                            title = "OLED Dim Mode",
                            subtitle = "Dims display during long headless sessions",
                            checked = oledDimMode,
                            onCheckedChange = { viewModel.toggleOledDimMode() },
                        )
                    }
                }
            }
        }

        // Disclosure 3: System Info & Diagnostics
        item(key = "disc_diag") {
            val modeText = "Android USB Host API"
            val usbfsText = if (isNativeUsbfsAvailable) "Native usbfs active" else "Java fallback"
            SettingsDisclosureRow(
                title = "System Info & Diagnostics",
                summary = "$modeText · $usbfsText · ${logs.size} log entries",
                expanded = showDiagnosticsSection,
                onToggle = { showDiagnosticsSection = !showDiagnosticsSection },
            )
        }

        if (showDiagnosticsSection) {
            item(key = "card_diag") {
                Card(
                    modifier = Modifier.fillMaxWidth(),
                    shape = RoundedCornerShape(12.dp),
                    colors = CardDefaults.cardColors(containerColor = SurfaceDark),
                    border = androidx.compose.foundation.BorderStroke(1.dp, CardBorder),
                ) {
                    Column(
                        modifier = Modifier.padding(16.dp),
                        verticalArrangement = Arrangement.spacedBy(10.dp),
                    ) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Row(verticalAlignment = Alignment.CenterVertically) {
                                Icon(
                                    imageVector = Icons.Default.Security,
                                    contentDescription = null,
                                    tint = if (isRootAvailable) NeonGreen else NeonCyan,
                                    modifier = Modifier.size(18.dp),
                                )
                                Spacer(modifier = Modifier.width(8.dp))
                                Text(
                                    text =
                                        if (isRootAvailable)
                                            "su binary detected; USB Host API in use"
                                        else "Android USB Host API",
                                    color = Color.White,
                                    fontSize = 13.sp,
                                    fontWeight = FontWeight.SemiBold,
                                )
                            }
                            Row(
                                horizontalArrangement = Arrangement.spacedBy(6.dp),
                                verticalAlignment = Alignment.CenterVertically,
                            ) {
                                Button(
                                    onClick = { viewModel.exportDiagnostics() },
                                    colors =
                                        ButtonDefaults.buttonColors(
                                            containerColor = Color(0xFF1E293B),
                                            contentColor = NeonCyan,
                                        ),
                                    shape = RoundedCornerShape(8.dp),
                                    contentPadding =
                                        PaddingValues(horizontal = 10.dp, vertical = 4.dp),
                                    modifier =
                                        Modifier.height(30.dp)
                                            .tvFocusRing(RoundedCornerShape(8.dp), zoom = 1.03f),
                                ) {
                                    Icon(
                                        imageVector = Icons.Default.Share,
                                        contentDescription = null,
                                        modifier = Modifier.size(14.dp),
                                    )
                                    Spacer(modifier = Modifier.width(5.dp))
                                    Text("Export", fontSize = 11.sp, fontWeight = FontWeight.Bold)
                                }
                                IconButton(
                                    onClick = {
                                        val cm =
                                            context.getSystemService(Context.CLIPBOARD_SERVICE)
                                                as? ClipboardManager
                                        cm?.setPrimaryClip(
                                            ClipData.newPlainText(
                                                "EtherBus Diagnostics",
                                                viewModel.buildClipboardDiagnosticText(),
                                            ),
                                        )
                                        viewModel.addLog("Diagnostics summary copied to clipboard.")
                                    },
                                    modifier = Modifier.tvFocusRing(CircleShape),
                                ) {
                                    Icon(
                                        imageVector = Icons.Default.ContentCopy,
                                        contentDescription = "Copy",
                                        tint = NeonCyan,
                                        modifier = Modifier.size(18.dp),
                                    )
                                }
                                IconButton(
                                    onClick = { viewModel.clearLogs() },
                                    modifier = Modifier.tvFocusRing(CircleShape),
                                ) {
                                    Icon(
                                        imageVector = Icons.Default.Delete,
                                        contentDescription = "Clear",
                                        tint = Color.Gray,
                                        modifier = Modifier.size(18.dp),
                                    )
                                }
                            }
                        }

                        if (diagnosticExportStatus != null) {
                            Text(
                                text = diagnosticExportStatus!!,
                                color = NeonCyan,
                                fontSize = 11.sp,
                            )
                        }

                        Box(
                            modifier =
                                Modifier.fillMaxWidth()
                                    .background(Color(0xFF0A0D12), RoundedCornerShape(8.dp))
                                    .border(1.dp, CardBorder, RoundedCornerShape(8.dp))
                                    .padding(10.dp),
                        ) {
                            Column(verticalArrangement = Arrangement.spacedBy(2.dp)) {
                                logs.take(15).forEach { logLine ->
                                    Text(
                                        text = logLine,
                                        color =
                                            if (logLine.contains("Error", true)) Color(0xFFFF5252)
                                            else NeonGreen,
                                        fontSize = 11.sp,
                                        fontFamily = FontFamily.Monospace,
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
    onToggle: () -> Unit,
) {
    androidx.compose.material3.OutlinedButton(
        onClick = onToggle,
        shape = RoundedCornerShape(10.dp),
        contentPadding = PaddingValues(horizontal = 14.dp, vertical = 10.dp),
        modifier = Modifier.fillMaxWidth().tvFocusRing(RoundedCornerShape(10.dp), zoom = 1.02f),
    ) {
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Column(modifier = Modifier.weight(1f)) {
                Text(
                    text = title,
                    color = Color.White,
                    fontSize = 13.sp,
                    fontWeight = FontWeight.SemiBold,
                )
                Text(text = summary, color = com.usbanywhere.theme.TextSecondary, fontSize = 11.sp)
            }
            Text(
                text = if (expanded) "Hide" else "Show",
                color = NeonCyan,
                fontSize = 12.sp,
                fontWeight = FontWeight.SemiBold,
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
    onCheckedChange: (Boolean) -> Unit,
) {
    Row(
        modifier = Modifier.fillMaxWidth(),
        horizontalArrangement = Arrangement.SpaceBetween,
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Row(
            modifier = Modifier.weight(1f),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Icon(
                imageVector = icon,
                contentDescription = null,
                tint = iconColor,
                modifier = Modifier.size(24.dp),
            )
            Spacer(modifier = Modifier.width(14.dp))
            Column(modifier = Modifier.weight(1f)) {
                Text(
                    text = title,
                    color = Color.White,
                    fontSize = 14.sp,
                    fontWeight = FontWeight.Bold,
                )
                if (badgeText != null) {
                    Spacer(modifier = Modifier.height(3.dp))
                    Box(
                        modifier =
                            Modifier.background(Color(0xFF1E293B), RoundedCornerShape(4.dp))
                                .border(1.dp, CardBorder, RoundedCornerShape(4.dp))
                                .padding(horizontal = 6.dp, vertical = 2.dp),
                    ) {
                        Text(
                            text = badgeText,
                            color = if (checked) NeonGreen else Color.Gray,
                            fontSize = 9.sp,
                            fontWeight = FontWeight.Bold,
                        )
                    }
                }
                Spacer(modifier = Modifier.height(2.dp))
                Text(
                    text = subtitle,
                    color = Color.LightGray,
                    fontSize = 11.sp,
                    lineHeight = 15.sp,
                )
            }
        }

        Spacer(modifier = Modifier.width(12.dp))

        TvSwitch(
            checked = checked,
            onCheckedChange = onCheckedChange,
            colors =
                SwitchDefaults.colors(
                    checkedThumbColor = Color.White,
                    checkedTrackColor = iconColor,
                ),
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
    onReset: () -> Unit,
) {
    Row(
        modifier = Modifier.fillMaxWidth(),
        horizontalArrangement = Arrangement.SpaceBetween,
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Row(
            modifier = Modifier.weight(1f),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Icon(
                imageVector = icon,
                contentDescription = null,
                tint = iconColor,
                modifier = Modifier.size(24.dp),
            )
            Spacer(modifier = Modifier.width(14.dp))
            Column {
                Text(
                    text = title,
                    color = Color.White,
                    fontSize = 14.sp,
                    fontWeight = FontWeight.Bold,
                )
                Spacer(modifier = Modifier.height(2.dp))
                Text(
                    text = subtitle,
                    color = Color.LightGray,
                    fontSize = 11.sp,
                    lineHeight = 15.sp,
                )
            }
        }

        Spacer(modifier = Modifier.width(12.dp))

        Row(verticalAlignment = Alignment.CenterVertically) {
            Box(
                modifier =
                    Modifier.background(Color(0xFF0F172A), RoundedCornerShape(8.dp))
                        .border(1.dp, CardBorder, RoundedCornerShape(8.dp))
                        .padding(horizontal = 10.dp, vertical = 6.dp),
            ) {
                Text(
                    text = ":$port",
                    color = NeonCyan,
                    fontSize = 13.sp,
                    fontWeight = FontWeight.Bold,
                    fontFamily = FontFamily.Monospace,
                )
            }
            if (port != defaultPort) {
                Spacer(modifier = Modifier.width(6.dp))
                IconButton(
                    onClick = onReset,
                    modifier = Modifier.size(28.dp).tvFocusRing(CircleShape),
                ) {
                    Icon(
                        imageVector = Icons.Default.Refresh,
                        contentDescription = "Reset port",
                        tint = Color.Gray,
                        modifier = Modifier.size(16.dp),
                    )
                }
            }
        }
    }
}
