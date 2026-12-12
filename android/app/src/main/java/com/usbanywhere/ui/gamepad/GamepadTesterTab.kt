package com.usbanywhere.ui.gamepad

import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.focusable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.CheckCircle
import androidx.compose.material.icons.filled.CloudOff
import androidx.compose.material.icons.filled.HourglassEmpty
import androidx.compose.material.icons.filled.SportsEsports
import androidx.compose.material.icons.filled.Vibration
import androidx.compose.material.icons.filled.Warning
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.Icon
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.usbanywhere.server.GamepadLeaseSnapshot
import com.usbanywhere.server.GamepadLeaseStatus
import com.usbanywhere.server.SlotRuntimeTelemetry
import com.usbanywhere.server.SlotStreamStatus
import com.usbanywhere.server.UsbGamepadStreamManager
import com.usbanywhere.theme.AccentError
import com.usbanywhere.theme.CardBorder
import com.usbanywhere.theme.DeepDarkBg
import com.usbanywhere.theme.ElectricBlue
import com.usbanywhere.theme.NeonGreen
import com.usbanywhere.theme.SurfaceDark
import com.usbanywhere.theme.TextSecondary
import com.usbanywhere.ui.components.tvFocusRing

private val AmberStatus = Color(0xFFF59E0B)

@Composable
fun GamepadTesterTab() {
    val lease by UsbGamepadStreamManager.leaseState.collectAsStateWithLifecycle()

    LazyColumn(
        modifier = Modifier.fillMaxSize().background(DeepDarkBg).padding(20.dp),
        verticalArrangement = Arrangement.spacedBy(16.dp),
    ) {
        item {
            HostLeaseHeroCard(lease = lease)
        }

        if (lease.status != GamepadLeaseStatus.SYNCED || lease.slots.isEmpty()) {
            item {
                EmptySlotsCard(lease = lease)
            }
        } else {
            items(lease.slots, key = { it.spec.slotIndex }) { slot ->
                PersistentSlotTelemetryCard(slot = slot)
            }
        }
    }
}

@Composable
private fun HostLeaseHeroCard(lease: GamepadLeaseSnapshot) {
    val (statusLabel, statusColor, statusIcon) =
        when (lease.status) {
            GamepadLeaseStatus.SYNCED -> Triple("SYNCED", NeonGreen, Icons.Default.CheckCircle)
            GamepadLeaseStatus.EXPIRED -> Triple("PC OFFLINE", AmberStatus, Icons.Default.CloudOff)
            GamepadLeaseStatus.IDLE ->
                Triple("WAITING FOR PC", ElectricBlue, Icons.Default.HourglassEmpty)
        }

    val totalPps = lease.slots.sumOf { it.packetsPerSecond }
    val activeCount = lease.slots.count { it.status == SlotStreamStatus.STREAMING }

    Card(
        modifier =
            Modifier.fillMaxWidth()
                .border(1.dp, CardBorder, RoundedCornerShape(14.dp))
                .tvFocusRing()
                .focusable(),
        shape = RoundedCornerShape(14.dp),
        colors = CardDefaults.cardColors(containerColor = SurfaceDark),
    ) {
        Row(
            modifier = Modifier.fillMaxWidth().padding(18.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.SpaceBetween,
        ) {
            Row(
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(14.dp),
                modifier = Modifier.weight(1f),
            ) {
                Box(
                    modifier =
                        Modifier.size(44.dp)
                            .clip(RoundedCornerShape(12.dp))
                            .background(statusColor.copy(alpha = 0.14f)),
                    contentAlignment = Alignment.Center,
                ) {
                    Icon(
                        imageVector = Icons.Default.SportsEsports,
                        contentDescription = null,
                        tint = statusColor,
                        modifier = Modifier.size(24.dp),
                    )
                }

                Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                    Row(
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(10.dp),
                    ) {
                        Text(
                            text = "Persistent Virtual Gamepads",
                            color = Color.White,
                            fontSize = 18.sp,
                            fontWeight = FontWeight.SemiBold,
                        )
                        StatusPill(label = statusLabel, color = statusColor, icon = statusIcon)
                    }
                    val subtitle =
                        when (lease.status) {
                            GamepadLeaseStatus.SYNCED ->
                                "Connected to Gaming PC (${lease.hostIp}) · $activeCount/${lease.slots.size} streaming · $totalPps pkt/s"
                            GamepadLeaseStatus.EXPIRED ->
                                "Disconnected from Gaming PC (${lease.hostIp ?: "offline"}); controllers returned to local TV mode."
                            GamepadLeaseStatus.IDLE ->
                                "Slot assignments and emulated profiles are managed from EtherBus on your gaming PC."
                        }
                    Text(
                        text = subtitle,
                        color = TextSecondary,
                        fontSize = 13.sp,
                        maxLines = 2,
                        overflow = TextOverflow.Ellipsis,
                    )
                }
            }
        }
    }
}

