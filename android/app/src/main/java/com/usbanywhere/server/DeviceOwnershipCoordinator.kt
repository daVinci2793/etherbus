package com.usbanywhere.server

import java.util.Locale
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.TimeUnit
import java.util.concurrent.locks.ReentrantLock
import kotlin.concurrent.withLock

enum class ExclusiveOwnerKind {
    RAW_USBIP,
    GAMEPAD_SLOT,
}

internal data class DeviceOwnerRecord<Conn>(
    val busId: String,
    val connection: Conn,
    val identity: String,
    val hardwareId: String,
    val ownerKind: ExclusiveOwnerKind,
    val requestClose: () -> Unit,
)

/**
 * Thread-safe exclusive ownership coordinator shared between raw USB/IP workers and persistent
 * gamepad slot streams. Enforces atomic gamepad claim preemption and bounded release waiting.
 */
internal class DeviceOwnershipCoordinator<Conn : Any> {

    private val lock = ReentrantLock()
    private val stateChanged = lock.newCondition()
    private val activeOwners = mutableMapOf<String, DeviceOwnerRecord<Conn>>()
    private val reservingBusIds = mutableSetOf<String>()
    private var gamepadClaimedHardwareIds: Set<String> = emptySet()
    private var claimedGeneration: Long = 0L
    private val releaseListeners =
        CopyOnWriteArrayList<
            (busId: String, hardwareId: String, ownerKind: ExclusiveOwnerKind) -> Unit,
        >()

    private fun normalizeHwId(hardwareId: String): String = hardwareId.trim().lowercase(Locale.US)

    fun addReleaseListener(
        listener: (busId: String, hardwareId: String, ownerKind: ExclusiveOwnerKind) -> Unit,
    ) {
        releaseListeners.add(listener)
    }

    fun removeReleaseListener(
        listener: (busId: String, hardwareId: String, ownerKind: ExclusiveOwnerKind) -> Unit,
    ) {
        releaseListeners.remove(listener)
    }

    fun isClaimedByGamepad(hardwareId: String): Boolean {
        val normalized = normalizeHwId(hardwareId)
        return lock.withLock { normalized in gamepadClaimedHardwareIds }
    }

    /**
     * Atomically updates the set of VID:PID hardware IDs claimed by active persistent gamepad slots
     * and preempts any currently active raw USB/IP owners on matching devices. Stale updates with a
     * lower [generation] are ignored so delayed watchdog expirations cannot erase a newer lease.
     */
    fun updateGamepadClaimedHardwareIds(
        hardwareIds: Set<String>,
        generation: Long? = null,
    ): List<String> {
        val normalized = hardwareIds.map(::normalizeHwId).filter { it.isNotEmpty() }.toSet()
        val toPreempt: List<DeviceOwnerRecord<Conn>> = lock.withLock {
            if (generation != null) {
                if (generation < claimedGeneration) return emptyList()
                claimedGeneration = generation
            }
            gamepadClaimedHardwareIds = normalized
            activeOwners.values.filter {
                it.ownerKind == ExclusiveOwnerKind.RAW_USBIP && it.hardwareId in normalized
            }
        }
        toPreempt.forEach { owner ->
            try {
                owner.requestClose()
            } catch (_: Throwable) {}
        }
        return toPreempt.map { it.busId }
    }

    /**
     * Preempts an active raw USB/IP owner on [busId], if any, by invoking its close callback
     * outside the ownership lock.
     */
    fun preemptRawOwner(busId: String): Boolean {
        val owner =
            lock.withLock {
                activeOwners[busId]?.takeIf { it.ownerKind == ExclusiveOwnerKind.RAW_USBIP }
            } ?: return false
        try {
            owner.requestClose()
        } catch (_: Throwable) {}
        return true
    }

    /** Waits up to [timeoutMs] for [busId] to have no active owner or pending reservation. */
    fun awaitRelease(busId: String, timeoutMs: Long): Boolean {
        if (timeoutMs <= 0L) {
            return lock.withLock {
                !activeOwners.containsKey(busId) && busId !in reservingBusIds
            }
        }
        var remainingNanos = TimeUnit.MILLISECONDS.toNanos(timeoutMs)
        lock.withLock {
            while (activeOwners.containsKey(busId) || busId in reservingBusIds) {
                if (remainingNanos <= 0L) return false
                try {
                    remainingNanos = stateChanged.awaitNanos(remainingNanos)
                } catch (_: InterruptedException) {
                    Thread.currentThread().interrupt()
                    return false
                }
            }
            return true
        }
    }

