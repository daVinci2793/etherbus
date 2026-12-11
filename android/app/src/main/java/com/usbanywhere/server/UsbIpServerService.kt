package com.usbanywhere.server

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.net.wifi.WifiManager
import android.os.Build
import android.os.IBinder
import android.os.PowerManager
import android.util.Log
import androidx.core.app.NotificationCompat
import com.usbanywhere.MainActivity
import com.usbanywhere.data.ServerRuntimeStats
import com.usbanywhere.protocol.UsbIpConstants
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.NetworkInterface
import java.net.ServerSocket
import java.net.Socket
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.atomic.AtomicLong

class UsbIpServerService : Service() {

    companion object {
        private const val TAG = "UsbIpServerService"
        private const val CHANNEL_ID = "usbanywhere_server_channel"
        private const val NOTIFICATION_ID = 3240
        private const val DISCOVERY_PORT = 3241
        private val BUSID_REGEX = Regex("^\\d+-[\\d.]+$")

        internal fun isValidBusId(busId: String?): Boolean =
            !busId.isNullOrBlank() && BUSID_REGEX.matches(busId.trim())
        private const val PROBE_MESSAGE = "USBANYWHERE_DISCOVERY_PROBE"
        private const val NSD_SERVICE_TYPE = "_usbanywhere._tcp"

        const val ACTION_START = "com.usbanywhere.server.START"
        const val ACTION_STOP  = "com.usbanywhere.server.STOP"

        private val _serverStats = MutableStateFlow(ServerRuntimeStats())
        val serverStats: StateFlow<ServerRuntimeStats> = _serverStats.asStateFlow()

        val hostManagerInstance: UsbHostManager?
            get() = hostManager

        @Volatile private var hostManager: UsbHostManager? = null

        fun startService(context: Context) {
            val intent = Intent(context, UsbIpServerService::class.java).apply {
                action = ACTION_START
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                context.startForegroundService(intent)
            } else {
                context.startService(intent)
            }
        }

        fun stopService(context: Context) {
            val intent = Intent(context, UsbIpServerService::class.java).apply {
                action = ACTION_STOP
            }
            context.startService(intent)
        }
    }

    private var serverSocket: ServerSocket? = null
    private var acceptJob: Job? = null
    private var statsJob: Job? = null
    private var udpResponderJob: Job? = null
    private var udpResponderSocket: DatagramSocket? = null
    private var tcpControlJob: Job? = null
    private var tcpControlSocket: ServerSocket? = null
    private var gamepadWatchJob: Job? = null
    private val container by lazy { com.usbanywhere.AppContainer(applicationContext) }
    private val gamepadStreamManager get() = container.gamepadStreamManager

    private var nsdManager: NsdManager? = null
    private var registrationListener: NsdManager.RegistrationListener? = null

    private val serviceScope = CoroutineScope(kotlinx.coroutines.SupervisorJob() + Dispatchers.IO)

    private var wakeLock: PowerManager.WakeLock? = null
    private var wifiLock: WifiManager.WifiLock? = null

    private val activeWorkers = CopyOnWriteArrayList<UsbIpServerWorker>()
    private val totalPackets = AtomicLong(0)
    private val totalBytes = AtomicLong(0)
    private var lastPacketCount = 0L
    private var lastStatsTimestamp = System.currentTimeMillis()

