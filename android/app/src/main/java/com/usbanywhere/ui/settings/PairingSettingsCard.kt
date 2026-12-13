package com.usbanywhere.ui.settings

import android.os.SystemClock
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.CheckCircle
import androidx.compose.material.icons.filled.ErrorOutline
import androidx.compose.material.icons.filled.Info
import androidx.compose.material.icons.filled.Security
import androidx.compose.material.icons.filled.Warning
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.Icon
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.layout.onGloballyPositioned
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.etherbus.core.PairingDisplay
import com.usbanywhere.security.ControlAuthorization
import com.usbanywhere.security.ControlTlsIdentity
import com.usbanywhere.security.PairedController
import com.usbanywhere.security.PairingCodeManager
import com.usbanywhere.server.UsbIpServerService
import com.usbanywhere.theme.AccentError
import com.usbanywhere.theme.AccentWarning
import com.usbanywhere.theme.CardBorder
import com.usbanywhere.theme.ElectricBlue
import com.usbanywhere.theme.NeonCyan
import com.usbanywhere.theme.NeonGreen
import com.usbanywhere.theme.ObsidianBg
import com.usbanywhere.theme.ObsidianSurface
import com.usbanywhere.theme.ObsidianSurfaceElevated
import com.usbanywhere.theme.SurfaceDark
import com.usbanywhere.theme.TextPrimary
import com.usbanywhere.theme.TextSecondary
import com.usbanywhere.ui.components.tvFocusRing
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

private const val PAIRING_TTL_SECONDS = 300

private enum class PairingBannerTone {
    ERROR,
    SUCCESS,
    NEUTRAL,
}