    /**
     * Atomically acquires exclusive ownership of [busId].
     *
     * - [ExclusiveOwnerKind.RAW_USBIP] is rejected whenever [hardwareId] is claimed by a gamepad
     *   slot, including if a gamepad claim arrives while [openConnection] is executing.
     * - [ExclusiveOwnerKind.GAMEPAD_SLOT] preempts an active [ExclusiveOwnerKind.RAW_USBIP] owner
     *   and waits up to [preemptTimeoutMs] for it to release before retrying acquisition.
     */
    fun tryAcquire(
        busId: String,
        identity: String,
        hardwareId: String,
        ownerKind: ExclusiveOwnerKind,
        requestClose: () -> Unit,
        preemptTimeoutMs: Long = 1_500L,
        openConnection: () -> Conn?,
        onRollback: (Conn) -> Unit = {},
        commitPublish: (publish: () -> Boolean) -> Boolean = { it() },
    ): Conn? {
        val normalizedHw = normalizeHwId(hardwareId)
        var preemptedOnce = false

        while (true) {
            var preemptCallback: (() -> Unit)? = null
            var waitForReservation = false

            lock.withLock {
                if (
                    ownerKind == ExclusiveOwnerKind.RAW_USBIP &&
                        normalizedHw in gamepadClaimedHardwareIds
                ) {
                    return null
                }

                val existing = activeOwners[busId]
                if (existing != null) {
                    if (
                        ownerKind == ExclusiveOwnerKind.GAMEPAD_SLOT &&
                            existing.ownerKind == ExclusiveOwnerKind.RAW_USBIP &&
                            !preemptedOnce
                    ) {
                        preemptedOnce = true
                        preemptCallback = existing.requestClose
                    } else {
                        return null
                    }
                } else if (busId in reservingBusIds) {
                    if (ownerKind == ExclusiveOwnerKind.GAMEPAD_SLOT && !preemptedOnce) {
                        preemptedOnce = true
                        waitForReservation = true
                    } else {
                        return null
                    }
                } else {
                    reservingBusIds.add(busId)
                }
            }

            if (preemptCallback != null) {
                try {
                    preemptCallback.invoke()
                } catch (_: Throwable) {}
                if (!awaitRelease(busId, preemptTimeoutMs)) return null
                continue
            }

            if (waitForReservation) {
                if (!awaitRelease(busId, preemptTimeoutMs)) return null
                continue
            }

            val conn =
                try {
                    openConnection()
                } catch (t: Throwable) {
                    lock.withLock {
                        reservingBusIds.remove(busId)
                        stateChanged.signalAll()
                    }
                    throw t
                }

            if (conn == null) {
                lock.withLock {
                    reservingBusIds.remove(busId)
                    stateChanged.signalAll()
                }
                return null
            }

            var rollback = false
            val publish: () -> Boolean = {
                lock.withLock {
                    if (
                        ownerKind == ExclusiveOwnerKind.RAW_USBIP &&
                            normalizedHw in gamepadClaimedHardwareIds
                    ) {
                        rollback = true
                        false
                    } else {
                        reservingBusIds.remove(busId)
                        activeOwners[busId] =
                            DeviceOwnerRecord(
                                busId = busId,
                                connection = conn,
                                identity = identity,
                                hardwareId = normalizedHw,
                                ownerKind = ownerKind,
                                requestClose = requestClose,
                            )
                        stateChanged.signalAll()
                        true
                    }
                }
            }

            if (!commitPublish(publish)) {
                rollback = true
            }

            if (rollback) {
                try {
                    onRollback(conn)
                } catch (_: Throwable) {} finally {
                    lock.withLock {
                        reservingBusIds.remove(busId)
                        stateChanged.signalAll()
                    }
                }
                return null
            }

            return conn
        }
    }

    fun release(
        busId: String,
        expectedConnection: Conn? = null,
        closeResources: (Conn) -> Unit = {},
    ): DeviceOwnerRecord<Conn>? {
        val removed = lock.withLock {
            val existing = activeOwners[busId] ?: return null
            if (expectedConnection != null && existing.connection !== expectedConnection) {
                return null
            }
            activeOwners.remove(busId)
            reservingBusIds.add(busId)
            existing
        }
        try {
            closeResources(removed.connection)
        } finally {
            lock.withLock {
                reservingBusIds.remove(busId)
                stateChanged.signalAll()
            }
        }
        releaseListeners.forEach { listener ->
            try {
                listener(removed.busId, removed.hardwareId, removed.ownerKind)
            } catch (_: Throwable) {}
        }
        return removed
    }

    fun isAttached(busId: String): Boolean = lock.withLock { activeOwners.containsKey(busId) }

    fun ownerFor(busId: String): DeviceOwnerRecord<Conn>? = lock.withLock { activeOwners[busId] }

    fun allOwners(): List<DeviceOwnerRecord<Conn>> = lock.withLock { activeOwners.values.toList() }

    fun ownersMismatchedIdentity(identities: Map<String, String>): List<DeviceOwnerRecord<Conn>> =
        lock.withLock {
            activeOwners
                .filter { (busId, owner) -> identities[busId] != owner.identity }
                .values
                .toList()
        }
}
