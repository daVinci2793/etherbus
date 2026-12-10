package com.usbanywhere.server

import java.util.Locale

enum class GamepadLeaseStatus {
    IDLE,
    SYNCED,
    EXPIRED
}

enum class SlotStreamStatus {
    WAITING_FOR_CONTROLLER,
    STREAMING,
    MISSING_PERMISSION
}

data class BoundGamepadSlotSpec(
    val slotIndex: Int,
    val hardwareId: String,
    val label: String,
    val profile: String,
    val serial: String? = null
)

data class AttachedUsbIdentity(
    val deviceKey: String,
    val hardwareId: String,
    val serial: String?
)

data class DeviceMatchResult(
    val matchedByDeviceKey: Map<String, BoundGamepadSlotSpec>,
    val ambiguousHardwareIds: Set<String>
)

data class SlotRuntimeTelemetry(
    val spec: BoundGamepadSlotSpec,
    val status: SlotStreamStatus = SlotStreamStatus.WAITING_FOR_CONTROLLER,
    val deviceName: String? = null,
    val packetsPerSecond: Int = 0,
    val activeButtons: Int = 0,
    val leftStickX: Short = 0,
    val leftStickY: Short = 0,
    val rightStickX: Short = 0,
    val rightStickY: Short = 0,
    val leftTrigger: Int = 0,
    val rightTrigger: Int = 0,
    val rumbleLarge: Int = 0,
    val rumbleSmall: Int = 0
)

data class GamepadLeaseSnapshot(
    val status: GamepadLeaseStatus = GamepadLeaseStatus.IDLE,
    val hostIp: String? = null,
    val udpPort: Int = GamepadUdpBridge.DEFAULT_UDP_PORT,
    val configHash: String = "",
    val leaseExpiresAtMs: Long = 0L,
    val lastSyncedAtMs: Long = 0L,
    val slots: List<SlotRuntimeTelemetry> = emptyList()
)

enum class LeaseApplyAction {
    NOOP_RENEW,
    RECONFIGURE,
    CLEAR
}

data class LeaseApplyResult(
    val action: LeaseApplyAction,
    val nextSnapshot: GamepadLeaseSnapshot
)

data class LeaseExpiryResult(
    val expired: Boolean,
    val nextSnapshot: GamepadLeaseSnapshot
)

/**
 * Pure, side-effect-free state reducer for authoritative PC-to-Android gamepad slot leases.
 * Guarantees idempotent zero-stutter renewals when configHash is unchanged and clean USB release
 * when the authoritative gaming PC goes offline past the lease TTL.
 */
object GamepadLeaseReducer {
    const val MIN_LEASE_TTL_MS = 10_000L
    const val MAX_LEASE_TTL_MS = 120_000L
    const val DEFAULT_LEASE_TTL_MS = 35_000L