@Composable
private fun EmptySlotsCard(lease: GamepadLeaseSnapshot) {
    Card(
        modifier = Modifier.fillMaxWidth().border(1.dp, CardBorder, RoundedCornerShape(14.dp)),
        shape = RoundedCornerShape(14.dp),
        colors = CardDefaults.cardColors(containerColor = SurfaceDark),
    ) {
        Column(
            modifier = Modifier.fillMaxWidth().padding(24.dp),
            verticalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            Text(
                text =
                    if (lease.status == GamepadLeaseStatus.EXPIRED) "Gaming PC lease expired"
                    else "No persistent gamepad slots assigned yet",
                color = Color.White,
                fontSize = 16.sp,
                fontWeight = FontWeight.SemiBold,
            )
            Text(
                text =
                    "Open EtherBus on your gaming PC, go to the Gamepads tab, choose how many virtual slots to mount (1-4), bind your controllers, and click Apply. This Shield will sync automatically within 10 seconds.",
                color = TextSecondary,
                fontSize = 13.sp,
                lineHeight = 19.sp,
            )
        }
    }
}

@Composable
private fun PersistentSlotTelemetryCard(slot: SlotRuntimeTelemetry) {
    val (stateText, stateColor) =
        when (slot.status) {
            SlotStreamStatus.STREAMING -> "STREAMING · ${slot.packetsPerSecond} Hz" to NeonGreen
            SlotStreamStatus.WAITING_FOR_CONTROLLER -> "ASLEEP / WAITING" to AmberStatus
            SlotStreamStatus.MISSING_PERMISSION -> "NEEDS USB PERMISSION" to AccentError
        }

    val rumbleActive = slot.rumbleLarge > 0 || slot.rumbleSmall > 0

    Card(
        modifier =
            Modifier.fillMaxWidth()
                .border(
                    width = 1.dp,
                    color =
                        if (slot.status == SlotStreamStatus.STREAMING)
                            ElectricBlue.copy(alpha = 0.55f)
                        else CardBorder,
                    shape = RoundedCornerShape(14.dp),
                )
                .tvFocusRing()
                .focusable(),
        shape = RoundedCornerShape(14.dp),
        colors = CardDefaults.cardColors(containerColor = SurfaceDark),
    ) {
        Row(
            modifier = Modifier.fillMaxWidth().padding(16.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.SpaceBetween,
        ) {
            // Left Zone: Slot identity + bound hardware
            Row(
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(14.dp),
                modifier = Modifier.weight(1f),
            ) {
                Box(
                    modifier =
                        Modifier.size(44.dp)
                            .clip(RoundedCornerShape(10.dp))
                            .background(ElectricBlue.copy(alpha = 0.18f))
                            .border(
                                1.dp,
                                ElectricBlue.copy(alpha = 0.5f),
                                RoundedCornerShape(10.dp),
                            ),
                    contentAlignment = Alignment.Center,
                ) {
                    Text(
                        text = "P${slot.spec.slotIndex}",
                        color = ElectricBlue,
                        fontSize = 16.sp,
                        fontWeight = FontWeight.Bold,
                        fontFamily = FontFamily.Monospace,
                    )
                }

                Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                    Row(
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                    ) {
                        Text(
                            text = slot.spec.label,
                            color = Color.White,
                            fontSize = 16.sp,
                            fontWeight = FontWeight.SemiBold,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                        )
                        ProfileChip(profile = slot.spec.profile)
                        StatusPill(
                            label = stateText,
                            color = stateColor,
                            icon =
                                if (slot.status == SlotStreamStatus.MISSING_PERMISSION)
                                    Icons.Default.Warning
                                else null,
                        )
                    }
                    val hwLabel = buildString {
                        append("Hardware ")
                        append(slot.spec.hardwareId)
                        if (!slot.deviceName.isNullOrBlank()) {
                            append(" · ")
                            append(slot.deviceName)
                        }
                    }
                    Text(
                        text = hwLabel,
                        color = TextSecondary,
                        fontSize = 12.sp,
                        fontFamily = FontFamily.Monospace,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis,
                    )
                }
            }

            Spacer(modifier = Modifier.width(12.dp))

            // Right Zone: Compact live stick + face button + rumble strip
            Row(
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(10.dp),
            ) {
                MiniStickDot(
                    x = slot.leftStickX,
                    y = slot.leftStickY,
                    active = slot.status == SlotStreamStatus.STREAMING,
                )
                MiniStickDot(
                    x = slot.rightStickX,
                    y = slot.rightStickY,
                    active = slot.status == SlotStreamStatus.STREAMING,
                )
                FaceButtonCluster(buttons = slot.activeButtons)
                if (rumbleActive) {
                    Icon(
                        imageVector = Icons.Default.Vibration,
                        contentDescription = "Rumble Active",
                        tint = ElectricBlue,
                        modifier = Modifier.size(18.dp),
                    )
                }
            }
        }
    }
}

