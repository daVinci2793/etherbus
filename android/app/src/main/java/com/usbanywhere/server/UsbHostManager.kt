package com.usbanywhere.server

import android.Manifest
import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.PackageManager
import android.hardware.usb.UsbConstants
import android.hardware.usb.UsbDevice
import android.hardware.usb.UsbDeviceConnection
import android.hardware.usb.UsbEndpoint
import android.hardware.usb.UsbInterface
import android.hardware.usb.UsbManager
import android.os.Build
import android.util.Log
import com.etherbus.core.UsbShareSelection
import com.etherbus.core.UsbStoragePolicy
import com.usbanywhere.data.AppPreferences
import com.usbanywhere.data.SharedDeviceHistory
import com.usbanywhere.data.UsbExportedDevice
import com.usbanywhere.data.UsbInterfaceInfo
import com.usbanywhere.protocol.UsbIpConstants
import java.util.Locale
import java.util.concurrent.ConcurrentHashMap
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow

class UsbHostManager private constructor(private val context: Context) {

    companion object {
        private const val TAG = "UsbHostManager"
        const val ACTION_USB_PERMISSION = "com.usbanywhere.USB_PERMISSION"
        const val HORIZON_USB_CAMERA_PERMISSION = "horizonos.permission.USB_CAMERA"

        /**
         * Horizon OS (Meta Quest) splits external UVC USB camera access out of
         * android.permission.CAMERA into horizonos.permission.USB_CAMERA.
         */
        fun selectVideoDevicePermission(hasHorizonUsbCameraPermission: Boolean): String =
            if (hasHorizonUsbCameraPermission) HORIZON_USB_CAMERA_PERMISSION
            else Manifest.permission.CAMERA

        fun resolveVideoDevicePermission(context: Context): String {
            val hasHorizonPerm =
                try {
                    context.packageManager.getPermissionInfo(HORIZON_USB_CAMERA_PERMISSION, 0)
                    true
                } catch (_: PackageManager.NameNotFoundException) {
                    false
                }
            return selectVideoDevicePermission(hasHorizonPerm)
        }

        @Volatile private var instance: UsbHostManager? = null

        /**
         * Single shared instance. The service and the UI used to create one each, so the UI showed
         * a stale list (permission granted, shared state...) until the tab was re-created, and
         * toggling "share" in the UI did not reach the server.
         */
        fun get(context: Context): UsbHostManager =
            instance
                ?: synchronized(this) {
                    instance ?: UsbHostManager(context.applicationContext).also { instance = it }
                }

        /** "/dev/bus/usb/001/005" -> (1, 5). Falls back to (1, deviceId). */
        fun parseBusDev(deviceName: String, deviceId: Int): Pair<Int, Int> {
            val parts = deviceName.trimEnd('/').split('/')
            val bus = parts.getOrNull(parts.size - 2)?.toIntOrNull()
            val dev = parts.lastOrNull()?.toIntOrNull()
            return if (bus != null && dev != null) bus to dev else 1 to deviceId
        }

        fun busIdFor(deviceName: String, deviceId: Int): String {
            val (bus, dev) = parseBusDev(deviceName, deviceId)
            return "$bus-$dev"
        }

        /**
         * Android does not expose the negotiated speed of a host-mode device, so it is deduced from
         * the endpoint descriptors (which Android reports for the speed the device is actually
         * running at):
         * - bulk 1024 bytes -> SuperSpeed
         * - bulk 512 or interrupt/iso > 64 bytes -> High Speed
         * - anything else -> Full Speed (descriptor-valid for LS/FS/HS devices) Reporting High
         *   Speed for a Full Speed device (old behaviour) makes Windows reject the descriptors
         *   (bMaxPacketSize0 != 64, bulk 64 bytes are invalid at HS).
         */
        fun deduceSpeed(endpoints: List<Pair<Int, Int>>): Int {
            var speed = UsbIpConstants.USB_SPEED_FULL
            for ((type, maxPacket) in endpoints) {
                val size = maxPacket and 0x7FF
                when (type) {
                    UsbConstants.USB_ENDPOINT_XFER_BULK -> {
                        if (size >= 1024) return UsbIpConstants.USB_SPEED_SUPER
                        if (size >= 512) speed = UsbIpConstants.USB_SPEED_HIGH
                    }
                    UsbConstants.USB_ENDPOINT_XFER_INT ->
                        if (size > 64) speed = UsbIpConstants.USB_SPEED_HIGH
                    UsbConstants.USB_ENDPOINT_XFER_ISOC ->
                        if (size > 1023 || (maxPacket shr 11) != 0)
                            speed = UsbIpConstants.USB_SPEED_HIGH
                }
            }
            return speed
        }

        fun isHubDevice(deviceClass: Int, interfaceClasses: List<Int>): Boolean {
            if (deviceClass == UsbConstants.USB_CLASS_HUB) return true
            if (deviceClass != 0 || interfaceClasses.isEmpty()) return false
            return interfaceClasses.all { it == UsbConstants.USB_CLASS_HUB }
        }

        /**
         * Excludes USB Mass Storage devices (class 0x08) at either the device or interface level so
         * Android TV Adopted Storage SSDs are never exposed, prompted, or claimed.
         */
        fun isMassStorageDevice(deviceClass: Int, interfaceClasses: List<Int>): Boolean =
            !com.etherbus.core.UsbStoragePolicy.evaluateExportPolicy(
                    usbDeviceClass = deviceClass,
                    interfaceClasses = interfaceClasses,
                    isCatalogStorage = false,
                    isLocallyShared = false,
                )
                .allowedDefaultShare
    }

