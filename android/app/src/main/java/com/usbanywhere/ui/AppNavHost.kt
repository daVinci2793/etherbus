package com.usbanywhere.ui

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.SportsEsports
import androidx.compose.material.icons.filled.Tune
import androidx.compose.material.icons.filled.Usb
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.NavigationBar
import androidx.compose.material3.NavigationBarItem
import androidx.compose.material3.NavigationBarItemDefaults
import androidx.compose.material3.NavigationRail
import androidx.compose.material3.NavigationRailItem
import androidx.compose.material3.NavigationRailItemDefaults
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.TopAppBarDefaults
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.layout.onGloballyPositioned
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.viewmodel.compose.viewModel
import com.usbanywhere.theme.DeepDarkBg
import com.usbanywhere.theme.ElectricBlue
import com.usbanywhere.theme.NeonCyan
import com.usbanywhere.theme.SurfaceDark
import com.usbanywhere.ui.components.TvFocusHighlight
import com.usbanywhere.ui.components.tvFocusRing
import com.usbanywhere.ui.gamepad.GamepadTesterTab
import com.usbanywhere.ui.server.ServerTab
import com.usbanywhere.ui.server.ServerViewModel
import com.usbanywhere.ui.settings.SettingsTab
import com.usbanywhere.ui.settings.SettingsViewModel