@Composable
private fun StatusPill(
    label: String,
    color: Color,
    icon: androidx.compose.ui.graphics.vector.ImageVector? = null,
) {
    Row(
        modifier =
            Modifier.clip(RoundedCornerShape(6.dp))
                .background(color.copy(alpha = 0.16f))
                .padding(horizontal = 8.dp, vertical = 3.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(4.dp),
    ) {
        if (icon != null) {
            Icon(
                imageVector = icon,
                contentDescription = null,
                tint = color,
                modifier = Modifier.size(12.dp),
            )
        }
        Text(
            text = label,
            color = color,
            fontSize = 11.sp,
            fontWeight = FontWeight.Bold,
            fontFamily = FontFamily.Monospace,
        )
    }
}

@Composable
private fun ProfileChip(profile: String) {
    val label =
        when (profile) {
            "Xbox360" -> "Xbox 360"
            "XboxOne" -> "Xbox One"
            "DualSense" -> "DualSense"
            "SwitchPro" -> "Switch Pro"
            else -> profile
        }
    Box(
        modifier =
            Modifier.clip(RoundedCornerShape(6.dp))
                .background(Color.White.copy(alpha = 0.08f))
                .padding(horizontal = 8.dp, vertical = 3.dp),
    ) {
        Text(
            text = label,
            color = Color(0xFFCBD5E1),
            fontSize = 11.sp,
            fontWeight = FontWeight.Medium,
        )
    }
}

@Composable
private fun MiniStickDot(x: Short, y: Short, active: Boolean) {
    val nx = (x.toFloat() / 32767f).coerceIn(-1f, 1f)
    val ny = (-y.toFloat() / 32767f).coerceIn(-1f, 1f)
    Canvas(
        modifier =
            Modifier.size(30.dp)
                .clip(CircleShape)
                .background(Color(0xFF0F172A))
                .border(
                    1.dp,
                    if (active) ElectricBlue.copy(alpha = 0.45f) else CardBorder,
                    CircleShape,
                ),
    ) {
        val radius = size.minDimension / 2f
        val cx = radius + nx * (radius - 5.dp.toPx())
        val cy = radius + ny * (radius - 5.dp.toPx())
        drawCircle(
            color = if (active) ElectricBlue else TextSecondary.copy(alpha = 0.5f),
            radius = 4.dp.toPx(),
            center = Offset(cx, cy),
        )
    }
}

@Composable
private fun FaceButtonCluster(buttons: Int) {
    Row(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
        MiniBtn("A", (buttons and 0x0001) != 0)
        MiniBtn("B", (buttons and 0x0002) != 0)
        MiniBtn("X", (buttons and 0x0004) != 0)
        MiniBtn("Y", (buttons and 0x0008) != 0)
    }
}

@Composable
private fun MiniBtn(letter: String, pressed: Boolean) {
    Box(
        modifier =
            Modifier.size(22.dp)
                .clip(CircleShape)
                .background(if (pressed) ElectricBlue else Color(0xFF1E293B))
                .border(1.dp, if (pressed) ElectricBlue else CardBorder, CircleShape),
        contentAlignment = Alignment.Center,
    ) {
        Text(
            text = letter,
            color = if (pressed) Color.White else TextSecondary,
            fontSize = 10.sp,
            fontWeight = FontWeight.Bold,
        )
    }
}