    /** Extra device-descriptor data that is only available once the device is opened. */
    data class DescriptorInfo(val bcdDevice: Int, val speed: Int)

    private val usbManager: UsbManager = context.getSystemService(Context.USB_SERVICE) as UsbManager

    private val _connectedDevices = MutableStateFlow<List<UsbExportedDevice>>(emptyList())
    val connectedDevices: StateFlow<List<UsbExportedDevice>> = _connectedDevices.asStateFlow()

    private val ownershipCoordinator = DeviceOwnershipCoordinator<UsbDeviceConnection>()
    private val claimedInterfaces = ConcurrentHashMap<String, MutableList<UsbInterface>>()
    private val sharedStates = ConcurrentHashMap<String, UsbShareSelection>()
    private val descriptorCache = ConcurrentHashMap<String, DescriptorInfo>()
    private val deviceHistory = SharedDeviceHistory(context)
    /** busId -> (interface number -> current alternate setting) */
    private val currentAlt = ConcurrentHashMap<String, ConcurrentHashMap<Int, Int>>()

    fun getDeviceHistory(): SharedDeviceHistory = deviceHistory

    private fun hardwareIdFor(vendorId: Int, productId: Int): String =
        String.format(Locale.US, "%04x:%04x", vendorId and 0xFFFF, productId and 0xFFFF)

    fun updateGamepadClaimedHardwareIds(
        hardwareIds: Set<String>,
        generation: Long? = null,
    ): List<String> = ownershipCoordinator.updateGamepadClaimedHardwareIds(hardwareIds, generation)

    fun preemptRawOwner(busId: String): Boolean = ownershipCoordinator.preemptRawOwner(busId)

    fun isClaimedByGamepad(hardwareId: String): Boolean =
        ownershipCoordinator.isClaimedByGamepad(hardwareId)

    fun isClaimedByGamepad(vidHex: String, pidHex: String): Boolean =
        ownershipCoordinator.isClaimedByGamepad("${vidHex.trim()}:${pidHex.trim()}")

    fun awaitDeviceRelease(busId: String, timeoutMs: Long = 1_500L): Boolean =
        ownershipCoordinator.awaitRelease(busId, timeoutMs)

    fun addDeviceReleaseListener(
        listener: (busId: String, hardwareId: String, ownerKind: ExclusiveOwnerKind) -> Unit,
    ) {
        ownershipCoordinator.addReleaseListener(listener)
    }

    fun removeDeviceReleaseListener(
        listener: (busId: String, hardwareId: String, ownerKind: ExclusiveOwnerKind) -> Unit,
    ) {
        ownershipCoordinator.removeReleaseListener(listener)
    }