    fun applyLease(
        current: GamepadLeaseSnapshot,
        targetIp: String,
        udpPort: Int,
        configHash: String,
        leaseTtlMs: Long,
        bindings: List<BoundGamepadSlotSpec>,
        nowMs: Long
    ): LeaseApplyResult {
        val cleanIp = targetIp.trim()
        val normalizedBindings = bindings
            .filter { it.slotIndex in 1..4 && it.hardwareId.isNotBlank() }
            .map {
                it.copy(
                    hardwareId = it.hardwareId.trim().lowercase(Locale.US),
                    label = it.label.trim().ifEmpty { "Virtual Pad ${it.slotIndex}" },
                    profile = it.profile.trim().ifEmpty { "Xbox360" }
                )
            }
            .sortedBy { it.slotIndex }

        if (cleanIp.isEmpty() || normalizedBindings.isEmpty()) {
            return LeaseApplyResult(
                action = LeaseApplyAction.CLEAR,
                nextSnapshot = GamepadLeaseSnapshot(
                    status = GamepadLeaseStatus.IDLE,
                    hostIp = null,
                    udpPort = GamepadUdpBridge.DEFAULT_UDP_PORT,
                    configHash = "",
                    leaseExpiresAtMs = 0L,
                    lastSyncedAtMs = nowMs,
                    slots = emptyList()
                )
            )
        }

        val clampedTtl = leaseTtlMs.coerceIn(MIN_LEASE_TTL_MS, MAX_LEASE_TTL_MS)
        val expiresAt = nowMs + clampedTtl

        val isSameConfig = current.status == GamepadLeaseStatus.SYNCED &&
            current.hostIp == cleanIp &&
            current.udpPort == udpPort &&
            configHash.isNotEmpty() &&
            current.configHash == configHash

        if (isSameConfig) {
            return LeaseApplyResult(
                action = LeaseApplyAction.NOOP_RENEW,
                nextSnapshot = current.copy(
                    leaseExpiresAtMs = expiresAt,
                    lastSyncedAtMs = nowMs
                )
            )
        }

        val nextSlots = normalizedBindings.map { spec ->
            SlotRuntimeTelemetry(spec = spec, status = SlotStreamStatus.WAITING_FOR_CONTROLLER)
        }

        return LeaseApplyResult(
            action = LeaseApplyAction.RECONFIGURE,
            nextSnapshot = GamepadLeaseSnapshot(
                status = GamepadLeaseStatus.SYNCED,
                hostIp = cleanIp,
                udpPort = udpPort,
                configHash = configHash,
                leaseExpiresAtMs = expiresAt,
                lastSyncedAtMs = nowMs,
                slots = nextSlots
            )
        )
    }

    fun tickExpiry(current: GamepadLeaseSnapshot, nowMs: Long): LeaseExpiryResult {
        if (current.status == GamepadLeaseStatus.SYNCED &&
            current.leaseExpiresAtMs > 0L &&
            nowMs >= current.leaseExpiresAtMs
        ) {
            return LeaseExpiryResult(
                expired = true,
                nextSnapshot = current.copy(
                    status = GamepadLeaseStatus.EXPIRED,
                    configHash = "",
                    leaseExpiresAtMs = 0L,
                    slots = emptyList()
                )
            )
        }
        return LeaseExpiryResult(expired = false, nextSnapshot = current)
    }

    /**
     * Pure deterministic matcher for bound gamepad slots against attached USB devices (FR-010).
     * - If a slot specifies a serial, matches only exact (hardwareId, serial).
     * - If a slot omits serial, requires a single unambiguous device for that hardwareId;
     *   if 2+ identical controllers share the same hardwareId without serials, flags ambiguity
     *   rather than silently misassigning players.
     */
    fun matchBoundDevices(
        bindings: List<BoundGamepadSlotSpec>,
        attached: List<AttachedUsbIdentity>
    ): DeviceMatchResult {
        val matched = mutableMapOf<String, BoundGamepadSlotSpec>()
        val ambiguous = mutableSetOf<String>()
        val claimedKeys = mutableSetOf<String>()

        // Pass 1: exact (hardwareId, serial) bindings take priority
        for (spec in bindings.filter { !it.serial.isNullOrBlank() }.sortedBy { it.slotIndex }) {
            val hw = spec.hardwareId.trim().lowercase(Locale.US)
            val ser = spec.serial!!.trim()
            val hit = attached.firstOrNull {
                it.deviceKey !in claimedKeys &&
                    it.hardwareId.equals(hw, ignoreCase = true) &&
                    it.serial?.trim().equals(ser, ignoreCase = true)
            }
            if (hit != null) {
                matched[hit.deviceKey] = spec
                claimedKeys.add(hit.deviceKey)
            }
        }

        // Pass 2: hardwareId-only bindings fail closed on ambiguity
        for (spec in bindings.filter { it.serial.isNullOrBlank() }.sortedBy { it.slotIndex }) {
            val hw = spec.hardwareId.trim().lowercase(Locale.US)
            val candidates = attached.filter {
                it.deviceKey !in claimedKeys && it.hardwareId.equals(hw, ignoreCase = true)
            }
            if (candidates.size == 1) {
                matched[candidates[0].deviceKey] = spec
                claimedKeys.add(candidates[0].deviceKey)
            } else if (candidates.size > 1) {
                ambiguous.add(hw)
            }
        }

        return DeviceMatchResult(matched, ambiguous)
    }
}
