package com.usbanywhere.catalog

enum class UsbCategory(
    val title: String,
    val emoji: String,
    val badgeColorHex: Long,
    val filterKey: String,
) {
    ALL("All", "", 0xFF94A3B8, "all"),
    CONTROLLER("Gamepad", "", 0xFF60A5FA, "controller"),
    STEERING_WHEEL("Wheel", "", 0xFF38BDF8, "wheel"),
    MOUSE("Mouse", "", 0xFF94A3B8, "mouse"),
    KEYBOARD("Keyboard", "", 0xFFCBD5E1, "keyboard"),
    CAMERA("Camera", "", 0xFFA78BFA, "camera"),
    PRINTER_3D("3D Printer", "", 0xFFF59E0B, "serial"),
    AUDIO("Audio", "", 0xFF34D399, "audio"),
    STORAGE("Storage", "", 0xFFF59E0B, "storage"),
    GENERIC("USB", "", 0xFF94A3B8, "generic"),
}

data class DeviceIdentity(
    val productName: String,
    val vendorName: String,
    val category: UsbCategory,
) {
    val fullDisplayName: String
        get() =
            if (
                vendorName.isNotBlank() &&
                    vendorName != "Generic" &&
                    !productName.contains(vendorName, ignoreCase = true)
            ) {
                "$vendorName $productName"
            } else {
                productName
            }
}
