package com.usbanywhere.server

import android.content.Context
import android.hardware.usb.UsbConstants
import android.hardware.usb.UsbDevice
import android.hardware.usb.UsbDeviceConnection
import android.hardware.usb.UsbEndpoint
import android.hardware.usb.UsbInterface
import android.hardware.usb.UsbManager
import android.os.SystemClock
import android.util.Log
import java.net.InetAddress
import java.security.SecureRandom
import java.util.Locale
import java.util.concurrent.ConcurrentHashMap
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

data class DecodedXInputReport(
    val buttons: Int,
    val leftTrigger: Int,
    val rightTrigger: Int,
    val leftStickX: Short,
    val leftStickY: Short,
    val rightStickX: Short,
    val rightStickY: Short,
)

/**
 * Manages live USB-to-UDP streaming for physical gamepads bound to EtherBus Persistent Virtual
 * Gamepad Slots. Reads 20-byte XInput USB interrupt IN reports directly via UsbManager (bypassing
 * Android InputManager so it keeps working while Moonlight occupies the foreground, FR-011),
 * streams HMAC-SHA256 authenticated frames to UDP 3245, and delivers verified reverse rumble back
 * to the USB interrupt OUT endpoint (FR-009).
 */
class UsbGamepadStreamManager(
    private val context: Context,
    private val hostManager: UsbHostManager = UsbHostManager.get(context),
) {

    companion object {
        private const val TAG = "UsbGamepadStream"
        private const val HEARTBEAT_INTERVAL_MS = 100L
        private const val RUMBLE_WATCHDOG_TIMEOUT_MS = 500L
        private const val UI_TELEMETRY_INTERVAL_MS = 66L // ~15 Hz smooth TV UI updates
        internal const val FAST_ERROR_THRESHOLD_MS = 10L
        internal const val FAST_ERROR_BACKOFF_MS = 15L

        internal fun shouldBackoffAfterReadFailure(readResult: Int, elapsedMs: Long): Boolean =
            readResult <= 0 && elapsedMs < FAST_ERROR_THRESHOLD_MS

        private val _leaseState = MutableStateFlow(GamepadLeaseSnapshot())
        val leaseState: StateFlow<GamepadLeaseSnapshot> = _leaseState.asStateFlow()

        /**
         * Returns the PC-assigned slot index (1..4) if this VID:PID is currently claimed by an
         * active lease.
         */
        fun getBoundSlotForHardwareId(vidHex: String, pidHex: String): Int? {
            val snap = _leaseState.value
            if (snap.status != GamepadLeaseStatus.SYNCED) return null
            val key = "${vidHex.lowercase(Locale.US)}:${pidHex.lowercase(Locale.US)}"
            return snap.slots.firstOrNull { it.spec.hardwareId == key }?.spec?.slotIndex
        }

        /**
         * Pure parser for standard 20-byte XInput USB interrupt IN reports: [0]=0x00, [1]=0x14,
         * [2]=dpad/start/back/sticks, [3]=lb/rb/guide/a/b/x/y, [4]=LT, [5]=RT, [6..7]=LX,
         * [8..9]=LY, [10..11]=RX, [12..13]=RY. Maps buttons into EtherBus's canonical bitmask
         * matching Windows/Linux backends.
         */
        fun parseXInputReport(data: ByteArray, length: Int): DecodedXInputReport? =
            com.etherbus.core.XInputReportParser.parse(data, length)?.let {
                DecodedXInputReport(
                    it.buttons,
                    it.leftTrigger,
                    it.rightTrigger,
                    it.leftStickX,
                    it.leftStickY,
                    it.rightStickX,
                    it.rightStickY,
                )
            }
    }

    private var scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val slotBindings = ConcurrentHashMap<Int, BoundGamepadSlotSpec>()
    private var leaseWatchdogJob: Job? = null
    private var releaseListenerRegistered = false

    private val orchestrator =
        GamepadStreamOrchestrator(
            scopeProvider = { scope },
            onReconcile = { orch -> reconcileDevicesNow(orch) },
        )

    private val deviceReleaseListener: (String, String, ExclusiveOwnerKind) -> Unit =
        { _, hardwareId, _ ->
            if (slotBindings.values.any { it.hardwareId.equals(hardwareId, ignoreCase = true) }) {
                orchestrator.requestReconcile()
            }
        }

    @Volatile private var targetHost: InetAddress? = null
    @Volatile private var targetPort: Int = GamepadUdpBridge.DEFAULT_UDP_PORT
    @Volatile private var sharedKey: ByteArray? = null
    private var leaseOwnerId: String? = null
    private var leaseGeneration: Long = 0L

    private fun ensureReleaseListenerRegistered() {
        if (!releaseListenerRegistered) {
            hostManager.addDeviceReleaseListener(deviceReleaseListener)
            releaseListenerRegistered = true
        }
    }

    fun isHardwareIdBound(vidHex: String, pidHex: String): Boolean {
        val key = "${vidHex.lowercase(Locale.US)}:${pidHex.lowercase(Locale.US)}"
        return slotBindings.values.any { it.hardwareId.equals(key, ignoreCase = true) }
    }

    fun applySlotBindings(
        ownerId: String,
        targetIp: String,
        udpPort: Int,
        key: ByteArray,
        configHash: String,
        leaseTtlMs: Long,
        bindings: List<BoundGamepadSlotSpec>,
    ) {
        val claimedHardwareIds: Set<String>
        val shouldReconcile: Boolean
        val claimGen: Long
        synchronized(this) {
            require(leaseOwnerId == null || leaseOwnerId == ownerId || slotBindings.isEmpty()) {
                "Another paired PC owns the active lease"
            }
            if (!scope.isActive) scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
            ensureReleaseListenerRegistered()
            leaseGeneration += 1L
            claimGen = leaseGeneration

            val nowMs = SystemClock.elapsedRealtime()
            val effectiveBindings = if (key.size == 32) bindings else emptyList()
            val decision =
                GamepadLeaseReducer.applyLease(
                    current = _leaseState.value,
                    targetIp = targetIp,
                    udpPort = udpPort,
                    configHash = configHash,
                    leaseTtlMs = leaseTtlMs,
                    bindings = effectiveBindings,
                    nowMs = nowMs,
                )
            _leaseState.value = decision.nextSnapshot
            leaseOwnerId = if (effectiveBindings.isEmpty()) null else ownerId

            when (decision.action) {
                LeaseApplyAction.NOOP_RENEW -> {
                    if (slotBindings.isNotEmpty() && targetHost != null && sharedKey != null) {
                        // Zero-stutter idempotent lease renewal: keep active USB streams untouched
                        claimedHardwareIds = slotBindings.values.map { it.hardwareId }.toSet()
                        shouldReconcile = true
                    } else {
                        // Fresh manager instance after Android service restart: reconfigure
                        orchestrator.stopAllStreams()
                        slotBindings.clear()
                        targetHost = InetAddress.getByName(targetIp.trim())
                        targetPort = udpPort
                        sharedKey = key.copyOf()
                        for (slot in decision.nextSnapshot.slots) {
                            slotBindings[slot.spec.slotIndex] = slot.spec
                        }
                        ensureLeaseWatchdogRunning()
                        claimedHardwareIds = slotBindings.values.map { it.hardwareId }.toSet()
                        shouldReconcile = true
                    }
                }
                LeaseApplyAction.CLEAR -> {
                    orchestrator.stopAllStreams()
                    slotBindings.clear()
                    targetHost = null
                    sharedKey = null
                    leaseOwnerId = null
                    claimedHardwareIds = emptySet()
                    shouldReconcile = false
                    Log.i(TAG, "Cleared all persistent gamepad slot bindings.")
                }
                LeaseApplyAction.RECONFIGURE -> {
                    orchestrator.stopAllStreams()
                    slotBindings.clear()
                    targetHost = InetAddress.getByName(targetIp.trim())
                    targetPort = udpPort
                    sharedKey = key.copyOf()
                    leaseOwnerId = ownerId
                    for (slot in decision.nextSnapshot.slots) {
                        slotBindings[slot.spec.slotIndex] = slot.spec
                    }
                    ensureLeaseWatchdogRunning()
                    claimedHardwareIds = slotBindings.values.map { it.hardwareId }.toSet()
                    shouldReconcile = true
                    Log.i(
                        TAG,
                        "Applied ${slotBindings.size} persistent gamepad slot binding(s) -> $targetIp:$udpPort (ttl=${leaseTtlMs}ms)",
                    )
                }
            }
        }

        // Update atomic gamepad hardware claims and preempt any conflicting raw USB/IP owners
        // outside this manager's lock before scheduling stream reconciliation.
        hostManager.updateGamepadClaimedHardwareIds(claimedHardwareIds, claimGen)
        if (shouldReconcile) {
            orchestrator.requestReconcile()
        }
    }

    fun releaseController(ownerId: String) {
        val claimGen =
            synchronized(this) {
                if (leaseOwnerId != ownerId) return
                orchestrator.stopAllStreams()
                slotBindings.clear()
                targetHost = null
                sharedKey = null
                leaseOwnerId = null
                _leaseState.value = GamepadLeaseSnapshot()
                leaseGeneration += 1L
                leaseGeneration
            }
        hostManager.updateGamepadClaimedHardwareIds(emptySet(), claimGen)
    }

    private fun ensureLeaseWatchdogRunning() {
        if (leaseWatchdogJob?.isActive == true) return
        leaseWatchdogJob = scope.launch {
            while (isActive) {
                delay(2000L)
                val expiredGen: Long? =
                    synchronized(this@UsbGamepadStreamManager) {
                        val res =
                            GamepadLeaseReducer.tickExpiry(
                                _leaseState.value,
                                SystemClock.elapsedRealtime(),
                            )
                        if (res.expired) {
                            Log.w(
                                TAG,
                                "Authoritative PC lease expired; releasing claimed USB gamepads.",
                            )
                            orchestrator.stopAllStreams()
                            slotBindings.clear()
                            targetHost = null
                            sharedKey = null
                            leaseOwnerId = null
                            _leaseState.value = res.nextSnapshot
                            leaseGeneration += 1L
                            leaseGeneration
                        } else {
                            null
                        }
                    }
                if (expiredGen != null) {
                    hostManager.updateGamepadClaimedHardwareIds(emptySet(), expiredGen)
                }
            }
        }
    }

    private fun updateSlotTelemetry(
        slotIndex: Int,
        transform: (SlotRuntimeTelemetry) -> SlotRuntimeTelemetry,
    ) {
        _leaseState.update { snap ->
            snap.copy(
                slots =
                    snap.slots.map { if (it.spec.slotIndex == slotIndex) transform(it) else it },
            )
        }
    }

    fun reconcileDevices() {
        orchestrator.requestReconcile()
    }

    @Synchronized
    private fun reconcileDevicesNow(orch: GamepadStreamOrchestrator) {
        val host = targetHost ?: return
        val key = sharedKey ?: return
        if (slotBindings.isEmpty()) return

        val usbManager = context.getSystemService(Context.USB_SERVICE) as? UsbManager ?: return
        val devicesByKey = mutableMapOf<String, UsbDevice>()
        val attachedIdentities = mutableListOf<AttachedUsbIdentity>()
        for (dev in usbManager.deviceList.values) {
            val hw = String.format(Locale.US, "%04x:%04x", dev.vendorId, dev.productId)
            val ser =
                try {
                    if (usbManager.hasPermission(dev)) dev.serialNumber else null
                } catch (_: Exception) {
                    null
                }
            devicesByKey[dev.deviceName] = dev
            attachedIdentities.add(AttachedUsbIdentity(dev.deviceName, hw, ser))
        }

        val matchRes =
            GamepadLeaseReducer.matchBoundDevices(slotBindings.values.toList(), attachedIdentities)
        for (ambHw in matchRes.ambiguousHardwareIds) {
            Log.w(
                TAG,
                "Ambiguous identical controllers detected for $ambHw without distinguishing serials; refusing automatic bind (FR-010).",
            )
        }

        // Stop streams for detached, unbound, or ambiguous devices
        for (devKey in orch.activeStreamKeys()) {
            if (!matchRes.matchedByDeviceKey.containsKey(devKey)) {
                orch.cancelStream(devKey)
            }
        }

        // Start streams for newly matched bound devices
        for ((devKey, spec) in matchRes.matchedByDeviceKey) {
            if (orch.hasActiveStream(devKey)) continue
            val dev = devicesByKey[devKey] ?: continue
            val friendlyName =
                try {
                    dev.productName?.takeIf { it.isNotBlank() }
                } catch (_: Exception) {
                    null
                }
            if (!usbManager.hasPermission(dev)) {
                Log.w(
                    TAG,
                    "Missing USB permission for bound gamepad ${spec.hardwareId} (slot ${spec.slotIndex}); waiting for permission.",
                )
                updateSlotTelemetry(spec.slotIndex) {
                    it.copy(
                        status = SlotStreamStatus.MISSING_PERMISSION,
                        deviceName = friendlyName,
                        packetsPerSecond = 0,
                    )
                }
                continue
            }
            val job =
                scope.launch(start = CoroutineStart.LAZY) {
                    runDeviceStreamLoop(
                        usbManager,
                        dev,
                        devKey,
                        friendlyName,
                        spec.slotIndex,
                        host,
                        targetPort,
                        key,
                    )
                }
            orch.registerStream(devKey, job)
            job.start()
        }
    }

    private fun findGamepadEndpoints(
        device: UsbDevice,
    ): Triple<UsbInterface, UsbEndpoint, UsbEndpoint?>? {
        for (i in 0 until device.interfaceCount) {
            val iface = device.getInterface(i)
            // Only claim standard USB XInput interfaces (Class=255, Subclass=93, Protocol=1)
            // so non-XInput HID/audio/keyboard interfaces are never misclaimed or sent Xbox 360 LED
            // packets.
            if (
                iface.interfaceClass != 255 ||
                    iface.interfaceSubclass != 93 ||
                    iface.interfaceProtocol != 1
            ) {
                continue
            }
            var epIn: UsbEndpoint? = null
            var epOut: UsbEndpoint? = null
            for (e in 0 until iface.endpointCount) {
                val ep = iface.getEndpoint(e)
                if (ep.type == UsbConstants.USB_ENDPOINT_XFER_INT) {
                    if (ep.direction == UsbConstants.USB_DIR_IN && epIn == null) epIn = ep
                    if (ep.direction == UsbConstants.USB_DIR_OUT && epOut == null) epOut = ep
                }
            }
            if (epIn != null) return Triple(iface, epIn, epOut)
        }
        return null
    }

    private suspend fun runDeviceStreamLoop(
        usbManager: UsbManager,
        device: UsbDevice,
        deviceKey: String,
        friendlyName: String?,
        slotIndex: Int,
        host: InetAddress,
        port: Int,
        key: ByteArray,
    ) {
        val myJob = currentCoroutineContext()[Job]
        val busId = UsbHostManager.busIdFor(device.deviceName, device.deviceId)
        var conn: UsbDeviceConnection? = null
        var claimedIface: UsbInterface? = null
        var epOutRef: UsbEndpoint? = null
        var bridge: GamepadUdpBridge? = null
        var rumbleJob: Job? = null
        var streamStarted = false

        try {
            val found = findGamepadEndpoints(device)
            if (found == null) {
                Log.w(TAG, "No interrupt IN endpoint found on $deviceKey (slot $slotIndex).")
                return
            }
            val (iface, epIn, epOut) = found
            epOutRef = epOut
            val expected =
                hostManager.exportedDevices().find {
                    it.busId == busId &&
                        it.vendorId == device.vendorId &&
                        it.productId == device.productId
                } ?: return
            conn =
                hostManager.tryAcquireExclusiveDevice(
                    expected = expected,
                    requestClose = { myJob?.cancel() },
                    claimAllInterfaces = false,
                    ownerKind = ExclusiveOwnerKind.GAMEPAD_SLOT,
                ) ?: return
            if (!conn.claimInterface(iface, true)) {
                return
            }
            claimedIface = iface
            streamStarted = true

            val sessionEpoch = SecureRandom().nextLong()
            val udpBridge = GamepadUdpBridge(host, port, key, sessionEpoch)
            bridge = udpBridge

            updateSlotTelemetry(slotIndex) {
                it.copy(status = SlotStreamStatus.STREAMING, deviceName = friendlyName)
            }

            var lastState = DecodedXInputReport(0, 0, 0, 0, 0, 0, 0)
            var lastSentMs = 0L
            var lastUiPushMs = 0L
            var windowPackets = 0
            var windowStartMs = SystemClock.elapsedRealtime()
            var currentPps = 0

            // Companion reverse rumble receiver coroutine with monotonic seq/epoch + timeout
            // shutoff (FR-009)
            rumbleJob =
                CoroutineScope(currentCoroutineContext()).launch {
                    var lastRumbleSeq = 0
                    var rumbleActive = false
                    var lastRumbleRxMs = 0L
                    while (isActive) {
                        val rumble = udpBridge.receiveRumble(timeoutMs = 100)
                        val now = SystemClock.elapsedRealtime()
                        if (
                            rumble != null &&
                                rumble.slotIndex == slotIndex &&
                                rumble.sessionEpoch == sessionEpoch &&
                                Integer.compareUnsigned(rumble.sequenceNumber, lastRumbleSeq) > 0
                        ) {
                            lastRumbleSeq = rumble.sequenceNumber
                            lastRumbleRxMs = now
                            rumbleActive = rumble.largeMotor > 0 || rumble.smallMotor > 0
                            if (epOut != null) {
                                val report =
                                    GamepadUdpBridge.buildXInputRumbleReport(
                                        rumble.largeMotor,
                                        rumble.smallMotor,
                                    )
                                conn.bulkTransfer(epOut, report, report.size, 25)
                            }
                            updateSlotTelemetry(slotIndex) {
                                it.copy(
                                    rumbleLarge = rumble.largeMotor,
                                    rumbleSmall = rumble.smallMotor,
                                )
                            }
                        } else if (
                            rumbleActive && now - lastRumbleRxMs >= RUMBLE_WATCHDOG_TIMEOUT_MS
                        ) {
                            rumbleActive = false
                            if (epOut != null) {
                                val zero = GamepadUdpBridge.buildXInputRumbleReport(0, 0)
                                conn.bulkTransfer(epOut, zero, zero.size, 25)
                            }
                            updateSlotTelemetry(slotIndex) {
                                it.copy(rumbleLarge = 0, rumbleSmall = 0)
                            }
                        }
                    }
                }

            // Wake XInput dongles (like 8BitDo) after detaching kernel xpad by sending the standard
            // Xbox 360 LED-on packet
            if (epOut != null) {
                val ledPattern =
                    (0x05 + slotIndex).toByte() // 0x06=P1, 0x07=P2, 0x08=P3, 0x09=P4 solid LED
                val initLed = byteArrayOf(0x01, 0x03, ledPattern)
                val ledRes = conn.bulkTransfer(epOut, initLed, initLed.size, 50)
                Log.i(TAG, "Sent XInput LED init to $deviceKey (slot $slotIndex): res=$ledRes")
            }

            Log.i(
                TAG,
                "Started live UDP gamepad stream: $deviceKey -> Slot $slotIndex ($host:$port) iface=${iface.id} epIn=0x${epIn.address.toString(16)}",
            )
            val buf = ByteArray(maxOf(epIn.maxPacketSize, 32))
            var loggedFirstRead = false
            var loggedFirstTimeout = false
            var consecutiveReadErrors = 0
            while (currentCoroutineContext().isActive) {
                val readStartMs = SystemClock.elapsedRealtime()
                val read = conn.bulkTransfer(epIn, buf, buf.size, 50)
                val now = SystemClock.elapsedRealtime()
                if (read > 0) {
                    consecutiveReadErrors = 0
                    if (!loggedFirstRead) {
                        loggedFirstRead = true
                        val hex = buf.take(minOf(read, 20)).joinToString(" ") { "%02X".format(it) }
                        Log.i(TAG, "First USB IN report on $deviceKey (len=$read): $hex")
                    }
                    val parsed = parseXInputReport(buf, read)
                    if (parsed != null) {
                        lastState = parsed
                        udpBridge.sendState(
                            slotIndex,
                            parsed.buttons,
                            parsed.leftTrigger,
                            parsed.rightTrigger,
                            parsed.leftStickX,
                            parsed.leftStickY,
                            parsed.rightStickX,
                            parsed.rightStickY,
                            isHeartbeat = false,
                        )
                        lastSentMs = now
                        windowPackets += 1
                    }
                } else {
                    consecutiveReadErrors++
                    val fastError = shouldBackoffAfterReadFailure(read, now - readStartMs)
                    if (!loggedFirstTimeout) {
                        loggedFirstTimeout = true
                        Log.i(
                            TAG,
                            "USB IN read returned $read on $deviceKey (slot $slotIndex); waiting for controller reports...",
                        )
                    }
                    // Verify physical USB device is still enumerated; if absent, break immediately
                    // to neutralize inputs
                    if (
                        (fastError || consecutiveReadErrors % 10 == 0) &&
                            !usbManager.deviceList.containsKey(device.deviceName)
                    ) {
                        Log.w(
                            TAG,
                            "USB device $deviceKey detached during read loop; neutralizing slot $slotIndex.",
                        )
                        break
                    }
                    if (fastError) {
                        delay(FAST_ERROR_BACKOFF_MS)
                    }
                    if (now - lastSentMs >= HEARTBEAT_INTERVAL_MS) {
                        val coreState =
                            com.etherbus.core.DecodedXInputReport(
                                lastState.buttons,
                                lastState.leftTrigger,
                                lastState.rightTrigger,
                                lastState.leftStickX,
                                lastState.leftStickY,
                                lastState.rightStickX,
                                lastState.rightStickY,
                            )
                        if (
                            com.etherbus.core.XInputReportParser.isStaleHeldInput(
                                coreState,
                                consecutiveReadErrors,
                            )
                        ) {
                            Log.w(
                                TAG,
                                "Stale held input detected on $deviceKey (slot $slotIndex); neutralizing.",
                            )
                            lastState = DecodedXInputReport(0, 0, 0, 0, 0, 0, 0)
                        }
                        udpBridge.sendState(
                            slotIndex,
                            lastState.buttons,
                            lastState.leftTrigger,
                            lastState.rightTrigger,
                            lastState.leftStickX,
                            lastState.leftStickY,
                            lastState.rightStickX,
                            lastState.rightStickY,
                            isHeartbeat = true,
                        )
                        lastSentMs = now
                    }
                }

                if (now - windowStartMs >= 1000L) {
                    currentPps = windowPackets
                    windowPackets = 0
                    windowStartMs = now
                }

                if (now - lastUiPushMs >= UI_TELEMETRY_INTERVAL_MS) {
                    lastUiPushMs = now
                    val st = lastState
                    val pps = currentPps
                    updateSlotTelemetry(slotIndex) {
                        it.copy(
                            status = SlotStreamStatus.STREAMING,
                            packetsPerSecond = pps,
                            activeButtons = st.buttons,
                            leftStickX = st.leftStickX,
                            leftStickY = st.leftStickY,
                            rightStickX = st.rightStickX,
                            rightStickY = st.rightStickY,
                            leftTrigger = st.leftTrigger,
                            rightTrigger = st.rightTrigger,
                        )
                    }
                }
            }
        } catch (e: Exception) {
            Log.d(TAG, "Gamepad stream ended for $deviceKey (slot $slotIndex): ${e.message}")
        } finally {
            rumbleJob?.cancel()
            try {
                bridge?.sendDisconnect(slotIndex)
            } catch (_: Exception) {}
            bridge?.close()
            withContext(NonCancellable) { rumbleJob?.cancelAndJoin() }
            if (epOutRef != null && conn != null) {
                try {
                    val zero = GamepadUdpBridge.buildXInputRumbleReport(0, 0)
                    conn.bulkTransfer(epOutRef, zero, zero.size, 25)
                } catch (_: Exception) {}
            }
            if (claimedIface != null && conn != null) {
                try {
                    conn.releaseInterface(claimedIface)
                } catch (_: Exception) {}
            }
            if (conn != null) hostManager.closeDevice(busId, expectedConnection = conn)
            updateSlotTelemetry(slotIndex) {
                it.copy(
                    status = SlotStreamStatus.WAITING_FOR_CONTROLLER,
                    packetsPerSecond = 0,
                    activeButtons = 0,
                    leftStickX = 0,
                    leftStickY = 0,
                    rightStickX = 0,
                    rightStickY = 0,
                    leftTrigger = 0,
                    rightTrigger = 0,
                    rumbleLarge = 0,
                    rumbleSmall = 0,
                )
            }
            orchestrator.onStreamFinished(
                deviceKey = deviceKey,
                job = myJob,
                triggerReconcile = streamStarted && slotBindings.isNotEmpty() && scope.isActive,
            )
            Log.i(TAG, "Stopped UDP gamepad stream for $deviceKey (slot $slotIndex).")
        }
    }

    @Synchronized
    fun stopAllStreams() {
        orchestrator.stopAllStreams()
    }

    fun shutdown() {
        val claimGen =
            synchronized(this) {
                leaseWatchdogJob?.cancel()
                leaseWatchdogJob = null
                orchestrator.reset()
                slotBindings.clear()
                targetHost = null
                sharedKey = null
                leaseOwnerId = null
                _leaseState.value = GamepadLeaseSnapshot()
                if (releaseListenerRegistered) {
                    hostManager.removeDeviceReleaseListener(deviceReleaseListener)
                    releaseListenerRegistered = false
                }
                scope.cancel()
                leaseGeneration += 1L
                leaseGeneration
            }
        hostManager.updateGamepadClaimedHardwareIds(emptySet(), claimGen)
    }
}
