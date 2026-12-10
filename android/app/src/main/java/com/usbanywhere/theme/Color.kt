package com.usbanywhere.theme

import androidx.compose.ui.graphics.Color

// ============================================================================
// OBSIDIAN PRECISION DESIGN SYSTEM TOKENS (v3.2.0)
// Minimalist developer-grade monochrome with Electric Acid/Phosphor Lime accent
// ============================================================================

val ObsidianBg = Color(0xFF0F1117)              // Deep slate canvas
val ObsidianSurface = Color(0xFF171B24)         // Primary card surface
val ObsidianSurfaceElevated = Color(0xFF1D2230) // Topbars / navigation rail
val ObsidianBorder = Color(0xFF2A3142)          // Crisp 1px boundary
val ObsidianBorderFocused = Color(0xFF60A5FA)   // High-contrast blue highlight
val PhosphorLime = Color(0xFF22C55E)            // Semantic emerald active accent
val PhosphorLimeMuted = Color(0xFF16A34A)
val TextPrimary = Color(0xFFF1F5F9)             // Sharp slate-white text
val TextSecondary = Color(0xFF94A3B8)           // Secondary muted text
val TextHardware = Color(0xFFCBD5E1)            // Monospace hardware IDs

val AccentWarning = Color(0xFFF59E0B)           // Amber warning
val AccentError = Color(0xFFEF4444)             // Crisp ruby error / stop

// Compatibility Aliases for seamless ecosystem upgrade:
val DeepDarkBg = ObsidianBg
val SurfaceDark = ObsidianSurface
val CardBorder = ObsidianBorder
val NeonGreen = PhosphorLime
val NeonCyan = Color(0xFF60A5FA)
val ElectricBlue = Color(0xFF3B82F6)

val Purple80 = PhosphorLime
val PurpleGrey80 = TextHardware
val Pink80 = PhosphorLimeMuted

val Purple40 = PhosphorLime
val PurpleGrey40 = TextSecondary
val Pink40 = PhosphorLime
