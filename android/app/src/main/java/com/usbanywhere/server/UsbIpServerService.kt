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
import com.etherbus.core.ControlRequest
import com.usbanywhere.MainActivity
import com.usbanywhere.data.ServerRuntimeStats
import com.usbanywhere.protocol.UsbIpConstants
import com.usbanywhere.security.ControlAuthorization
import com.usbanywhere.security.ControlTlsIdentity
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetSocketAddress
import java.net.NetworkInterface
import java.net.ServerSocket
import java.net.Socket
import java.net.SocketTimeoutException
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.Semaphore
import java.util.concurrent.atomic.AtomicLong
import javax.net.ssl.SSLSocket
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch

class UsbIpServerService : Service() {

    companion object {
        private const val TAG = "UsbIpServerService"
        private const val CHANNEL_ID = "usbanywhere_server_channel"
        private const val NOTIFICATION_ID = 3240
        private const val DISCOVERY_PORT = 3241
        private const val MAX_TCP_CONTROL_CLIENTS = 32
        private const val MAX_USBIP_CLIENTS = 16
        private val BUSID_REGEX = Regex("^\\d+-[\\d.]+$")

        internal fun isValidBusId(busId: String?): Boolean =
            !busId.isNullOrBlank() && BUSID_REGEX.matches(busId.trim())

        private const val PROBE_MESSAGE = "USBANYWHERE_DISCOVERY_PROBE"
        private const val NSD_SERVICE_TYPE = "_usbanywhere._tcp"

        const val ACTION_START = "com.usbanywhere.server.START"
        const val ACTION_STOP = "com.usbanywhere.server.STOP"

        private val _serverStats = MutableStateFlow(ServerRuntimeStats())
        val serverStats: StateFlow<ServerRuntimeStats> = _serverStats.asStateFlow()

        val hostManagerInstance: UsbHostManager?
            get() = hostManager

        @Volatile private var hostManager: UsbHostManager? = null
        @Volatile private var instance: UsbIpServerService? = null

        fun revokeController(context: Context, id: String) {
            val service = instance
            if (service != null) service.revokeController(id)
            else ControlAuthorization.get(context).revoke(id)
        }

        fun startService(context: Context) {
            val intent =
                Intent(context, UsbIpServerService::class.java).apply {
                    action = ACTION_START
                }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                context.startForegroundService(intent)
            } else {
                context.startService(intent)
            }
        }

