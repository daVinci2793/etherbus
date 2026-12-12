package com.usbanywhere.theme

import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.darkColorScheme
import androidx.compose.runtime.Composable

private val EtherBusColorScheme =
    darkColorScheme(
        primary = NeonCyan,
        onPrimary = ObsidianBg,
        primaryContainer = ObsidianSurfaceElevated,
        onPrimaryContainer = TextPrimary,
        secondary = TextHardware,
        onSecondary = ObsidianBg,
        secondaryContainer = ObsidianSurfaceElevated,
        onSecondaryContainer = TextPrimary,
        tertiary = PhosphorLime,
        onTertiary = ObsidianBg,
        background = ObsidianBg,
        onBackground = TextPrimary,
        surface = ObsidianSurface,
        onSurface = TextPrimary,
        surfaceVariant = ObsidianSurfaceElevated,
        onSurfaceVariant = TextSecondary,
        surfaceContainer = ObsidianSurface,
        surfaceContainerHigh = ObsidianSurfaceElevated,
        surfaceContainerHighest = ObsidianSurfaceElevated,
        outline = TextSecondary,
        outlineVariant = ObsidianBorder,
        error = AccentError,
    )

@Composable
fun EtherBusTheme(content: @Composable () -> Unit) {
    MaterialTheme(colorScheme = EtherBusColorScheme, typography = Typography, content = content)
}