@Composable
fun PairingSettingsCard() {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    var authorization by remember { mutableStateOf<ControlAuthorization?>(null) }
    var message by remember { mutableStateOf("") }
    var messageTone by remember { mutableStateOf(PairingBannerTone.NEUTRAL) }
    var code by remember { mutableStateOf("") }
    var fingerprint by remember { mutableStateOf("") }
    var remainingSeconds by remember { mutableIntStateOf(PAIRING_TTL_SECONDS) }
    var busy by remember { mutableStateOf(false) }
    var revoking by remember { mutableStateOf<PairedController?>(null) }
    val controllers = authorization?.controllers?.collectAsStateWithLifecycle()?.value.orEmpty()
    val rejected = authorization?.rejection?.collectAsStateWithLifecycle()?.value.orEmpty()
    val serverStats by UsbIpServerService.serverStats.collectAsStateWithLifecycle()
    var previousIds by remember { mutableStateOf(emptySet<String>()) }

    LaunchedEffect(Unit) {
        try {
            authorization = withContext(Dispatchers.IO) { ControlAuthorization.get(context) }
        } catch (_: Exception) {
            message =
                "Pairing state could not be read. Restore the app's private data before pairing."
            messageTone = PairingBannerTone.ERROR
        }
    }
    LaunchedEffect(controllers) {
        if (code.isNotEmpty() && controllers.any { it.id !in previousIds }) {
            code = ""
            PairingCodeManager.cancel()
            message = "PC paired."
            messageTone = PairingBannerTone.SUCCESS
        }
        previousIds = controllers.map { it.id }.toSet()
    }
    LaunchedEffect(code) {
        if (code.isNotEmpty()) {
            val expiresAtElapsedMs = SystemClock.elapsedRealtime() + PAIRING_TTL_SECONDS * 1_000L
            while (true) {
                val remainingMs = expiresAtElapsedMs - SystemClock.elapsedRealtime()
                if (remainingMs <= 0L) break
                remainingSeconds = ((remainingMs + 999L) / 1_000L).toInt()
                delay(minOf(1_000L, remainingMs))
            }
            remainingSeconds = 0
            PairingCodeManager.cancel()
            code = ""
            message = "Pairing code expired."
            messageTone = PairingBannerTone.NEUTRAL
        }
    }
    LaunchedEffect(rejected) {
        if (rejected.isNotEmpty()) {
            delay(30_000L)
            authorization?.clearRejection()
        }
    }
    DisposableEffect(Unit) {
        onDispose { PairingCodeManager.cancel() }
    }

    Card(
        modifier = Modifier.fillMaxWidth(),
        shape = RoundedCornerShape(12.dp),
        colors = CardDefaults.cardColors(containerColor = SurfaceDark),
        border = BorderStroke(1.dp, CardBorder),
    ) {
        Column(
            modifier = Modifier.padding(16.dp),
            verticalArrangement = Arrangement.spacedBy(12.dp),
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
                        imageVector = Icons.Default.Security,
                        contentDescription = null,
                        tint = ElectricBlue,
                        modifier = Modifier.size(22.dp),
                    )
                    Spacer(modifier = Modifier.width(12.dp))
                    Column {
                        Text(
                            text = "Paired PCs",
                            color = Color.White,
                            fontSize = 15.sp,
                            fontWeight = FontWeight.SemiBold,
                        )
                        Text(
                            text = "Encrypted control for gamepad slots and device policies",
                            color = TextSecondary,
                            fontSize = 12.sp,
                        )
                    }
                }
                Spacer(modifier = Modifier.width(12.dp))
                Button(
                    enabled = authorization != null && !busy,
                    onClick = {
                        busy = true
                        scope.launch {
                            try {
                                fingerprint =
                                    withContext(Dispatchers.IO) { ControlTlsIdentity.fingerprint }
                                UsbIpServerService.startService(context)
                                code = PairingCodeManager.createCode()
                                message = ""
                            } catch (_: Exception) {
                                message =
                                    "Encrypted control could not start. Check the server diagnostics."
                                messageTone = PairingBannerTone.ERROR
                            } finally {
                                busy = false
                            }
                        }
                    },
                    shape = RoundedCornerShape(10.dp),
                    colors =
                        ButtonDefaults.buttonColors(
                            containerColor = ElectricBlue,
                            contentColor = Color.White,
                        ),
                    contentPadding = PaddingValues(horizontal = 16.dp, vertical = 10.dp),
                    modifier = Modifier.tvFocusRing(RoundedCornerShape(10.dp)),
                ) {
                    Text(
                        text = "Pair a PC",
                        fontSize = 13.sp,
                        fontWeight = FontWeight.SemiBold,
                    )
                }
            }

            if (serverStats.controlTlsError != null) {
                PairingStatusBanner(
                    text = "Encrypted control listener failed: ${serverStats.controlTlsError}",
                    icon = Icons.Default.ErrorOutline,
                    accentColor = AccentError,
                )
            }
            if (rejected.isNotEmpty()) {
                PairingStatusBanner(
                    text = rejected,
                    icon = Icons.Default.Warning,
                    accentColor = AccentWarning,
                    onDismiss = { authorization?.clearRejection() },
                )
            }
            if (message.isNotEmpty()) {
                when (messageTone) {
                    PairingBannerTone.ERROR ->
                        PairingStatusBanner(
                            text = message,
                            icon = Icons.Default.ErrorOutline,
                            accentColor = AccentError,
                        )
                    PairingBannerTone.SUCCESS ->
                        PairingStatusBanner(
                            text = message,
                            icon = Icons.Default.CheckCircle,
                            accentColor = NeonGreen,
                        )
                    PairingBannerTone.NEUTRAL -> PairingNeutralBanner(text = message)
                }
            }

            Box(modifier = Modifier.fillMaxWidth().height(1.dp).background(CardBorder))

            if (controllers.isEmpty()) {
                Text(
                    text = "No PCs paired yet. Select Pair a PC to link a Windows or Linux client.",
                    color = TextSecondary,
                    fontSize = 12.sp,
                )
            } else {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    controllers.forEach { controller ->
                        PairedControllerRow(
                            controller = controller,
                            onRevoke = { revoking = controller },
                        )
                    }
                }
            }
        }
    }

    if (code.isNotEmpty()) {
        val cancelFocusRequester = remember(code) { FocusRequester() }
        var cancelFocusRequested by remember(code) { mutableStateOf(false) }
        val fingerprintRows =
            remember(fingerprint) {
                PairingDisplay.formatFingerprintRows(fingerprint)
            }
        AlertDialog(
            onDismissRequest = {
                code = ""
                PairingCodeManager.cancel()
            },
            containerColor = ObsidianSurface,
            titleContentColor = TextPrimary,
            textContentColor = TextSecondary,
            shape = RoundedCornerShape(16.dp),
            title = {
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(10.dp),
                ) {
                    Icon(
                        imageVector = Icons.Default.Security,
                        contentDescription = null,
                        tint = ElectricBlue,
                        modifier = Modifier.size(22.dp),
                    )
                    Text(
                        text = "Pair a PC",
                        color = TextPrimary,
                        fontSize = 18.sp,
                        fontWeight = FontWeight.Bold,
                    )
                }
            },
            text = {
                Column(
                    modifier = Modifier.verticalScroll(rememberScrollState()),
                    verticalArrangement = Arrangement.spacedBy(12.dp),
                ) {
                    Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
                        Text(
                            text = "1. VERIFY FINGERPRINT ON PC",
                            color = TextSecondary,
                            fontSize = 11.sp,
                            fontWeight = FontWeight.Bold,
                            letterSpacing = 0.8.sp,
                        )
                        Column(
                            modifier =
                                Modifier.fillMaxWidth()
                                    .background(ObsidianSurfaceElevated, RoundedCornerShape(8.dp))
                                    .border(1.dp, CardBorder, RoundedCornerShape(8.dp))
                                    .padding(horizontal = 12.dp, vertical = 10.dp),
                            horizontalAlignment = Alignment.CenterHorizontally,
                            verticalArrangement = Arrangement.spacedBy(4.dp),
                        ) {
                            fingerprintRows.forEach { row ->
                                Text(
                                    text = row,
                                    color = TextPrimary,
                                    fontSize = 14.sp,
                                    fontWeight = FontWeight.Medium,
                                    fontFamily = FontFamily.Monospace,
                                    textAlign = TextAlign.Center,
                                )
                            }
                        }
                    }

                    Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
                        Text(
                            text = "2. ENTER CODE ON PC",
                            color = TextSecondary,
                            fontSize = 11.sp,
                            fontWeight = FontWeight.Bold,
                            letterSpacing = 0.8.sp,
                        )
                        Box(
                            modifier =
                                Modifier.fillMaxWidth()
                                    .background(ObsidianBg, RoundedCornerShape(10.dp))
                                    .border(1.5.dp, ElectricBlue, RoundedCornerShape(10.dp))
                                    .padding(horizontal = 16.dp, vertical = 14.dp),
                            contentAlignment = Alignment.Center,
                        ) {
                            Text(
                                text = PairingDisplay.formatPairingCode(code),
                                color = NeonCyan,
                                fontSize = 36.sp,
                                fontWeight = FontWeight.Bold,
                                fontFamily = FontFamily.Monospace,
                                letterSpacing = 4.sp,
                                textAlign = TextAlign.Center,
                            )
                        }
                    }

                    Text(
                        text =
                            "Expires in ${PairingDisplay.formatCountdown(remainingSeconds)} · One use · 5 attempts max",
                        color = if (remainingSeconds <= 60) AccentWarning else TextSecondary,
                        fontSize = 12.sp,
                        fontWeight =
                            if (remainingSeconds <= 60) FontWeight.SemiBold else FontWeight.Normal,
                    )
                }
            },
            confirmButton = {
                OutlinedButton(
                    onClick = {
                        code = ""
                        PairingCodeManager.cancel()
                    },
                    shape = RoundedCornerShape(10.dp),
                    border = BorderStroke(1.dp, CardBorder),
                    colors = ButtonDefaults.outlinedButtonColors(contentColor = TextPrimary),
                    modifier =
                        Modifier.focusRequester(cancelFocusRequester)
                            .onGloballyPositioned {
                                if (!cancelFocusRequested) {
                                    cancelFocusRequested = cancelFocusRequester.requestFocus()
                                }
                            }
                            .tvFocusRing(RoundedCornerShape(10.dp)),
                ) {
                    Text(
                        text = "Cancel Pairing",
                        fontSize = 13.sp,
                        fontWeight = FontWeight.SemiBold,
                    )
                }
            },
        )
    }

    revoking?.let { controller ->
        val cancelFocusRequester = remember(controller.id) { FocusRequester() }
        var cancelFocusRequested by remember(controller.id) { mutableStateOf(false) }
        AlertDialog(
            onDismissRequest = { revoking = null },
            containerColor = ObsidianSurface,
            titleContentColor = TextPrimary,
            textContentColor = TextSecondary,
            shape = RoundedCornerShape(16.dp),
            title = {
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(10.dp),
                ) {
                    Icon(
                        imageVector = Icons.Default.Warning,
                        contentDescription = null,
                        tint = AccentError,
                        modifier = Modifier.size(22.dp),
                    )
                    Text(
                        text = "Revoke ${controller.name}?",
                        color = TextPrimary,
                        fontSize = 18.sp,
                        fontWeight = FontWeight.Bold,
                    )
                }
            },
            text = {
                Text(
                    text =
                        "This stops its gamepad lease and blocks future encrypted control changes. Shared USB devices remain accessible on the network until you turn their sharing off.",
                    color = TextSecondary,
                    fontSize = 13.sp,
                )
            },
            confirmButton = {
                Button(
                    onClick = {
                        revoking = null
                        scope.launch {
                            try {
                                withContext(Dispatchers.IO) {
                                    UsbIpServerService.revokeController(context, controller.id)
                                }
                                message = "PC revoked."
                                messageTone = PairingBannerTone.SUCCESS
                            } catch (_: Exception) {
                                message = "Revocation could not be saved. Try again."
                                messageTone = PairingBannerTone.ERROR
                            }
                        }
                    },
                    shape = RoundedCornerShape(10.dp),
                    colors =
                        ButtonDefaults.buttonColors(
                            containerColor = AccentError,
                            contentColor = Color.White,
                        ),
                    modifier = Modifier.tvFocusRing(RoundedCornerShape(10.dp)),
                ) {
                    Text(
                        text = "Revoke",
                        fontSize = 13.sp,
                        fontWeight = FontWeight.SemiBold,
                    )
                }
            },
            dismissButton = {
                OutlinedButton(
                    onClick = { revoking = null },
                    shape = RoundedCornerShape(10.dp),
                    border = BorderStroke(1.dp, CardBorder),
                    colors = ButtonDefaults.outlinedButtonColors(contentColor = TextPrimary),
                    modifier =
                        Modifier.focusRequester(cancelFocusRequester)
                            .onGloballyPositioned {
                                if (!cancelFocusRequested) {
                                    cancelFocusRequested = cancelFocusRequester.requestFocus()
                                }
                            }
                            .tvFocusRing(RoundedCornerShape(10.dp)),
                ) {
                    Text(
                        text = "Cancel",
                        fontSize = 13.sp,
                        fontWeight = FontWeight.SemiBold,
                    )
                }
            },
        )
    }
}