    override fun onCreate() {
        super.onCreate()
        createNotificationChannel()
        hostManager = container.usbHostManager
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_STOP -> {
                stopServer()
                stopSelf()
                return START_NOT_STICKY
            }
            ACTION_START, null -> {
                startForegroundNotification()
                acquireLocks()
                startServer()
            }
        }
        return START_STICKY
    }

    override fun onDestroy() {
        stopServer()
        serviceScope.cancel()
        releaseLocks()
        super.onDestroy()
    }

    override fun onBind(intent: Intent?): IBinder? = null

    private fun createNotificationChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val channel = NotificationChannel(
                CHANNEL_ID,
                "EtherBus USB/IP Server",
                NotificationManager.IMPORTANCE_LOW
            ).apply {
                description = "Background EtherBus USB/IP and Persistent Gamepad service"
            }
            val manager = getSystemService(NotificationManager::class.java)
            manager.createNotificationChannel(channel)
        }
    }

    private fun startForegroundNotification() {
        val launchIntent = Intent(this, MainActivity::class.java)
        val pendingIntent = PendingIntent.getActivity(
            this,
            0,
            launchIntent,
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) PendingIntent.FLAG_IMMUTABLE else 0
        )

        val notification: Notification = NotificationCompat.Builder(this, CHANNEL_ID)
            .setContentTitle("USBAnywhere Server Active")
            .setContentText("Listening on port ${UsbIpConstants.DEFAULT_PORT} (OTG USB/IP)")
            .setSmallIcon(android.R.drawable.stat_sys_upload)
            .setContentIntent(pendingIntent)
            .setOngoing(true)
            .build()

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            startForeground(
                NOTIFICATION_ID,
                notification,
                ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE
            )
        } else {
            startForeground(NOTIFICATION_ID, notification)
        }
    }

    private fun acquireLocks() {
        try {
            if (wakeLock?.isHeld != true) {
                val powerManager = getSystemService(Context.POWER_SERVICE) as PowerManager
                wakeLock = powerManager.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "USBAnywhere::ServerWakeLock").apply {
                    setReferenceCounted(false)
                    acquire(12 * 60 * 60 * 1000L) // 12 hours timeout
                }
            }

            if (wifiLock?.isHeld != true) {
                val wifiManager = applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
                wifiLock = wifiManager.createWifiLock(WifiManager.WIFI_MODE_FULL_HIGH_PERF, "USBAnywhere::ServerWifiLock").apply {
                    setReferenceCounted(false)
                    acquire()
                }
            }
        } catch (e: Exception) {
            Log.w(TAG, "Failed to acquire locks: ${e.message}")
        }
    }

    private fun releaseLocks() {
        try {
            wakeLock?.let { if (it.isHeld) it.release() }
            wakeLock = null
            wifiLock?.let { if (it.isHeld) it.release() }
            wifiLock = null
        } catch (_: Exception) {}
    }

    private fun resolveBindInetAddress(): java.net.InetAddress? {
        val raw = com.usbanywhere.data.AppPreferences.getBindAddress(applicationContext).trim()
        if (raw.isEmpty() || raw == "0.0.0.0") return null
        return try {
            java.net.InetAddress.getByName(raw)
        } catch (_: Exception) {
            null
        }
    }

    private fun openBoundServerSocket(port: Int, bindAddr: java.net.InetAddress?): ServerSocket {
        if (bindAddr == null) return ServerSocket(port)
        return try {
            ServerSocket(port, 50, bindAddr)
        } catch (e: Exception) {
            Log.w(TAG, "Bind to ${bindAddr.hostAddress}:$port failed (${e.message}), falling back to 0.0.0.0:$port")
            ServerSocket(port)
        }
    }

    private fun startServer() {
        if (serverSocket != null && !serverSocket!!.isClosed) return

        acceptJob = serviceScope.launch {
            try {
                val port = com.usbanywhere.data.AppPreferences.getServerPort(applicationContext)
                val bindAddr = resolveBindInetAddress()
                val socket = openBoundServerSocket(port, bindAddr)
                serverSocket = socket
                val localIp = bindAddr?.hostAddress ?: getLocalIpAddress()

                _serverStats.value = ServerRuntimeStats(
                    isRunning = true,
                    listeningIp = localIp,
                    listeningPort = port,
                    activeClientsCount = 0
                )
                Log.i(TAG, "USBAnywhere USB/IP Server started on $localIp:$port")

                // Start mDNS, UDP discovery, and TCP 3241 control responders in parallel
                registerNsdService(port)
                startUdpResponder()
                startTcpControlResponder()
                startStatsMonitor(localIp)

                while (isActive && !socket.isClosed) {
                    val clientSocket: Socket = socket.accept()
                    Log.i(TAG, "Accepted connection from ${clientSocket.inetAddress}")

                    val worker = UsbIpServerWorker(
                        socket = clientSocket,
                        hostManager = container.usbHostManager,
                        onPacketTransferred = { packets, bytes ->
                            totalPackets.addAndGet(packets)
                            totalBytes.addAndGet(bytes)
                        },
                        onClientDisconnected = { deadWorker ->
                            activeWorkers.remove(deadWorker)
                            updateClientCount()
                        }
                    )
                    activeWorkers.add(worker)
                    updateClientCount()
                    Thread(worker, "UsbIpWorker-${clientSocket.inetAddress}").start()
                }
            } catch (e: Exception) {
                if (isActive) {
                    Log.e(TAG, "Server socket error: ${e.message}")
                    _serverStats.value = _serverStats.value.copy(
                        isRunning = false,
                        lastError = e.message
                    )
                }
            }
        }
    }

    private fun registerNsdService(port: Int) {
        try {
            nsdManager = getSystemService(Context.NSD_SERVICE) as? NsdManager
            val rawName = "USBAnywhere-${Build.MODEL.replace(" ", "-")}"
            val serviceInfo = NsdServiceInfo().apply {
                serviceName = rawName
                serviceType = NSD_SERVICE_TYPE
                setPort(port)
            }

            registrationListener = object : NsdManager.RegistrationListener {
                override fun onServiceRegistered(registeredInfo: NsdServiceInfo) {
                    Log.i(TAG, "mDNS Service registered: ${registeredInfo.serviceName}")
                }

                override fun onRegistrationFailed(serviceInfo: NsdServiceInfo, errorCode: Int) {
                    Log.w(TAG, "mDNS Service registration failed: $errorCode")
                }

                override fun onServiceUnregistered(arg0: NsdServiceInfo) {
                    Log.i(TAG, "mDNS Service unregistered successfully")
                }

                override fun onUnregistrationFailed(serviceInfo: NsdServiceInfo, errorCode: Int) {
                    Log.w(TAG, "mDNS Service unregistration failed: $errorCode")
                }
            }

            nsdManager?.registerService(serviceInfo, NsdManager.PROTOCOL_DNS_SD, registrationListener)
        } catch (e: Exception) {
            Log.w(TAG, "Exception during mDNS registration: ${e.message}")
        }
    }

    private fun unregisterNsdService() {
        try {
            registrationListener?.let { nsdManager?.unregisterService(it) }
        } catch (e: Exception) {
            Log.w(TAG, "Exception during mDNS unregistration: ${e.message}")
        }
        registrationListener = null
    }

    private fun startUdpResponder() {
        udpResponderJob?.cancel()
        udpResponderJob = serviceScope.launch {
            try {
                val socket = DatagramSocket(DISCOVERY_PORT)
                udpResponderSocket = socket
                val buffer = ByteArray(1024)
                val packet = DatagramPacket(buffer, buffer.size)
                val serverName = "USBANYWHERE_SERVER:${Build.MODEL}"
                val responseBytes = serverName.toByteArray()

                while (isActive && !socket.isClosed) {
                    try {
                        socket.receive(packet)
                        val receivedStr = String(packet.data, 0, packet.length).trim()
                        if (receivedStr == PROBE_MESSAGE) {
                            val replyPacket = DatagramPacket(
                                responseBytes,
                                responseBytes.size,
                                packet.address,
                                packet.port
                            )
                            socket.send(replyPacket)
                            Log.d(TAG, "Replied to UDP discovery probe from ${packet.address}")
                        }
                    } catch (e: Exception) {
                        if (!isActive || socket.isClosed) break
                    }
                }
            } catch (e: Exception) {
                Log.w(TAG, "UDP Responder socket could not bind: ${e.message}")
            }
        }
    }

    private fun stopUdpResponder() {
        udpResponderJob?.cancel()
        try {
            udpResponderSocket?.close()
        } catch (_: Exception) {}
        udpResponderSocket = null
        tcpControlJob?.cancel()
        try {
            tcpControlSocket?.close()
        } catch (_: Exception) {}
        tcpControlSocket = null
    }

    /** Mutating control commands are limited to loopback, link-local, RFC1918 and CGNAT (Tailscale/ZeroTier) peers. */
    private fun isTrustedControlPeer(addr: java.net.InetAddress?): Boolean {
        if (addr == null) return false
        if (addr.isLoopbackAddress || addr.isSiteLocalAddress || addr.isLinkLocalAddress) return true
        val b = addr.address
        return b.size == 4 && (b[0].toInt() and 0xFF) == 100 && (b[1].toInt() and 0xC0) == 0x40
    }

    private fun startTcpControlResponder() {
        tcpControlJob?.cancel()
        tcpControlJob = serviceScope.launch {
            try {
                val ctrlSocket = openBoundServerSocket(DISCOVERY_PORT, resolveBindInetAddress())
                tcpControlSocket = ctrlSocket
                while (isActive && !ctrlSocket.isClosed) {
                    val client = try { ctrlSocket.accept() } catch (_: Exception) { break }
                    launch {
                        try {
                            client.soTimeout = 2500
                            val line = client.getInputStream().bufferedReader(Charsets.UTF_8).readLine()?.trim() ?: ""
                            val parts = line.split(" ", limit = 2)
                            val cmd = parts.firstOrNull()?.uppercase() ?: ""
                            val arg = parts.getOrNull(1)?.trim() ?: ""
                            val hm = container.usbHostManager
                            val mutating = cmd == "BIND" || cmd == "UNBIND" || cmd == "PAIR" || cmd == "SET_POLICY" || cmd == "SET_GAMEPAD_SLOTS"
                            val response = if (mutating && !isTrustedControlPeer(client.inetAddress)) {
                                Log.w(TAG, "Rejected $cmd from untrusted peer ${client.inetAddress}")
                                org.json.JSONObject().put("status", "ERROR").put("message", "Forbidden").toString()
                            } else when (cmd) {
                                "PAIR" -> {
                                    val vr = com.usbanywhere.security.PairingCodeManager.verifyCode(arg)
                                    if (!vr.success) {
                                        org.json.JSONObject().put("status", "DENIED").put("message", vr.message).toString()
                                    } else {
                                        val hostName = android.os.Build.MODEL ?: "Android"
                                        org.json.JSONObject()
                                            .put("status", "OK")
                                            .put("server", hostName)
                                            .put("server_name", hostName)
                                            .put("token", vr.controlToken)
                                            .put("control_token", vr.controlToken)
                                            .put("tls_port", com.usbanywhere.security.TlsSocketFactoryHelper.TLS_PORT)
                                            .put("tls_fingerprint", "")
                                            .toString()
                                    }
                                }
                                "LIST" -> {
                                    val arr = org.json.JSONArray()
                                    for (d in hm.connectedDevices.value.filter { it.isShared }) {
                                        val policyKey = "${d.vendorHex}:${d.productHex}"
                                        val policyStr = when (com.usbanywhere.data.AppPreferences.getDeviceHandoffPolicy(applicationContext, policyKey)) {
                                            com.usbanywhere.gaming.sunshine.DeviceHandoffPolicy.ALWAYS_FORWARD -> "always"
                                            com.usbanywhere.gaming.sunshine.DeviceHandoffPolicy.ONLY_DURING_STREAM -> "stream_only"
                                            com.usbanywhere.gaming.sunshine.DeviceHandoffPolicy.ALWAYS_LOCAL -> "manual"
                                        }
                                        val obj = org.json.JSONObject()
                                        obj.put("busid", d.busId)
                                        obj.put("vid", d.vendorHex.lowercase())
                                        obj.put("pid", d.productHex.lowercase())
                                        obj.put("description", d.friendlyName)
                                        obj.put("shared", d.isShared)
                                        obj.put("attached", d.isAttached)
                                        obj.put("policy", policyStr)
                                        arr.put(obj)
                                    }
                                    org.json.JSONObject().put("devices", arr).toString()
                                }
                                "SET_GAMEPAD_SLOTS" -> {
                                    try {
                                        val obj = org.json.JSONObject(arg)
                                        val targetIp = obj.optString("targetIp", "").trim()
                                        val udpPort = obj.optInt("udpPort", GamepadUdpBridge.DEFAULT_UDP_PORT)
                                        val keyB64 = obj.optString("keyBase64", "")
                                        val keyBytes = android.util.Base64.decode(keyB64, android.util.Base64.DEFAULT)
                                        val configHash = obj.optString("configHash", "")
                                        val leaseTtlMs = obj.optLong("leaseTtlMs", GamepadLeaseReducer.DEFAULT_LEASE_TTL_MS)
                                        val arr = obj.optJSONArray("bindings") ?: org.json.JSONArray()
                                        val list = mutableListOf<BoundGamepadSlotSpec>()
                                        for (i in 0 until arr.length()) {
                                            val item = arr.getJSONObject(i)
                                            val hw = item.optString("hardwareId", "").trim().lowercase()
                                            val slotIdx = item.optInt("slotIndex", 0)
                                            val label = item.optString("label", "Virtual Pad $slotIdx")
                                            val profile = item.optString("profile", "Xbox360")
                                            val serial = if (item.isNull("serial")) null else item.optString("serial", "").trim().ifEmpty { null }
                                            if (hw.isNotEmpty() && slotIdx in 1..4) {
                                                list.add(BoundGamepadSlotSpec(slotIdx, hw, label, profile, serial))
                                            }
                                        }
                                        gamepadStreamManager.applySlotBindings(
                                            targetIp = targetIp,
                                            udpPort = udpPort,
                                            key = keyBytes,
                                            configHash = configHash,
                                            leaseTtlMs = leaseTtlMs,
                                            bindings = list
                                        )
                                        if (gamepadWatchJob == null || gamepadWatchJob?.isActive != true) {
                                            gamepadWatchJob = serviceScope.launch {
                                                hm.connectedDevices.collect {
                                                    gamepadStreamManager.reconcileDevices()
                                                }
                                            }
                                        }
                                        org.json.JSONObject().put("status", "OK").put("boundCount", list.size).toString()
                                    } catch (e: Exception) {
                                        Log.w(TAG, "Invalid SET_GAMEPAD_SLOTS payload: ${e.message}")
                                        org.json.JSONObject().put("status", "ERROR").put("message", "Invalid SET_GAMEPAD_SLOTS payload").toString()
                                    }
                                }
                                "SET_POLICY" -> {
                                    val sub = arg.split(" ", limit = 2)
                                    val hwKey = sub.getOrNull(0)?.trim()?.uppercase() ?: ""
                                    val polStr = sub.getOrNull(1)?.trim()?.lowercase() ?: ""
                                    val hwRegex = Regex("^[0-9A-F]{4}:[0-9A-F]{4}$")
                                    val mapped = when (polStr) {
                                        "always" -> com.usbanywhere.gaming.sunshine.DeviceHandoffPolicy.ALWAYS_FORWARD
                                        "stream_only" -> com.usbanywhere.gaming.sunshine.DeviceHandoffPolicy.ONLY_DURING_STREAM
                                        "manual" -> com.usbanywhere.gaming.sunshine.DeviceHandoffPolicy.ALWAYS_LOCAL
                                        else -> null
                                    }
                                    if (!hwRegex.matches(hwKey) || mapped == null) {
                                        org.json.JSONObject().put("status", "ERROR").put("message", "Invalid hwId or policy").toString()
                                    } else {
                                        com.usbanywhere.data.AppPreferences.setDeviceHandoffPolicy(applicationContext, hwKey, mapped)
                                        org.json.JSONObject().put("status", "OK").put("hwid", hwKey.lowercase()).put("policy", polStr).toString()
                                    }
                                }
                                "BIND" -> {
                                    if (!isValidBusId(arg)) {
                                        org.json.JSONObject().put("status", "ERROR").put("busid", arg).put("message", "Invalid BusId").toString()
                                    } else {
                                        val target = hm.connectedDevices.value.find { it.busId == arg }
                                        if (target == null) {
                                            org.json.JSONObject().put("status", "ERROR").put("busid", arg).put("message", "Device not found").toString()
                                        } else {
                                            val exportDecision = com.etherbus.core.UsbStoragePolicy.evaluateExportPolicy(
                                                usbDeviceClass = target.deviceClass,
                                                interfaceClasses = target.interfaces.map { iface -> iface.interfaceClass },
                                                isCatalogStorage = target.category == com.usbanywhere.catalog.UsbCategory.STORAGE,
                                                isLocallyShared = target.isShared
                                            )
                                            if (!exportDecision.allowRemoteBind) {
                                                Log.w(TAG, "Blocked remote BIND on unshared storage device $arg: ${exportDecision.reason}")
                                                org.json.JSONObject().put("status", "DENIED").put("busid", arg).put("message", "Storage device must be shared locally on host").toString()
                                            } else {
                                                hm.setDeviceShared(arg, true)
                                                org.json.JSONObject().put("status", "OK").put("busid", arg).toString()
                                            }
                                        }
                                    }
                                }
                                "UNBIND" -> {
                                    if (!isValidBusId(arg)) {
                                        org.json.JSONObject().put("status", "ERROR").put("busid", arg).put("message", "Invalid BusId").toString()
                                    } else {
                                        hm.setDeviceShared(arg, false)
                                        org.json.JSONObject().put("status", "OK").put("busid", arg).toString()
                                    }
                                }
                                "STATUS" -> {
                                    val versionName = try {
                                        @Suppress("DEPRECATION")
                                        packageManager.getPackageInfo(packageName, 0).versionName ?: "3.5.0"
                                    } catch (_: Exception) {
                                        "3.5.0"
                                    }
                                    org.json.JSONObject()
                                        .put("status", "OK")
                                        .put("version", versionName)
                                        .put("platform", "android")
                                        .toString()
                                }
                                else -> org.json.JSONObject().put("status", "ERROR").put("message", "Unknown command").toString()
                            }
                            val out = client.getOutputStream()
                            out.write((response + "\n").toByteArray(Charsets.UTF_8))
                            out.flush()
                        } catch (_: Exception) {
                        } finally {
                            try { client.close() } catch (_: Exception) {}
                        }
                    }
                }
            } catch (e: Exception) {
                Log.w(TAG, "TCP 3241 control socket could not bind: ${e.message}")
            }
        }
    }

    private fun startStatsMonitor(ip: String) {
        statsJob?.cancel()
        statsJob = serviceScope.launch {
            while (isActive) {
                delay(1000)
                val now = System.currentTimeMillis()
                val currentPackets = totalPackets.get()
                val deltaPackets = currentPackets - lastPacketCount
                val deltaSec = (now - lastStatsTimestamp) / 1000.0
                val hz = if (deltaSec > 0) deltaPackets / deltaSec else 0.0

                lastPacketCount = currentPackets
                lastStatsTimestamp = now

                _serverStats.value = _serverStats.value.copy(
                    isRunning = true,
                    listeningIp = ip,
                    activeClientsCount = activeWorkers.size,
                    totalPacketsSent = currentPackets,
                    totalBytesSent = totalBytes.get(),
                    currentPollingRateHz = hz
                )
            }
        }
    }

    private fun updateClientCount() {
        _serverStats.value = _serverStats.value.copy(
            activeClientsCount = activeWorkers.size
        )
    }

    private fun stopServer() {
        unregisterNsdService()
        stopUdpResponder()
        gamepadWatchJob?.cancel()
        gamepadWatchJob = null
        gamepadStreamManager.shutdown()
        acceptJob?.cancel()
        statsJob?.cancel()
        for (w in activeWorkers) {
            w.close()
        }
        activeWorkers.clear()
        try {
            serverSocket?.close()
        } catch (_: Exception) {}
        serverSocket = null

        _serverStats.value = ServerRuntimeStats(
            isRunning = false,
            listeningIp = "0.0.0.0",
            activeClientsCount = 0
        )
        Log.i(TAG, "USBAnywhere USB/IP Server stopped")
    }

    private fun getLocalIpAddress(): String {
        try {
            val interfaces = NetworkInterface.getNetworkInterfaces()
            for (intf in interfaces) {
                val addrs = intf.inetAddresses
                for (addr in addrs) {
                    if (!addr.isLoopbackAddress && addr is Inet4Address) {
                        return addr.hostAddress ?: "0.0.0.0"
                    }
                }
            }
        } catch (_: Exception) {}
        return "0.0.0.0"
    }
}
