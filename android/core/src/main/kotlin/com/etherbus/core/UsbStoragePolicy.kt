package com.etherbus.core

data class UsbExportDecision(
    val allowedDefaultShare: Boolean,
    val allowRemoteBind: Boolean,
    val reason: String,
)

data class UsbShareSelection(
    val identity: String,
    val shared: Boolean,
    val localStorageOptIn: Boolean = false,
    val serialKnown: Boolean = true,
    val explicitOverride: Boolean = false,
)

/**
 * Pure JVM enforcement of Constitution Article III.1 (Adopted Storage & Mass Storage protection).
 */
object UsbStoragePolicy {
    const val USB_CLASS_MASS_STORAGE = 0x08

    fun resolveSelection(
        identity: String,
        isStorage: Boolean,
        previous: UsbShareSelection?,
        rememberedShared: Boolean?,
        serialKnown: Boolean = true,
    ): UsbShareSelection {
        if (previous == null || previous.identity != identity) {
            return UsbShareSelection(
                identity = identity,
                shared = !isStorage && rememberedShared != false,
                localStorageOptIn = false,
                serialKnown = serialKnown,
                explicitOverride = false,
            )
        }
        if (!previous.serialKnown && serialKnown) {
            if (previous.explicitOverride) {
                return previous.copy(serialKnown = true)
            }
            return UsbShareSelection(
                identity = identity,
                shared = !isStorage && rememberedShared != false,
                localStorageOptIn = false,
                serialKnown = true,
                explicitOverride = false,
            )
        }
        return previous
    }

    fun changeSelection(
        current: UsbShareSelection,
        isStorage: Boolean,
        shared: Boolean,
        locallyRequested: Boolean,
    ): UsbShareSelection? {
        if (shared && isStorage && !locallyRequested && !current.localStorageOptIn) return null
        return current.copy(
            shared = shared,
            localStorageOptIn =
                shared && isStorage && (locallyRequested || current.localStorageOptIn),
            explicitOverride = true,
        )
    }

    fun evaluateExportPolicy(
        usbDeviceClass: Int,
        interfaceClasses: List<Int>,
        isCatalogStorage: Boolean,
        isLocallyShared: Boolean,
    ): UsbExportDecision {
        val isStorage =
            isCatalogStorage ||
                usbDeviceClass == USB_CLASS_MASS_STORAGE ||
                interfaceClasses.any { it == USB_CLASS_MASS_STORAGE }

        if (!isStorage) {
            return UsbExportDecision(
                allowedDefaultShare = true,
                allowRemoteBind = true,
                reason = "Non-storage peripheral eligible for default sharing.",
            )
        }

        return UsbExportDecision(
            allowedDefaultShare = false,
            allowRemoteBind = isLocallyShared,
            reason =
                if (isLocallyShared) {
                    "Storage device explicitly opted in locally on host."
                } else {
                    "Storage device blocked by fail-closed Adopted Storage policy (Article III.1)."
                },
        )
    }
}