enum class AppTab(val title: String, val icon: androidx.compose.ui.graphics.vector.ImageVector) {
    SERVER("Server", Icons.Default.Usb),
    GAMEPAD("Gamepad", Icons.Default.SportsEsports),
    SETTINGS("Settings", Icons.Default.Tune),
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun AppNavHost(
    isTvMode: Boolean = false,
    serverViewModel: ServerViewModel = viewModel(),
    settingsViewModel: SettingsViewModel = viewModel(),
) {
    var selectedTab by rememberSaveable { mutableIntStateOf(0) }
    var focusedTab by remember { mutableIntStateOf(-1) }
    var initialFocusRequested by remember(isTvMode) { mutableStateOf(false) }
    val tabFocusRequesters = remember { AppTab.entries.map { FocusRequester() } }

    BackHandler(enabled = isTvMode && focusedTab == -1) {
        tabFocusRequesters[selectedTab].requestFocus()
    }

    TvFocusHighlight {
        Scaffold(
            topBar = {
                TopAppBar(
                    title = {
                        Row(
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(10.dp),
                        ) {
                            EtherBusGlyphMark(modifier = Modifier.size(26.dp))
                            Text(
                                text = "EtherBus",
                                color = Color.White,
                                fontSize = 19.sp,
                                fontWeight = FontWeight.Bold,
                                letterSpacing = (-0.4).sp,
                            )
                        }
                    },
                    colors =
                        TopAppBarDefaults.topAppBarColors(
                            containerColor = SurfaceDark,
                        ),
                )
            },
            bottomBar = {
                if (!isTvMode) {
                    NavigationBar(
                        containerColor = SurfaceDark,
                        contentColor = Color.White,
                    ) {
                        AppTab.entries.forEachIndexed { index, tab ->
                            val isFocused = focusedTab == index
                            val isSelected = selectedTab == index

                            NavigationBarItem(
                                selected = isSelected,
                                onClick = { selectedTab = index },
                                icon = {
                                    Icon(
                                        imageVector = tab.icon,
                                        contentDescription = tab.title,
                                        modifier = Modifier.size(if (isFocused) 26.dp else 22.dp),
                                    )
                                },
                                label = {
                                    Text(
                                        text = tab.title,
                                        fontWeight =
                                            if (isSelected || isFocused) FontWeight.Bold
                                            else FontWeight.Normal,
                                        color = if (isFocused) Color.White else Color.Unspecified,
                                    )
                                },
                                modifier =
                                    Modifier.testTag("tab-${tab.name}")
                                        .onFocusChanged {
                                            if (it.isFocused || it.hasFocus) focusedTab = index
                                            else if (focusedTab == index) focusedTab = -1
                                        }
                                        .tvFocusRing(RoundedCornerShape(16.dp), zoom = 1.0f),
                                colors =
                                    NavigationBarItemDefaults.colors(
                                        selectedIconColor = ElectricBlue,
                                        selectedTextColor = ElectricBlue,
                                        unselectedIconColor = com.usbanywhere.theme.TextSecondary,
                                        unselectedTextColor = com.usbanywhere.theme.TextSecondary,
                                        indicatorColor = Color(0xFF1E293B),
                                    ),
                            )
                        }
                    }
                }
            },
        ) { innerPadding ->
            Row(
                modifier = Modifier.fillMaxSize().padding(innerPadding).background(DeepDarkBg),
            ) {
                if (isTvMode) {
                    NavigationRail(
                        containerColor = SurfaceDark,
                        contentColor = Color.White,
                        modifier = Modifier.fillMaxHeight().width(96.dp),
                    ) {
                        Spacer(modifier = Modifier.size(12.dp))
                        AppTab.entries.forEachIndexed { index, tab ->
                            val isFocused = focusedTab == index
                            val isSelected = selectedTab == index

                            NavigationRailItem(
                                selected = isSelected,
                                onClick = { selectedTab = index },
                                icon = {
                                    Icon(
                                        imageVector = tab.icon,
                                        contentDescription = tab.title,
                                        modifier = Modifier.size(if (isFocused) 24.dp else 20.dp),
                                    )
                                },
                                label = {
                                    Text(
                                        text = tab.title,
                                        fontSize = 11.sp,
                                        fontWeight =
                                            if (isSelected || isFocused) FontWeight.Bold
                                            else FontWeight.Medium,
                                        color = if (isFocused) Color.White else Color.Unspecified,
                                    )
                                },
                                modifier =
                                    Modifier.padding(vertical = 4.dp)
                                        .testTag("tab-${tab.name}")
                                        .focusRequester(tabFocusRequesters[index])
                                        .onGloballyPositioned {
                                            if (isSelected && !initialFocusRequested) {
                                                initialFocusRequested =
                                                    tabFocusRequesters[index].requestFocus()
                                            }
                                        }
                                        .onFocusChanged {
                                            if (it.isFocused || it.hasFocus) focusedTab = index
                                            else if (focusedTab == index) focusedTab = -1
                                        }
                                        .tvFocusRing(RoundedCornerShape(12.dp), zoom = 1.0f),
                                colors =
                                    NavigationRailItemDefaults.colors(
                                        selectedIconColor = NeonCyan,
                                        selectedTextColor = NeonCyan,
                                        unselectedIconColor = com.usbanywhere.theme.TextSecondary,
                                        unselectedTextColor = com.usbanywhere.theme.TextSecondary,
                                        indicatorColor = Color(0xFF1E293B),
                                    ),
                            )
                        }
                    }
                }

                Box(
                    modifier = Modifier.weight(1f).fillMaxHeight().background(DeepDarkBg),
                ) {
                    when (selectedTab) {
                        0 -> ServerTab(viewModel = serverViewModel)
                        1 -> GamepadTesterTab()
                        2 -> SettingsTab(viewModel = settingsViewModel)
                    }
                }
            }
        }
    }
}

@Composable
private fun EtherBusGlyphMark(modifier: Modifier = Modifier) {
    Canvas(modifier = modifier) {
        val s = size.minDimension / 64f
        val cobalt = Color(0xFF3B82F6)
        val ice = Color(0xFFF8FAFC)
        val loopStroke = Stroke(width = 6.2f * s)
        val ringStroke = Stroke(width = 4.5f * s)

        // Top cobalt loop
        val topPath =
            Path().apply {
                moveTo(19.5f * s, 11.5f * s)
                lineTo(44.5f * s, 11.5f * s)
                arcTo(
                    rect =
                        androidx.compose.ui.geometry.Rect(
                            34.25f * s,
                            11.5f * s,
                            54.75f * s,
                            32f * s,
                        ),
                    startAngleDegrees = -90f,
                    sweepAngleDegrees = 180f,
                    forceMoveTo = false,
                )
            }
        drawPath(topPath, color = cobalt, style = loopStroke)

        // Bottom cobalt loop
        val botPath =
            Path().apply {
                moveTo(19.5f * s, 52.5f * s)
                lineTo(44.5f * s, 52.5f * s)
                arcTo(
                    rect =
                        androidx.compose.ui.geometry.Rect(
                            34.25f * s,
                            32f * s,
                            54.75f * s,
                            52.5f * s,
                        ),
                    startAngleDegrees = 90f,
                    sweepAngleDegrees = -180f,
                    forceMoveTo = false,
                )
            }
        drawPath(botPath, color = cobalt, style = loopStroke)

        // Inner upper-loop horizontal bus bar
        drawLine(
            color = cobalt,
            start = Offset(24.5f * s, 21.8f * s),
            end = Offset(43.5f * s, 21.8f * s),
            strokeWidth = 4.6f * s,
            cap = StrokeCap.Round,
        )

        // Middle ice-white tapered bus trace
        val midPath =
            Path().apply {
                moveTo(19.5f * s, 28.8f * s)
                lineTo(44f * s, 28.8f * s)
                quadraticTo(49.5f * s, 28.8f * s, 53.5f * s, 32f * s)
                quadraticTo(49.5f * s, 35.2f * s, 44f * s, 35.2f * s)
                lineTo(19.5f * s, 35.2f * s)
                close()
            }
        drawPath(midPath, color = ice)

        // Three hollow circular terminal pin nodes (100% transparent centers)
        drawCircle(
            color = cobalt,
            radius = 5.6f * s,
            center = Offset(13.5f * s, 11.5f * s),
            style = ringStroke,
        )
        drawCircle(
            color = ice,
            radius = 5.6f * s,
            center = Offset(13.5f * s, 32f * s),
            style = ringStroke,
        )
        drawCircle(
            color = cobalt,
            radius = 5.6f * s,
            center = Offset(13.5f * s, 52.5f * s),
            style = ringStroke,
        )
    }
}