        fun stopService(context: Context) {
            val intent =
                Intent(context, UsbIpServerService::class.java).apply {
                    action = ACTION_STOP
                }
            context.startService(intent)
        }
    }

    @Volatile private var serverSocket: ServerSocket? = null
    private var acceptJob: Job? = null
    private var statsJob: Job? = null
    private var udpResponderJob: Job? = null
    @Volatile private var udpResponderSocket: DatagramSocket? = null
    private var tcpControlJob: Job? = null
    private var tlsControlJob: Job? = null
    @Volatile private var tcpControlSocket: ServerSocket? = null
    @Volatile private var tlsControlSocket: ServerSocket? = null
    private var gamepadWatchJob: Job? = null
    private val container by lazy { com.usbanywhere.AppContainer(applicationContext) }
    private val gamepadStreamManager
        get() = container.gamepadStreamManager

    private var nsdManager: NsdManager? = null
    private var registrationListener: NsdManager.RegistrationListener? = null

    private val serviceScope = CoroutineScope(kotlinx.coroutines.SupervisorJob() + Dispatchers.IO)
    private var runResources: CloseableResources? = null
    private val controlMutationLock = Any()

    private var wakeLock: PowerManager.WakeLock? = null
    private var wifiLock: WifiManager.WifiLock? = null

    private val activeWorkers = CopyOnWriteArrayList<UsbIpServerWorker>()
    private val tcpControlClientPermits = Semaphore(MAX_TCP_CONTROL_CLIENTS)
    private val usbIpClientPermits = Semaphore(MAX_USBIP_CLIENTS)
    private val totalPackets = AtomicLong(0)
    private val totalBytes = AtomicLong(0)
    private var lastPacketCount = 0L
    private var lastStatsTimestamp = System.nanoTime()

    override fun onCreate() {
        super.onCreate()
        createNotificationChannel()
        hostManager = container.usbHostManager
        instance = this
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_STOP -> {
                stopServer()
                releaseLocks()
                stopForeground(STOP_FOREGROUND_REMOVE)
                stopSelfResult(startId)
                return START_NOT_STICKY
            }
            ACTION_START,
            null -> {
                startForegroundNotification()
                acquireLocks()
                startServer()
            }
        }
        return START_STICKY
    }

    override fun onDestroy() {
        stopServer()
        if (instance === this) instance = null
        serviceScope.cancel()
        releaseLocks()
        super.onDestroy()
    }

    override fun onBind(intent: Intent?): IBinder? = null

    private fun createNotificationChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val channel =
                NotificationChannel(
                        CHANNEL_ID,
                        "EtherBus USB/IP Server",
                        NotificationManager.IMPORTANCE_LOW,
                    )
                    .apply {
                        description = "Background EtherBus USB/IP and Persistent Gamepad service"
                    }
            val manager = getSystemService(NotificationManager::class.java)
            manager.createNotificationChannel(channel)
        }
    }

    private fun startForegroundNotification() {
        getSystemService(NotificationManager::class.java).cancel(UsbStartRequest.NOTIFICATION_ID)
        val launchIntent = Intent(this, MainActivity::class.java)
        val pendingIntent =
            PendingIntent.getActivity(
                this,
                0,
                launchIntent,
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) PendingIntent.FLAG_IMMUTABLE
                else 0,
            )

        val notification: Notification =
            NotificationCompat.Builder(this, CHANNEL_ID)
                .setContentTitle("EtherBus sharing active")
                .setContentText("Listening on port ${UsbIpConstants.DEFAULT_PORT} (OTG USB/IP)")
                .setSmallIcon(android.R.drawable.stat_sys_upload)
                .setContentIntent(pendingIntent)
                .setOngoing(true)
                .build()

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            startForeground(
                NOTIFICATION_ID,
                notification,
                ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE,
            )
        } else {
            startForeground(NOTIFICATION_ID, notification)
        }
    }

    private fun acquireLocks() {
        try {
            if (wakeLock?.isHeld != true) {
                val powerManager = getSystemService(Context.POWER_SERVICE) as PowerManager
                wakeLock =
                    powerManager
                        .newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "USBAnywhere::ServerWakeLock")
                        .apply {
                            setReferenceCounted(false)
                            acquire(12 * 60 * 60 * 1000L) // 12 hours timeout
                        }
            }

            if (wifiLock?.isHeld != true) {
                val wifiManager =
                    applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
                wifiLock =
                    wifiManager
                        .createWifiLock(
                            WifiManager.WIFI_MODE_FULL_HIGH_PERF,
                            "USBAnywhere::ServerWifiLock",
                        )
                        .apply {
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
            Log.w(
                TAG,
                "Bind to ${bindAddr.hostAddress}:$port failed (${e.message}), falling back to 0.0.0.0:$port",
            )
            ServerSocket(port)
        }
    }

    @Synchronized
    private fun startServer() {
        if (acceptJob?.isActive == true) return

        val resources = CloseableResources()
        runResources = resources
        acceptJob = serviceScope.launch {
            var failure: String? = null
            try {
                val port = com.usbanywhere.data.AppPreferences.getServerPort(applicationContext)
                val bindAddr = resolveBindInetAddress()
                val socket = openBoundServerSocket(port, bindAddr)
                if (!resources.add(socket)) return@launch
                val localIp = bindAddr?.hostAddress ?: getLocalIpAddress()

                synchronized(this@UsbIpServerService) {
                    if (runResources !== resources) return@launch
                    serverSocket = socket
                    _serverStats.value =
                        ServerRuntimeStats(
                            isRunning = true,
                            listeningIp = localIp,
                            listeningPort = port,
                            activeClientsCount = 0,
                        )
                    Log.i(TAG, "EtherBus USB/IP Server started on $localIp:$port")
                    registerNsdService(port)
                    startUdpResponder(resources)
                    startTcpControlResponder(resources)
                    startStatsMonitor(localIp, resources)
                }

                while (isActive && !socket.isClosed) {
                    val clientSocket: Socket = socket.accept()
                    if (!resources.add(clientSocket)) break
                    synchronized(this@UsbIpServerService) {
                        if (runResources !== resources || !usbIpClientPermits.tryAcquire()) {
                            resources.remove(clientSocket)
                            clientSocket.close()
                            return@synchronized
                        }
                        Log.i(TAG, "Accepted connection from ${clientSocket.inetAddress}")

                        val worker =
                            UsbIpServerWorker(
                                socket = clientSocket,
                                hostManager = container.usbHostManager,
                                onPacketTransferred = { packets, bytes ->
                                    totalPackets.addAndGet(packets)
                                    totalBytes.addAndGet(bytes)
                                },
                                onClientDisconnected = { deadWorker ->
                                    resources.remove(clientSocket)
                                    activeWorkers.remove(deadWorker)
                                    usbIpClientPermits.release()
                                    updateClientCount()
                                },
                            )
                        activeWorkers.add(worker)
                        updateClientCount()
                        try {
                            Thread(worker, "UsbIpWorker-${clientSocket.inetAddress}").start()
                        } catch (e: Exception) {
                            worker.close()
                            throw e
                        }
                    }
                }
            } catch (e: Exception) {
                if (isActive) {
                    Log.e(TAG, "Server socket error: ${e.message}")
                    failure = e.message
                }
            } finally {
                resources.close()
                synchronized(this@UsbIpServerService) {
                    if (runResources === resources) {
                        stopServer()
                        _serverStats.value = _serverStats.value.copy(lastError = failure)
                    }
                }
            }
        }
    }

    private fun registerNsdService(port: Int) {
        try {
            nsdManager = getSystemService(Context.NSD_SERVICE) as? NsdManager
            val rawName = "USBAnywhere-${Build.MODEL.replace(" ", "-")}"
            val serviceInfo =
                NsdServiceInfo().apply {
                    serviceName = rawName
                    serviceType = NSD_SERVICE_TYPE
                    setPort(port)
                }

            registrationListener =
                object : NsdManager.RegistrationListener {
                    override fun onServiceRegistered(registeredInfo: NsdServiceInfo) {
                        Log.i(TAG, "mDNS Service registered: ${registeredInfo.serviceName}")
                    }

                    override fun onRegistrationFailed(serviceInfo: NsdServiceInfo, errorCode: Int) {
                        Log.w(TAG, "mDNS Service registration failed: $errorCode")
                    }

                    override fun onServiceUnregistered(arg0: NsdServiceInfo) {
                        Log.i(TAG, "mDNS Service unregistered successfully")
                    }

                    override fun onUnregistrationFailed(
                        serviceInfo: NsdServiceInfo,
                        errorCode: Int,
                    ) {
                        Log.w(TAG, "mDNS Service unregistration failed: $errorCode")
                    }
                }

            nsdManager?.registerService(
                serviceInfo,
                NsdManager.PROTOCOL_DNS_SD,
                registrationListener,
            )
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

    private fun startUdpResponder(resources: CloseableResources) {
        udpResponderJob?.cancel()
        udpResponderJob = serviceScope.launch {
            var ownedSocket: DatagramSocket? = null
            try {
                val socket = DatagramSocket(DISCOVERY_PORT)
                ownedSocket = socket
                if (!resources.add(socket)) return@launch
                synchronized(this@UsbIpServerService) {
                    if (runResources !== resources) return@launch
                    udpResponderSocket = socket
                }
                val buffer = ByteArray(1024)
                val packet = DatagramPacket(buffer, buffer.size)
                val serverName = "USBANYWHERE_SERVER:${Build.MODEL}"
                val responseBytes = serverName.toByteArray()

                while (isActive && !socket.isClosed) {
                    try {
                        packet.length = buffer.size
                        socket.receive(packet)
                        val receivedStr = String(packet.data, 0, packet.length).trim()
                        if (receivedStr == PROBE_MESSAGE) {
                            val replyPacket =
                                DatagramPacket(
                                    responseBytes,
                                    responseBytes.size,
                                    packet.address,
                                    packet.port,
                                )
                            socket.send(replyPacket)
                            Log.d(TAG, "Replied to UDP discovery probe from ${packet.address}")
                        }
                    } catch (e: Exception) {
                        if (!isActive || socket.isClosed) break
                    }
                }
            } catch (e: Exception) {
                if (isActive) Log.w(TAG, "UDP Responder socket could not bind: ${e.message}")
            } finally {
                ownedSocket?.let {
                    resources.remove(it)
                    it.close()
                }
                synchronized(this@UsbIpServerService) {
                    if (udpResponderSocket === ownedSocket) udpResponderSocket = null
                }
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
        tlsControlJob?.cancel()
        try {
            tlsControlSocket?.close()
        } catch (_: Exception) {}
        tlsControlSocket = null
    }

    /**
     * Mutating control commands are limited to loopback, link-local, RFC1918 and CGNAT
     * (Tailscale/ZeroTier) peers.
     */
    private fun isTrustedControlPeer(addr: java.net.InetAddress?): Boolean {
        if (addr == null) return false
        if (addr.isLoopbackAddress || addr.isSiteLocalAddress || addr.isLinkLocalAddress)
            return true
        val b = addr.address
        return (b.size == 4 && (b[0].toInt() and 0xFF) == 100 && (b[1].toInt() and 0xC0) == 0x40) ||
            (b.size == 16 && (b[0].toInt() and 0xfe) == 0xfc)
    }

    private fun startTcpControlResponder(resources: CloseableResources) {
        tcpControlJob?.cancel()
        tlsControlJob?.cancel()
        tcpControlJob = launchControlListener(resources, secure = false)
        tlsControlJob = launchControlListener(resources, secure = true)
    }

    private fun revokeController(id: String) =
        synchronized(controlMutationLock) {
            ControlAuthorization.get(applicationContext).revoke(id)
            gamepadStreamManager.releaseController(id)
        }

    private fun controlError(code: String, message: String): String =
        org.json.JSONObject().put("status", code).put("message", message).toString()

    private fun launchControlListener(resources: CloseableResources, secure: Boolean) =
        serviceScope.launch {
            var ownedSocket: ServerSocket? = null
            try {
                val ctrlSocket =
                    if (secure) ControlTlsIdentity.createServerSocket()
                    else openBoundServerSocket(DISCOVERY_PORT, resolveBindInetAddress())
                ownedSocket = ctrlSocket
                if (secure) {
                    ctrlSocket.reuseAddress = true
                    ctrlSocket.bind(
                        InetSocketAddress(resolveBindInetAddress(), ControlTlsIdentity.PORT),
                    )
                }
                if (!resources.add(ctrlSocket)) return@launch
                synchronized(this@UsbIpServerService) {
                    if (runResources !== resources) return@launch
                    if (secure) tlsControlSocket = ctrlSocket else tcpControlSocket = ctrlSocket
                }
                while (isActive && !ctrlSocket.isClosed) {
                    val client =
                        try {
                            ctrlSocket.accept()
                        } catch (_: Exception) {
                            break
                        }
                    if (!resources.add(client)) break
                    if (!tcpControlClientPermits.tryAcquire()) {
                        resources.remove(client)
                        try {
                            runCatching { client.close() }
                        } catch (_: Exception) {}
                        continue
                    }
                    val acceptedAtNanos = System.nanoTime()
                    val clientJob =
                        launch(start = kotlinx.coroutines.CoroutineStart.LAZY) {
                            val deadline = launch {
                                delay(TcpControlRequestReader.DEFAULT_TIMEOUT_MILLIS)
                                runCatching { client.close() }
                            }
                            try {
                                client.soTimeout =
                                    TcpControlRequestReader.DEFAULT_TIMEOUT_MILLIS.toInt()
                                if (client is SSLSocket) client.startHandshake()
                                val line =
                                    TcpControlRequestReader.readLine(client, acceptedAtNanos)
                                        ?.trim() ?: ""
                                val response =
                                    synchronized(controlMutationLock) {
                                        coroutineContext.ensureActive()
                                        val request = ControlRequest.parse(line)
                                        val cmd = request.command
                                        val arg = request.argument
                                        val hm = container.usbHostManager
                                        val auth =
                                            if (secure) ControlAuthorization.get(applicationContext)
                                            else null
                                        val address = client.inetAddress.hostAddress.orEmpty()
                                        val controller = auth?.authenticate(request.token, address)
                                        val denial =
                                            request.authorizationError(
                                                secure,
                                                isTrustedControlPeer(client.inetAddress),
                                                controller != null,
                                            )
                                        if (denial != null) {
                                            if (denial == "UNAUTHORIZED")
                                                auth?.reportRejected(address)
                                            controlError(
                                                denial,
                                                "Use paired TLS control on a private LAN or tunnel",
                                            )
                                        } else
                                            when (cmd) {
                                                "PAIR" -> {
                                                    try {
                                                        val payload = org.json.JSONObject(arg)
                                                        val paired =
                                                            checkNotNull(auth)
                                                                .pair(
                                                                    payload.getString("code"),
                                                                    payload.optString("name", "PC"),
                                                                    address,
                                                                    controller?.id,
                                                                )
                                                        if (paired != null && controller != null)
                                                            gamepadStreamManager.releaseController(
                                                                controller.id,
                                                            )
                                                        if (paired == null)
                                                            controlError(
                                                                "DENIED",
                                                                "Pairing code expired, locked, or incorrect",
                                                            )
                                                        else
                                                            org.json
                                                                .JSONObject()
                                                                .put("status", "OK")
                                                                .put(
                                                                    "serverId",
                                                                    ControlTlsIdentity.fingerprint,
                                                                )
                                                                .put("clientId", paired.second.id)
                                                                .put("token", paired.first)
                                                                .toString()
                                                    } catch (_: Exception) {
                                                        controlError(
                                                            "PAIRING_FAILED",
                                                            "Pairing could not be saved; check the controller limit and try a new code",
                                                        )
                                                    }
                                                }
                                                "UNPAIR" -> {
                                                    revokeController(checkNotNull(controller).id)
                                                    org.json
                                                        .JSONObject()
                                                        .put("status", "OK")
                                                        .toString()
                                                }
                                                "LIST" -> {
                                                    val arr = org.json.JSONArray()
                                                    for (d in hm.exportedDevices()) {
                                                        val policyKey =
                                                            "${d.vendorHex}:${d.productHex}"
                                                        val policyStr =
                                                            when (
                                                                com.usbanywhere.data.AppPreferences
                                                                    .getDeviceHandoffPolicy(
                                                                        applicationContext,
                                                                        policyKey,
                                                                    )
                                                            ) {
                                                                com.usbanywhere.gaming.sunshine
                                                                    .DeviceHandoffPolicy
                                                                    .ALWAYS_FORWARD -> "always"
                                                                com.usbanywhere.gaming.sunshine
                                                                    .DeviceHandoffPolicy
                                                                    .ONLY_DURING_STREAM ->
                                                                    "stream_only"
                                                                com.usbanywhere.gaming.sunshine
                                                                    .DeviceHandoffPolicy
                                                                    .ALWAYS_LOCAL -> "manual"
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
                                                    org.json
                                                        .JSONObject()
                                                        .put("devices", arr)
                                                        .toString()
                                                }
                                                "SET_GAMEPAD_SLOTS" -> {
                                                    try {
                                                        val obj = org.json.JSONObject(arg)
                                                        val targetIp = address
                                                        val udpPort =
                                                            obj.optInt(
                                                                "udpPort",
                                                                GamepadUdpBridge.DEFAULT_UDP_PORT,
                                                            )
                                                        val keyB64 = obj.optString("keyBase64", "")
                                                        val keyBytes =
                                                            android.util.Base64.decode(
                                                                keyB64,
                                                                android.util.Base64.DEFAULT,
                                                            )
                                                        require(
                                                            keyBytes.size == 32 &&
                                                                udpPort in 1024..65535,
                                                        )
                                                        val configHash =
                                                            obj.optString("configHash", "")
                                                        val leaseTtlMs =
                                                            obj.optLong(
                                                                "leaseTtlMs",
                                                                GamepadLeaseReducer
                                                                    .DEFAULT_LEASE_TTL_MS,
                                                            )
                                                        val arr =
                                                            obj.optJSONArray("bindings")
                                                                ?: org.json.JSONArray()
                                                        val list =
                                                            mutableListOf<BoundGamepadSlotSpec>()
                                                        require(arr.length() <= 4)
                                                        for (i in 0 until arr.length()) {
                                                            val item = arr.getJSONObject(i)
                                                            val hw =
                                                                item
                                                                    .optString("hardwareId", "")
                                                                    .trim()
                                                                    .lowercase()
                                                            val slotIdx =
                                                                item.optInt("slotIndex", 0)
                                                            val label =
                                                                item.optString(
                                                                    "label",
                                                                    "Virtual Pad $slotIdx",
                                                                )
                                                            val profile =
                                                                item.optString("profile", "Xbox360")
                                                            val serial =
                                                                if (item.isNull("serial")) null
                                                                else
                                                                    item
                                                                        .optString("serial", "")
                                                                        .trim()
                                                                        .ifEmpty { null }
                                                            require(
                                                                hw.matches(
                                                                    Regex(
                                                                        "[0-9a-f]{4}:[0-9a-f]{4}",
                                                                    ),
                                                                ) && slotIdx in 1..4,
                                                            )
                                                            require(
                                                                list.none {
                                                                    it.slotIndex == slotIdx
                                                                },
                                                            )
                                                            list.add(
                                                                BoundGamepadSlotSpec(
                                                                    slotIdx,
                                                                    hw,
                                                                    label,
                                                                    profile,
                                                                    serial,
                                                                ),
                                                            )
                                                        }
                                                        gamepadStreamManager.applySlotBindings(
                                                            ownerId = checkNotNull(controller).id,
                                                            targetIp = targetIp,
                                                            udpPort = udpPort,
                                                            key = keyBytes,
                                                            configHash = configHash,
                                                            leaseTtlMs = leaseTtlMs,
                                                            bindings = list,
                                                        )
                                                        if (
                                                            gamepadWatchJob == null ||
                                                                gamepadWatchJob?.isActive != true
                                                        ) {
                                                            gamepadWatchJob = serviceScope.launch {
                                                                hm.connectedDevices.collect {
                                                                    gamepadStreamManager
                                                                        .reconcileDevices()
                                                                }
                                                            }
                                                        }
                                                        org.json
                                                            .JSONObject()
                                                            .put("status", "OK")
                                                            .put("boundCount", list.size)
                                                            .toString()
                                                    } catch (_: Exception) {
                                                        Log.w(
                                                            TAG,
                                                            "Gamepad configuration rejected",
                                                        )
                                                        org.json
                                                            .JSONObject()
                                                            .put("status", "ERROR")
                                                            .put(
                                                                "message",
                                                                "Invalid gamepad configuration or another PC owns the active lease",
                                                            )
                                                            .toString()
                                                    }
                                                }
                                                "SET_POLICY" -> {
                                                    val sub = arg.split(" ", limit = 2)
                                                    val hwKey =
                                                        sub.getOrNull(0)?.trim()?.uppercase() ?: ""
                                                    val polStr =
                                                        sub.getOrNull(1)?.trim()?.lowercase() ?: ""
                                                    val hwRegex = Regex("^[0-9A-F]{4}:[0-9A-F]{4}$")
                                                    val mapped =
                                                        when (polStr) {
                                                            "always" ->
                                                                com.usbanywhere.gaming.sunshine
                                                                    .DeviceHandoffPolicy
                                                                    .ALWAYS_FORWARD
                                                            "stream_only" ->
                                                                com.usbanywhere.gaming.sunshine
                                                                    .DeviceHandoffPolicy
                                                                    .ONLY_DURING_STREAM
                                                            "manual" ->
                                                                com.usbanywhere.gaming.sunshine
                                                                    .DeviceHandoffPolicy
                                                                    .ALWAYS_LOCAL
                                                            else -> null
                                                        }
                                                    if (!hwRegex.matches(hwKey) || mapped == null) {
                                                        org.json
                                                            .JSONObject()
                                                            .put("status", "ERROR")
                                                            .put(
                                                                "message",
                                                                "Invalid hwId or policy",
                                                            )
                                                            .toString()
                                                    } else {
                                                        com.usbanywhere.data.AppPreferences
                                                            .setDeviceHandoffPolicy(
                                                                applicationContext,
                                                                hwKey,
                                                                mapped,
                                                            )
                                                        org.json
                                                            .JSONObject()
                                                            .put("status", "OK")
                                                            .put("hwid", hwKey.lowercase())
                                                            .put("policy", polStr)
                                                            .toString()
                                                    }
                                                }
                                                "BIND" -> {
                                                    if (!isValidBusId(arg)) {
                                                        org.json
                                                            .JSONObject()
                                                            .put("status", "ERROR")
                                                            .put("busid", arg)
                                                            .put("message", "Invalid BusId")
                                                            .toString()
                                                    } else {
                                                        val target =
                                                            hm.connectedDevices.value.find {
                                                                it.busId == arg
                                                            }
                                                        if (target == null) {
                                                            org.json
                                                                .JSONObject()
                                                                .put("status", "ERROR")
                                                                .put("busid", arg)
                                                                .put("message", "Device not found")
                                                                .toString()
                                                        } else {
                                                            if (!hm.setDeviceShared(arg, true)) {
                                                                Log.w(
                                                                    TAG,
                                                                    "Blocked remote BIND on device $arg",
                                                                )
                                                                org.json
                                                                    .JSONObject()
                                                                    .put("status", "DENIED")
                                                                    .put("busid", arg)
                                                                    .put(
                                                                        "message",
                                                                        "Storage device must be shared locally on host",
                                                                    )
                                                                    .toString()
                                                            } else {
                                                                org.json
                                                                    .JSONObject()
                                                                    .put("status", "OK")
                                                                    .put("busid", arg)
                                                                    .toString()
                                                            }
                                                        }
                                                    }
                                                }
                                                "UNBIND" -> {
                                                    if (!isValidBusId(arg)) {
                                                        org.json
                                                            .JSONObject()
                                                            .put("status", "ERROR")
                                                            .put("busid", arg)
                                                            .put("message", "Invalid BusId")
                                                            .toString()
                                                    } else {
                                                        hm.setDeviceShared(arg, false)
                                                        org.json
                                                            .JSONObject()
                                                            .put("status", "OK")
                                                            .put("busid", arg)
                                                            .toString()
                                                    }
                                                }
                                                "STATUS" -> {
                                                    val versionName =
                                                        try {
                                                            @Suppress("DEPRECATION")
                                                            packageManager
                                                                .getPackageInfo(packageName, 0)
                                                                .versionName ?: "unknown"
                                                        } catch (_: Exception) {
                                                            "unknown"
                                                        }
                                                    org.json
                                                        .JSONObject()
                                                        .put("status", "OK")
                                                        .put("version", versionName)
                                                        .put("platform", "android")
                                                        .put("controlAuth", "tls-pinned-token-v1")
                                                        .put("tlsPort", ControlTlsIdentity.PORT)
                                                        .put(
                                                            "tlsReady",
                                                            tlsControlSocket?.isClosed == false,
                                                        )
                                                        .toString()
                                                }
                                                else ->
                                                    org.json
                                                        .JSONObject()
                                                        .put("status", "ERROR")
                                                        .put("message", "Unknown command")
                                                        .toString()
                                            }
                                    }
                                val out = client.getOutputStream()
                                out.write((response + "\n").toByteArray(Charsets.UTF_8))
                                out.flush()
                            } catch (e: SocketTimeoutException) {
                                Log.d(
                                    TAG,
                                    "TCP control request from ${client.inetAddress} timed out",
                                )
                            } catch (e: Exception) {
                                Log.d(
                                    TAG,
                                    "TCP control client ${client.inetAddress} failed: ${e.javaClass.simpleName}",
                                )
                            } finally {
                                deadline.cancel()
                            }
                        }
                    clientJob.invokeOnCompletion {
                        resources.remove(client)
                        try {
                            client.close()
                        } catch (_: Exception) {}
                        tcpControlClientPermits.release()
                    }
                    clientJob.start()
                }
            } catch (e: Exception) {
                if (isActive)
                    Log.w(TAG, "Control listener (TLS=$secure) failed: ${e.javaClass.simpleName}")
            } finally {
                ownedSocket?.let {
                    resources.remove(it)
                    try {
                        it.close()
                    } catch (_: java.io.IOException) {}
                }
                synchronized(this@UsbIpServerService) {
                    if (tcpControlSocket === ownedSocket) tcpControlSocket = null
                    if (tlsControlSocket === ownedSocket) tlsControlSocket = null
                }
            }
        }

    private fun startStatsMonitor(ip: String, resources: CloseableResources) {
        statsJob?.cancel()
        statsJob = serviceScope.launch {
            while (isActive) {
                delay(1000)
                synchronized(this@UsbIpServerService) {
                    if (runResources !== resources) return@launch
                    val now = System.nanoTime()
                    val currentPackets = totalPackets.get()
                    val deltaPackets = currentPackets - lastPacketCount
                    val deltaSec = (now - lastStatsTimestamp) / 1_000_000_000.0
                    val hz = if (deltaSec > 0) deltaPackets / deltaSec else 0.0

                    lastPacketCount = currentPackets
                    lastStatsTimestamp = now

                    _serverStats.value =
                        _serverStats.value.copy(
                            isRunning = true,
                            listeningIp = ip,
                            activeClientsCount = activeWorkers.size,
                            totalPacketsSent = currentPackets,
                            totalBytesSent = totalBytes.get(),
                            currentPollingRateHz = hz,
                        )
                }
            }
        }
    }

    private fun updateClientCount() {
        _serverStats.value =
            _serverStats.value.copy(
                activeClientsCount = activeWorkers.size,
            )
    }

    @Synchronized
    private fun stopServer() {
        val resources = runResources
        runResources = null
        acceptJob?.cancel()
        statsJob?.cancel()
        resources?.close()
        unregisterNsdService()
        stopUdpResponder()
        synchronized(controlMutationLock) {
            gamepadWatchJob?.cancel()
            gamepadWatchJob = null
            gamepadStreamManager.shutdown()
        }
        for (w in activeWorkers) {
            w.requestClose()
        }
        activeWorkers.clear()
        try {
            serverSocket?.close()
        } catch (_: Exception) {}
        serverSocket = null

        _serverStats.value =
            ServerRuntimeStats(
                isRunning = false,
                listeningIp = "0.0.0.0",
                activeClientsCount = 0,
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
