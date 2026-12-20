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
import com.usbanywhere.AppContainer
import com.usbanywhere.MainActivity
import com.usbanywhere.data.AppPreferences
import com.usbanywhere.data.ServerRuntimeStats
import com.usbanywhere.security.ControlAuthorization
import java.net.Inet4Address
import java.net.NetworkInterface
import java.net.ServerSocket
import java.net.Socket
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.Semaphore
import java.util.concurrent.atomic.AtomicLong
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch

class UsbIpServerService : Service() {

    companion object {
        private const val TAG = "UsbIpServerService"
        private const val CHANNEL_ID = "usbanywhere_server_channel"
        private const val NOTIFICATION_ID = 3240
        private const val MAX_USBIP_CLIENTS = 16
        private val BUSID_REGEX = Regex("^\\d+-[\\d.]+$")

        internal fun isValidBusId(busId: String?): Boolean =
            !busId.isNullOrBlank() && BUSID_REGEX.matches(busId.trim())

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

    private val serviceScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val container by lazy { AppContainer(applicationContext) }
    private val controlPlane by lazy {
        ControlPlaneServer(
            appContext = applicationContext,
            scope = serviceScope,
            hostManager = container.usbHostManager,
            gamepadStreamManager = container.gamepadStreamManager,
            controlAuthorizationProvider = { container.controlAuthorization },
            onTlsStatusChanged = { ready, error ->
                _serverStats.update {
                    it.copy(controlTlsReady = ready, controlTlsError = error)
                }
            },
        )
    }

    private var nsdManager: NsdManager? = null
    private var registrationListener: NsdManager.RegistrationListener? = null
    private var runResources: CloseableResources? = null

    private var wakeLock: PowerManager.WakeLock? = null
    private var wifiLock: WifiManager.WifiLock? = null

    private val activeWorkers = CopyOnWriteArrayList<UsbIpServerWorker>()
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

    private fun revokeController(id: String) {
        controlPlane.revokeController(id)
    }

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
        val port = AppPreferences.getServerPort(applicationContext)

        val notification: Notification =
            NotificationCompat.Builder(this, CHANNEL_ID)
                .setContentTitle("EtherBus sharing active")
                .setContentText("Listening on port $port (OTG USB/IP)")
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

    @Synchronized
    private fun startServer() {
        if (acceptJob?.isActive == true) return

        val resources = CloseableResources()
        runResources = resources
        acceptJob = serviceScope.launch {
            var failure: String? = null
            try {
                val port = AppPreferences.getServerPort(applicationContext)
                val bindAddr =
                    resolveBindInetAddress(AppPreferences.getBindAddress(applicationContext))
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
                    controlPlane.start(resources, bindAddr)
                    startStatsMonitor(localIp, resources)
                }

                while (isActive && !socket.isClosed) {
                    val clientSocket: Socket = socket.accept()
                    if (!ControlPlaneServer.isTrustedControlPeer(clientSocket.inetAddress)) {
                        // USB/IP has no authentication layer; surface unexpected routable sources
                        // so users can tighten the network boundary (firewall or VPN).
                        Log.w(
                            TAG,
                            "USB/IP client ${clientSocket.inetAddress} is outside private address ranges",
                        )
                    }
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
                    failure = e.message ?: e.javaClass.simpleName
                }
            } finally {
                resources.close()
                synchronized(this@UsbIpServerService) {
                    if (runResources === resources) {
                        stopServer()
                        _serverStats.update { it.copy(lastError = failure) }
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

                    _serverStats.update {
                        it.copy(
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
    }

    private fun updateClientCount() {
        _serverStats.update { it.copy(activeClientsCount = activeWorkers.size) }
    }

    @Synchronized
    private fun stopServer() {
        val resources = runResources
        runResources = null
        acceptJob?.cancel()
        statsJob?.cancel()
        resources?.close()
        unregisterNsdService()
        controlPlane.stop()
        for (w in activeWorkers) {
            w.requestClose()
        }
        activeWorkers.clear()
        runCatching { serverSocket?.close() }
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