    private fun isHub(device: UsbDevice): Boolean {
        val ifaces = (0 until device.interfaceCount).map { device.getInterface(it).interfaceClass }
        return isHubDevice(device.deviceClass, ifaces)
    }

    private fun isExcludedFromAutoShare(device: UsbDevice): Boolean {
        val ifaces = (0 until device.interfaceCount).map { device.getInterface(it).interfaceClass }
        return isHubDevice(device.deviceClass, ifaces) || isProtectedStorage(device)
    }

    fun isEligibleForAutoStart(device: UsbDevice): Boolean = !isExcludedFromAutoShare(device)

    private fun isProtectedStorage(device: UsbDevice): Boolean {
        val interfaces =
            (0 until device.interfaceCount).map { i ->
                val iface = device.getInterface(i)
                UsbInterfaceInfo(
                    iface.id,
                    iface.interfaceClass,
                    iface.interfaceSubclass,
                    iface.interfaceProtocol,
                    iface.endpointCount,
                )
            }
        val category =
            com.usbanywhere.catalog.UsbDeviceCatalog.resolve(
                    device.vendorId,
                    device.productId,
                    device.deviceClass,
                    device.deviceSubclass,
                    device.deviceProtocol,
                    interfaces,
                )
                .category
        return !UsbStoragePolicy.evaluateExportPolicy(
                device.deviceClass,
                interfaces.map { it.interfaceClass },
                category == com.usbanywhere.catalog.UsbCategory.STORAGE,
                false,
            )
            .allowedDefaultShare
    }

    private fun identity(device: UsbDevice): String =
        "${device.deviceName}:${device.vendorId}:${device.productId}:${device.deviceClass}:" +
            (0 until device.interfaceCount).joinToString(",") {
                device.getInterface(it).interfaceClass.toString()
            }

    private fun selectionFor(device: UsbDevice): UsbShareSelection {
        val busId = busIdFor(device.deviceName, device.deviceId)
        val serial = safeSerial(device)
        val serialKnown = usbManager.hasPermission(device) || serial.isNotEmpty()
        return sharedStates.compute(busId) { _, previous ->
            UsbStoragePolicy.resolveSelection(
                identity = identity(device),
                isStorage = isProtectedStorage(device),
                previous = previous,
                rememberedShared =
                    deviceHistory.lookupAutoShare(
                        device.vendorId,
                        device.productId,
                        serial,
                    ),
                serialKnown = serialKnown,
            )
        }!!
    }

    @Synchronized
    fun isExportAllowed(busId: String): Boolean {
        val device = findNativeDevice(busId) ?: return false
        val selection = selectionFor(device)
        return selection.shared && (!isProtectedStorage(device) || selection.localStorageOptIn)
    }

    fun exportedDevices(): List<UsbExportedDevice> {
        refreshDevices()
        return connectedDevices.value.filter { isExportAllowed(it.busId) }
    }

    private fun safeSerial(device: UsbDevice): String =
        try {
            device.serialNumber?.trim().orEmpty()
        } catch (_: Throwable) {
            ""
        }

    private fun safeDisplayName(device: UsbDevice): String {
        val prod =
            try {
                device.productName?.trim().orEmpty()
            } catch (_: Throwable) {
                ""
            }
        val mfg =
            try {
                device.manufacturerName?.trim().orEmpty()
            } catch (_: Throwable) {
                ""
            }
        return when {
            prod.isNotEmpty() && mfg.isNotEmpty() && !prod.startsWith(mfg, ignoreCase = true) ->
                "$mfg $prod"
            prod.isNotEmpty() -> prod
            mfg.isNotEmpty() -> mfg
            else -> "%04X:%04X".format(device.vendorId, device.productId)
        }
    }