@Composable
private fun PairingStatusBanner(
    text: String,
    icon: ImageVector,
    accentColor: Color,
    onDismiss: (() -> Unit)? = null,
) {
    Row(
        modifier =
            Modifier.fillMaxWidth()
                .background(accentColor.copy(alpha = 0.12f), RoundedCornerShape(8.dp))
                .border(1.dp, accentColor.copy(alpha = 0.45f), RoundedCornerShape(8.dp))
                .padding(horizontal = 12.dp, vertical = 10.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(10.dp),
    ) {
        Icon(
            imageVector = icon,
            contentDescription = null,
            tint = accentColor,
            modifier = Modifier.size(18.dp),
        )
        Text(
            text = text,
            color = TextPrimary,
            fontSize = 12.sp,
            modifier = Modifier.weight(1f),
        )
        if (onDismiss != null) {
            OutlinedButton(
                onClick = onDismiss,
                shape = RoundedCornerShape(8.dp),
                border = BorderStroke(1.dp, accentColor.copy(alpha = 0.6f)),
                colors = ButtonDefaults.outlinedButtonColors(contentColor = TextPrimary),
                contentPadding = PaddingValues(horizontal = 12.dp, vertical = 6.dp),
                modifier = Modifier.tvFocusRing(RoundedCornerShape(8.dp)),
            ) {
                Text(
                    text = "Dismiss",
                    fontSize = 12.sp,
                    fontWeight = FontWeight.SemiBold,
                )
            }
        }
    }
}

@Composable
private fun PairingNeutralBanner(text: String) {
    Row(
        modifier =
            Modifier.fillMaxWidth()
                .background(ObsidianSurfaceElevated, RoundedCornerShape(8.dp))
                .border(1.dp, CardBorder, RoundedCornerShape(8.dp))
                .padding(horizontal = 12.dp, vertical = 10.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(10.dp),
    ) {
        Icon(
            imageVector = Icons.Default.Info,
            contentDescription = null,
            tint = TextSecondary,
            modifier = Modifier.size(18.dp),
        )
        Text(
            text = text,
            color = TextSecondary,
            fontSize = 12.sp,
        )
    }
}

@Composable
private fun PairedControllerRow(controller: PairedController, onRevoke: () -> Unit) {
    val pairedDate = remember(controller.pairedAt) { formatPairedDate(controller.pairedAt) }
    val addressLabel = controller.lastAddress.trim().ifEmpty { "Paired" }
    val metadataText = if (pairedDate.isNotEmpty()) "$addressLabel · $pairedDate" else addressLabel

    Row(
        modifier =
            Modifier.fillMaxWidth()
                .background(ObsidianSurfaceElevated, RoundedCornerShape(8.dp))
                .border(1.dp, CardBorder, RoundedCornerShape(8.dp))
                .padding(horizontal = 12.dp, vertical = 10.dp),
        horizontalArrangement = Arrangement.SpaceBetween,
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Column(modifier = Modifier.weight(1f)) {
            Text(
                text = controller.name,
                color = Color.White,
                fontSize = 14.sp,
                fontWeight = FontWeight.SemiBold,
            )
            Text(
                text = metadataText,
                color = TextSecondary,
                fontSize = 11.sp,
                fontFamily = FontFamily.Monospace,
            )
        }
        Spacer(modifier = Modifier.width(12.dp))
        OutlinedButton(
            onClick = onRevoke,
            shape = RoundedCornerShape(8.dp),
            border = BorderStroke(1.dp, AccentError.copy(alpha = 0.6f)),
            colors = ButtonDefaults.outlinedButtonColors(contentColor = AccentError),
            contentPadding = PaddingValues(horizontal = 14.dp, vertical = 8.dp),
            modifier = Modifier.tvFocusRing(RoundedCornerShape(8.dp)),
        ) {
            Text(
                text = "Revoke",
                fontSize = 12.sp,
                fontWeight = FontWeight.SemiBold,
            )
        }
    }
}

private fun formatPairedDate(pairedAtMs: Long): String {
    if (pairedAtMs <= 0L) return ""
    return SimpleDateFormat("MMM d, yyyy", Locale.US).format(Date(pairedAtMs))
}