    private val usbReceiver =
        object : BroadcastReceiver() {
            override fun onReceive(context: Context, intent: Intent) {
                when (intent.action) {
                    ACTION_USB_PERMISSION -> {
                        val device: UsbDevice? =
                            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                                intent.getParcelableExtra(
                                    UsbManager.EXTRA_DEVICE,
                                    UsbDevice::class.java,
                                )
                            } else {
                                @Suppress("DEPRECATION")
                                intent.getParcelableExtra(UsbManager.EXTRA_DEVICE)
                            }
                        val granted =
                            intent.getBooleanExtra(UsbManager.EXTRA_PERMISSION_GRANTED, false)
                        Log.i(
                            TAG,
                            "USB Permission result for ${device?.deviceName}: granted=$granted",
                        )
                        if (granted && device != null && !isExcludedFromAutoShare(device)) {
                            val selection =
                                synchronized(this@UsbHostManager) { selectionFor(device) }
                            val serial = safeSerial(device)
                            if (
                                selection.shared &&
                                    (!isProtectedStorage(device) || selection.localStorageOptIn)
                            ) {
                                deviceHistory.remember(
                                    device.vendorId,
                                    device.productId,
                                    serial,
                                    safeDisplayName(device),
                                    autoShare = true,
                                )
                            } else if (selection.explicitOverride && !selection.shared) {
                                deviceHistory.remember(
                                    device.vendorId,
                                    device.productId,
                                    serial,
                                    safeDisplayName(device),
                                    autoShare = false,
                                )
                            }
                        }
                        refreshDevices()
                    }
                    UsbManager.ACTION_USB_DEVICE_ATTACHED -> {
                        val device: UsbDevice? =
                            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                                intent.getParcelableExtra(
                                    UsbManager.EXTRA_DEVICE,
                                    UsbDevice::class.java,
                                )
                            } else {
                                @Suppress("DEPRECATION")
                                intent.getParcelableExtra(UsbManager.EXTRA_DEVICE)
                            }
                        Log.i(TAG, "USB device attach event received: ${device?.deviceName}")
                        refreshDevices()
                        if (device != null && !isExcludedFromAutoShare(device)) {
                            val remembered =
                                deviceHistory.lookupAutoShare(
                                    device.vendorId,
                                    device.productId,
                                    safeSerial(device),
                                )
                            if (
                                remembered == true &&
                                    !usbManager.hasPermission(device) &&
                                    (AppPreferences.isAutostartOnUsb(this@UsbHostManager.context) ||
                                        UsbIpServerService.serverStats.value.isRunning)
                            ) {
                                // Yield 1s so UsbPermissionTrampolineActivity ("Always open
                                // EtherBus") can grant
                                // permission silently without spawning a duplicate/queued Android
                                // USB prompt.
                                val devName = device.deviceName
                                val busId = busIdFor(devName, device.deviceId)
                                android.os
                                    .Handler(android.os.Looper.getMainLooper())
                                    .postDelayed(
                                        {
                                            val currentDev = usbManager.deviceList[devName]
                                            if (
                                                currentDev != null &&
                                                    !usbManager.hasPermission(currentDev)
                                            ) {
                                                Log.i(
                                                    TAG,
                                                    "Auto-requesting USB permission for remembered device $busId (trampoline did not grant)",
                                                )
                                                requestPermission(busId)
                                            }
                                        },
                                        1000L,
                                    )
                            }
                        }
                    }
                    UsbManager.ACTION_USB_DEVICE_DETACHED -> {
                        Log.i(TAG, "USB device detach event received")
                        val device =
                            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                                intent.getParcelableExtra(
                                    UsbManager.EXTRA_DEVICE,
                                    UsbDevice::class.java,
                                )
                            } else {
                                @Suppress("DEPRECATION")
                                intent.getParcelableExtra<UsbDevice>(UsbManager.EXTRA_DEVICE)
                            }
                        device?.let {
                            val busId = busIdFor(it.deviceName, it.deviceId)
                            val owner =
                                synchronized(this@UsbHostManager) {
                                    sharedStates.remove(busId)
                                    descriptorCache.remove(busId)
                                    ownershipCoordinator.ownerFor(busId)
                                }
                            owner?.requestClose?.invoke()
                        }
                        refreshDevices()
                    }
                }
            }
        }

    init {
        com.usbanywhere.catalog.UsbDeviceCatalog.initialize(context)
        val filter =
            IntentFilter().apply {
                addAction(ACTION_USB_PERMISSION)
                addAction(UsbManager.ACTION_USB_DEVICE_ATTACHED)
                addAction(UsbManager.ACTION_USB_DEVICE_DETACHED)
            }
        androidx.core.content.ContextCompat.registerReceiver(
            context,
            usbReceiver,
            filter,
            androidx.core.content.ContextCompat.RECEIVER_NOT_EXPORTED,
        )
        refreshDevices()
    }

    fun destroy() {
        try {
            context.unregisterReceiver(usbReceiver)
        } catch (_: Exception) {}
        closeAll()
    }

    /** Scans currently connected OTG USB devices. */
    fun refreshDevices() {
        val revoked =
            synchronized(this) {
                val deviceList = usbManager.deviceList
                val exportedList = mutableListOf<UsbExportedDevice>()
                val present = mutableSetOf<String>()
                val identities = mutableMapOf<String, String>()

                for ((_, usbDev) in deviceList) {
                    if (isHub(usbDev)) continue
                    val (busNum, devNum) = parseBusDev(usbDev.deviceName, usbDev.deviceId)
                    val busId = "$busNum-$devNum"
                    present.add(busId)
                    identities[busId] = identity(usbDev)
                    val prodName =
                        try {
                            usbDev.productName ?: "USB Device"
                        } catch (_: Exception) {
                            "USB Device"
                        }
                    val mfgName =
                        try {
                            usbDev.manufacturerName ?: "Generic"
                        } catch (_: Exception) {
                            "Generic"
                        }

                    // Only alternate setting 0 counts as an interface (Android lists every alt
                    // setting)
                    val interfaces = mutableListOf<UsbInterfaceInfo>()
                    for (i in 0 until usbDev.interfaceCount) {
                        val iface = usbDev.getInterface(i)
                        if (iface.alternateSetting != 0) continue
                        interfaces.add(
                            UsbInterfaceInfo(
                                interfaceNumber = iface.id,
                                interfaceClass = iface.interfaceClass,
                                interfaceSubclass = iface.interfaceSubclass,
                                interfaceProtocol = iface.interfaceProtocol,
                                endpointCount = iface.endpointCount,
                            ),
                        )
                    }

                    val previous = sharedStates[busId]
                    val selection = selectionFor(usbDev)
                    if (previous?.identity != selection.identity) descriptorCache.remove(busId)

                    val cached = descriptorCache[busId]
                    val configValue =
                        if (usbDev.configurationCount > 0) usbDev.getConfiguration(0).id else 1

                    exportedList.add(
                        UsbExportedDevice(
                            busId = busId,
                            path = "/sys/bus/usb/devices/$busId",
                            busNum = busNum,
                            devNum = devNum,
                            speed = cached?.speed ?: mapUsbSpeed(usbDev),
                            vendorId = usbDev.vendorId,
                            productId = usbDev.productId,
                            bcdDevice = cached?.bcdDevice ?: 0x0100,
                            deviceClass = usbDev.deviceClass,
                            deviceSubclass = usbDev.deviceSubclass,
                            deviceProtocol = usbDev.deviceProtocol,
                            configurationValue = configValue,
                            numConfigurations = usbDev.configurationCount.coerceAtLeast(1),
                            interfaces = interfaces,
                            productName = prodName,
                            manufacturerName = mfgName,
                            isShared = selection.shared,
                            hasPermission = usbManager.hasPermission(usbDev),
                            isAttached = ownershipCoordinator.isAttached(busId),
                        ),
                    )
                }
                descriptorCache.keys.retainAll(present)
                sharedStates.keys.retainAll(present)
                _connectedDevices.value = exportedList
                ownershipCoordinator.ownersMismatchedIdentity(identities)
            }
        revoked.forEach { it.requestClose() }
    }

    private fun mapUsbSpeed(device: UsbDevice): Int {
        val eps = mutableListOf<Pair<Int, Int>>()
        for (i in 0 until device.interfaceCount) {
            val iface = device.getInterface(i)
            for (e in 0 until iface.endpointCount) {
                val ep = iface.getEndpoint(e)
                eps.add(ep.type to ep.maxPacketSize)
            }
        }
        return deduceSpeed(eps)
    }

    /**
     * Reads data only available with an open connection (bcdDevice, HS capability) and returns the
     * device entry updated with it.
     */
    fun refineDevice(busId: String, conn: UsbDeviceConnection): UsbExportedDevice? {
        val base = _connectedDevices.value.find { it.busId == busId } ?: return null
        val raw =
            try {
                conn.rawDescriptors
            } catch (_: Exception) {
                null
            }
        var bcdDevice = base.bcdDevice
        var speed = base.speed
        if (raw != null && raw.size >= 18 && raw[1].toInt() == 1) {
            bcdDevice = (raw[12].toInt() and 0xFF) or ((raw[13].toInt() and 0xFF) shl 8)
            val bcdUsb = (raw[2].toInt() and 0xFF) or ((raw[3].toInt() and 0xFF) shl 8)
            val maxPacket0 = raw[7].toInt() and 0xFF
            val isPureHid =
                base.deviceClass == UsbConstants.USB_CLASS_HID ||
                    (base.interfaces.isNotEmpty() &&
                        base.interfaces.all { it.interfaceClass == UsbConstants.USB_CLASS_HID })
            if (
                speed == UsbIpConstants.USB_SPEED_FULL &&
                    bcdUsb >= 0x0200 &&
                    maxPacket0 == 64 &&
                    !isPureHid
            ) {
                // Ambiguous FS/HS: a HS-capable device answers DEVICE_QUALIFIER, FS-only devices
                // stall.
                // Skip on pure HID devices (keyboards/mice/gamepads) whose EP0 can lock up on
                // 0x0600 stalls.
                val q = ByteArray(10)
                val n =
                    try {
                        conn.controlTransfer(0x80, 0x06, 0x0600, 0, q, q.size, 1000)
                    } catch (_: Exception) {
                        -1
                    }
                if (n >= 10 && q[1].toInt() == 6) speed = UsbIpConstants.USB_SPEED_HIGH
            }
            Log.i(
                TAG,
                "Device $busId: bcdUSB=0x${Integer.toHexString(bcdUsb)} maxPacket0=$maxPacket0 bcdDevice=0x${Integer.toHexString(bcdDevice)} speed=$speed",
            )
        }
        descriptorCache[busId] = DescriptorInfo(bcdDevice, speed)
        return base.copy(bcdDevice = bcdDevice, speed = speed)
    }

    fun requiresCameraPermission(busId: String): Boolean {
        val rawDev = findNativeDevice(busId) ?: return false
        if (rawDev.deviceClass == android.hardware.usb.UsbConstants.USB_CLASS_VIDEO) return true
        for (i in 0 until rawDev.interfaceCount) {
            if (
                rawDev.getInterface(i).interfaceClass ==
                    android.hardware.usb.UsbConstants.USB_CLASS_VIDEO
            ) {
                return true
            }
        }
        return false
    }

    /** Request runtime permission for device if needed. */
    fun requestPermission(busId: String, locallyRequested: Boolean = false) {
        val rawDev = findNativeDevice(busId) ?: return
        if (!locallyRequested && isExcludedFromAutoShare(rawDev)) return
        val granted = usbManager.hasPermission(rawDev)
        Log.i(
            TAG,
            "requestPermission(busId=$busId, vid=0x${rawDev.vendorId.toString(16)}, pid=0x${rawDev.productId.toString(16)}, hasPermission=$granted, requiresVideoPerm=${requiresCameraPermission(busId)})",
        )
        if (!granted) {
            val flags =
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                    PendingIntent.FLAG_MUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
                } else {
                    PendingIntent.FLAG_UPDATE_CURRENT
                }
            val intent = Intent(ACTION_USB_PERMISSION).setPackage(context.packageName)
            val pendingIntent = PendingIntent.getBroadcast(context, rawDev.deviceId, intent, flags)
            usbManager.requestPermission(rawDev, pendingIntent)
        }
    }

    fun hasPermission(busId: String): Boolean {
        val rawDev = findNativeDevice(busId) ?: return false
        return usbManager.hasPermission(rawDev)
    }

    fun setDeviceShared(
        busId: String,
        shared: Boolean,
        locallyRequested: Boolean = false,
    ): Boolean {
        val owner =
            synchronized(this) {
                val dev = findNativeDevice(busId) ?: return false
                val selection =
                    UsbStoragePolicy.changeSelection(
                        selectionFor(dev),
                        isProtectedStorage(dev),
                        shared,
                        locallyRequested,
                    ) ?: return false
                sharedStates[busId] = selection
                deviceHistory.remember(
                    dev.vendorId,
                    dev.productId,
                    safeSerial(dev),
                    safeDisplayName(dev),
                    autoShare = shared,
                )
                if (shared) null else ownershipCoordinator.ownerFor(busId)
            }
        owner?.requestClose?.invoke()
        refreshDevices()
        return true
    }

    fun findNativeDevice(busId: String): UsbDevice? =
        usbManager.deviceList.values.firstOrNull {
            !isHub(it) && busIdFor(it.deviceName, it.deviceId) == busId
        }

    /**
     * Atomically acquires exclusive ownership of a USB device for either a raw USB/IP worker or a
     * persistent gamepad slot stream. Raw USB/IP acquisition is rejected atomically if the device
     * hardware ID is claimed by an active gamepad lease; gamepad acquisition preempts an active raw
     * USB/IP owner and waits (bounded) for it to release its handle.
     */
    fun tryAcquireExclusiveDevice(
        expected: UsbExportedDevice,
        requestClose: () -> Unit,
        claimAllInterfaces: Boolean = true,
        ownerKind: ExclusiveOwnerKind = ExclusiveOwnerKind.RAW_USBIP,
        preemptTimeoutMs: Long = 1_500L,
    ): UsbDeviceConnection? {
        val busId = expected.busId
        val current = findNativeDevice(busId) ?: return null
        if (current.vendorId != expected.vendorId || current.productId != expected.productId) {
            return null
        }
        val hwId = hardwareIdFor(current.vendorId, current.productId)
        val devIdentity = identity(current)
        var pendingClaimed: MutableList<UsbInterface>? = null

        val conn =
            ownershipCoordinator.tryAcquire(
                busId = busId,
                identity = devIdentity,
                hardwareId = hwId,
                ownerKind = ownerKind,
                requestClose = requestClose,
                preemptTimeoutMs = preemptTimeoutMs,
                openConnection = {
                    val opened = openDeviceHandle(busId, claimAllInterfaces)
                    if (opened != null) {
                        pendingClaimed = opened.second
                        claimedInterfaces[busId] = opened.second
                        currentAlt[busId] = opened.third
                    }
                    opened?.first
                },
                onRollback = { rolledBack ->
                    val claimed = claimedInterfaces.remove(busId) ?: pendingClaimed.orEmpty()
                    currentAlt.remove(busId)
                    releaseConnectionResources(rolledBack, claimed)
                },
                commitPublish = { publish ->
                    synchronized(this) {
                        if (!isExportAllowed(busId)) {
                            false
                        } else {
                            publish()
                        }
                    }
                },
            )
        if (conn == null) {
            Log.w(
                TAG,
                "Refusing exclusive attach on $busId (ownerKind=$ownerKind, hwId=$hwId)",
            )
        }
        return conn
    }

    /** Opens USB connection and claims all interfaces (detaching Android's own drivers). */
    private fun openDeviceHandle(
        busId: String,
        claimAllInterfaces: Boolean,
    ): Triple<UsbDeviceConnection, MutableList<UsbInterface>, ConcurrentHashMap<Int, Int>>? {
        if (!isExportAllowed(busId)) {
            Log.w(TAG, "Refusing to open device $busId: not shared")
            return null
        }

        val rawDev = findNativeDevice(busId) ?: return null
        if (!usbManager.hasPermission(rawDev)) {
            Log.e(TAG, "Cannot open device $busId: Missing permission")
            return null
        }

        val conn =
            usbManager.openDevice(rawDev)
                ?: run {
                    Log.e(TAG, "UsbManager.openDevice failed for $busId")
                    return null
                }

        val claimed = mutableListOf<UsbInterface>()
        val alts = ConcurrentHashMap<Int, Int>()
        for (i in 0 until if (claimAllInterfaces) rawDev.interfaceCount else 0) {
            val iface = rawDev.getInterface(i)
            if (iface.alternateSetting != 0 || alts.containsKey(iface.id)) continue
            alts[iface.id] = 0
            if (conn.claimInterface(iface, true)) {
                claimed.add(iface)
                Log.d(TAG, "Claimed interface ${iface.id} on $busId")
            } else {
                Log.w(TAG, "Failed to claim interface ${iface.id} on $busId")
            }
        }

        return Triple(conn, claimed, alts)
    }

    private fun releaseConnectionResources(
        conn: UsbDeviceConnection,
        claimed: List<UsbInterface>,
    ) {
        for (iface in claimed) {
            try {
                conn.releaseInterface(iface)
            } catch (_: Exception) {}
        }
        try {
            conn.close()
        } catch (_: Exception) {}
    }

    /** Handles SET_INTERFACE through the Android API (the kernel must know about it). */
    fun setInterface(busId: String, conn: UsbDeviceConnection, ifaceNum: Int, alt: Int): Boolean {
        val rawDev = findNativeDevice(busId) ?: return false
        for (i in 0 until rawDev.interfaceCount) {
            val iface = rawDev.getInterface(i)
            if (iface.id == ifaceNum && iface.alternateSetting == alt) {
                val ok = conn.setInterface(iface)
                if (ok) currentAlt[busId]?.put(ifaceNum, alt)
                return ok
            }
        }
        return false
    }

    /**
     * Returns true if [value] is the configuration already active (Android configures devices
     * itself).
     */
    fun isCurrentConfiguration(busId: String, value: Int): Boolean {
        val rawDev = findNativeDevice(busId) ?: return false
        if (value == 0) return false
        return rawDev.configurationCount == 0 || rawDev.getConfiguration(0).id == value
    }

    fun resetAltSettings(busId: String) {
        currentAlt[busId]?.replaceAll { _, _ -> 0 }
    }

    fun isDeviceAttached(busId: String): Boolean = ownershipCoordinator.isAttached(busId)

    fun closeDevice(busId: String, expectedConnection: UsbDeviceConnection? = null) {
        val removed =
            ownershipCoordinator.release(
                busId = busId,
                expectedConnection = expectedConnection,
                closeResources = { conn ->
                    val claimed = claimedInterfaces.remove(busId)
                    currentAlt.remove(busId)
                    releaseConnectionResources(conn, claimed.orEmpty())
                },
            )
        if (removed == null && expectedConnection != null) {
            Log.d(TAG, "Ignoring stale closeDevice($busId): handle already owned by a newer worker")
        }
    }

    fun closeAll() {
        val owners = ownershipCoordinator.allOwners()
        owners.forEach { it.requestClose() }
    }

    /**
     * Finds the endpoint with the given number/direction in the currently selected alternate
     * settings.
     */
    fun findEndpoint(busId: String, endpointNumber: Int, direction: Int): UsbEndpoint? {
        val rawDev = findNativeDevice(busId) ?: return null
        val targetDir =
            if (direction == UsbIpConstants.USBIP_DIR_IN) UsbConstants.USB_DIR_IN
            else UsbConstants.USB_DIR_OUT
        val alts = currentAlt[busId]
        var fallback: UsbEndpoint? = null

        for (i in 0 until rawDev.interfaceCount) {
            val iface = rawDev.getInterface(i)
            val activeAlt = alts?.get(iface.id) ?: 0
            for (e in 0 until iface.endpointCount) {
                val ep = iface.getEndpoint(e)
                if (ep.endpointNumber == endpointNumber && ep.direction == targetDir) {
                    if (iface.alternateSetting == activeAlt) return ep
                    if (fallback == null) fallback = ep
                }
            }
        }
        return fallback
    }
}
