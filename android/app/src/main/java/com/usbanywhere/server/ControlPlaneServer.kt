package com.usbanywhere.server

import android.content.Context
import android.os.Build
import android.util.Base64
import android.util.Log
import com.etherbus.core.ControlRequest
import com.etherbus.core.RemoteHostMetricsSnapshot
import com.usbanywhere.data.AppPreferences
import com.usbanywhere.gaming.sunshine.DeviceHandoffPolicy
import com.usbanywhere.security.ControlAuthorization
import com.usbanywhere.security.ControlTlsIdentity
import com.usbanywhere.security.PairedController
import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.SocketTimeoutException
import java.util.concurrent.Semaphore
import javax.net.ssl.SSLSocket
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import org.json.JSONArray
import org.json.JSONObject

internal fun resolveBindInetAddress(rawAddress: String): InetAddress? {
    val trimmed = rawAddress.trim()
    if (
        trimmed.isEmpty() ||
            trimmed == "0.0.0.0" ||
            trimmed == "::" ||
            trimmed.equals("any", ignoreCase = true)
    ) {
        return null
    }
    if (!AppPreferences.isValidBindAddress(trimmed)) {
        throw IOException("Invalid configured bind address: '$trimmed'")
    }
    return try {
        InetAddress.getByName(trimmed)
    } catch (e: Exception) {
        throw IOException("Could not resolve configured bind address '$trimmed': ${e.message}", e)
    }
}

/**
 * Opens a TCP listening socket on [port]. When [bindAddr] is explicitly configured, fails closed on
 * bind failure rather than silently falling back to wildcard 0.0.0.0.
 */
internal fun openBoundServerSocket(port: Int, bindAddr: InetAddress?): ServerSocket {
    val socket = ServerSocket()
    try {
        socket.reuseAddress = true
        if (bindAddr == null) {
            socket.bind(InetSocketAddress(port), 50)
        } else {
            socket.bind(InetSocketAddress(bindAddr, port), 50)
        }
        return socket
    } catch (e: IOException) {
        runCatching { socket.close() }
        if (bindAddr != null) {
            throw IOException(
                "Failed to bind to configured address ${bindAddr.hostAddress}:$port (${e.message})",
                e,
            )
        }
        throw e
    }
}

/**
 * Opens a UDP listening socket on [port]. Uses wildcard binding when [bindAddr] is null so LAN
 * broadcast discovery probes arrive; fails closed on explicit [bindAddr] so discovery replies never
 * leak onto unintended interfaces.
 */
internal fun openBoundDatagramSocket(port: Int, bindAddr: InetAddress?): DatagramSocket {
    val socket = DatagramSocket(null)
    try {
        socket.reuseAddress = true
        if (bindAddr == null) {
            socket.bind(InetSocketAddress(port))
        } else {
            socket.bind(InetSocketAddress(bindAddr, port))
        }
        return socket
    } catch (e: IOException) {
        runCatching { socket.close() }
        if (bindAddr != null) {
            throw IOException(
                "Failed to bind UDP discovery to ${bindAddr.hostAddress}:$port (${e.message})",
                e,
            )
        }
        throw e
    }
}

/**
 * Handles the EtherBus discovery and control plane:
 * - UDP 3241 LAN discovery probe responder
 * - TCP 3241 read-only control responder (LIST, STATUS)
 * - TLS 3246 paired control responder (PAIR, UNPAIR, BIND, UNBIND, SET_POLICY, SET_GAMEPAD_SLOTS)
 */
internal class ControlPlaneServer(
    private val appContext: Context,
    private val scope: CoroutineScope,
    private val hostManager: UsbHostManager,
    private val gamepadStreamManager: UsbGamepadStreamManager,
    private val controlAuthorizationProvider: () -> ControlAuthorization,
    private val onTlsStatusChanged: (ready: Boolean, error: String?) -> Unit,
) {
    companion object {
        private const val TAG = "ControlPlaneServer"
        const val DISCOVERY_PORT = AppPreferences.RESERVED_DISCOVERY_PORT
        private const val MAX_TCP_CONTROL_CLIENTS = 32
        internal const val PROBE_MESSAGE = "USBANYWHERE_DISCOVERY_PROBE"
        internal const val LEGACY_PROBE_MESSAGE = "USBANYWHERE_DISCOVER"
        private val HW_ID_UPPER_REGEX = Regex("^[0-9A-F]{4}:[0-9A-F]{4}$")
        private val HW_ID_LOWER_REGEX = Regex("[0-9a-f]{4}:[0-9a-f]{4}")

        internal fun isValidDiscoveryProbe(message: String): Boolean =
            message == PROBE_MESSAGE || message == LEGACY_PROBE_MESSAGE

        /**
         * Mutating control commands are limited to loopback, link-local, RFC1918 and CGNAT
         * (Tailscale/ZeroTier) peers.
         */
        fun isTrustedControlPeer(addr: InetAddress?): Boolean {
            if (addr == null) return false
            if (addr.isLoopbackAddress || addr.isSiteLocalAddress || addr.isLinkLocalAddress) {
                return true
            }
            val b = addr.address
            return (b.size == 4 &&
                (b[0].toInt() and 0xFF) == 100 &&
                (b[1].toInt() and 0xC0) == 0x40) ||
                (b.size == 16 && (b[0].toInt() and 0xfe) == 0xfc)
        }
    }

    private val controlMutationLock = Any()
    private val lifecycleLock = Any()
    private val tcpControlClientPermits = Semaphore(MAX_TCP_CONTROL_CLIENTS)
    private val startedElapsedMs = android.os.SystemClock.elapsedRealtime()
    private val authRejectionsCount = java.util.concurrent.atomic.AtomicLong(0L)

    @Volatile private var currentResources: CloseableResources? = null
    @Volatile private var udpResponderSocket: DatagramSocket? = null
    @Volatile private var tcpControlSocket: ServerSocket? = null
    @Volatile private var tlsControlSocket: ServerSocket? = null
    @Volatile private var lastTlsError: String? = null

    private var udpResponderJob: Job? = null
    private var tcpControlJob: Job? = null
    private var tlsControlJob: Job? = null
    private var gamepadWatchJob: Job? = null

    val isTlsReady: Boolean
        get() = tlsControlSocket?.isClosed == false

    fun start(resources: CloseableResources, bindAddress: InetAddress?) {
        synchronized(lifecycleLock) {
            currentResources = resources
            lastTlsError = null
        }
        startUdpResponder(resources, bindAddress)
        tcpControlJob?.cancel()
        tlsControlJob?.cancel()
        tcpControlJob = launchControlListener(resources, bindAddress, secure = false)
        tlsControlJob = launchControlListener(resources, bindAddress, secure = true)
    }

    fun stop() {
        synchronized(lifecycleLock) { currentResources = null }
        udpResponderJob?.cancel()
        udpResponderJob = null
        runCatching { udpResponderSocket?.close() }
        udpResponderSocket = null

        tcpControlJob?.cancel()
        tcpControlJob = null
        runCatching { tcpControlSocket?.close() }
        tcpControlSocket = null

        tlsControlJob?.cancel()
        tlsControlJob = null
        runCatching { tlsControlSocket?.close() }
        tlsControlSocket = null

        lastTlsError = null
        synchronized(controlMutationLock) {
            gamepadWatchJob?.cancel()
            gamepadWatchJob = null
            gamepadStreamManager.shutdown()
        }
        onTlsStatusChanged(false, null)
    }

    fun revokeController(id: String) =
        synchronized(controlMutationLock) {
            controlAuthorizationProvider().revoke(id)
            gamepadStreamManager.releaseController(id)
        }

    private fun startUdpResponder(resources: CloseableResources, bindAddress: InetAddress?) {
        udpResponderJob?.cancel()
        udpResponderJob = scope.launch {
            var ownedSocket: DatagramSocket? = null
            try {
                val socket = openBoundDatagramSocket(DISCOVERY_PORT, bindAddress)
                ownedSocket = socket
                if (!resources.add(socket)) return@launch
                if (currentResources !== resources) return@launch
                udpResponderSocket = socket

                val buffer = ByteArray(1024)
                val packet = DatagramPacket(buffer, buffer.size)
                val serverName = "USBANYWHERE_SERVER:${Build.MODEL}"
                val responseBytes = serverName.toByteArray()

                while (isActive && !socket.isClosed) {
                    try {
                        packet.length = buffer.size
                        socket.receive(packet)
                        val receivedStr = String(packet.data, 0, packet.length).trim()
                        if (isValidDiscoveryProbe(receivedStr)) {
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
                    } catch (_: Exception) {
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
                if (udpResponderSocket === ownedSocket) udpResponderSocket = null
            }
        }
    }

    private fun launchControlListener(
        resources: CloseableResources,
        bindAddress: InetAddress?,
        secure: Boolean,
    ): Job = scope.launch {
        var ownedSocket: ServerSocket? = null
        try {
            val ctrlSocket =
                if (secure) {
                    val created = ControlTlsIdentity.createServerSocket()
                    try {
                        created.reuseAddress = true
                        created.bind(InetSocketAddress(bindAddress, ControlTlsIdentity.PORT))
                        created
                    } catch (e: Exception) {
                        runCatching { created.close() }
                        throw e
                    }
                } else {
                    openBoundServerSocket(DISCOVERY_PORT, bindAddress)
                }
            ownedSocket = ctrlSocket
            if (!resources.add(ctrlSocket)) return@launch
            val active =
                synchronized(lifecycleLock) {
                    if (currentResources !== resources) {
                        false
                    } else {
                        if (secure) {
                            tlsControlSocket = ctrlSocket
                            lastTlsError = null
                            onTlsStatusChanged(true, null)
                        } else {
                            tcpControlSocket = ctrlSocket
                        }
                        true
                    }
                }
            if (!active) return@launch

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
                    runCatching { client.close() }
                    continue
                }
                val acceptedAtNanos = System.nanoTime()
                val clientJob =
                    launch(start = CoroutineStart.LAZY) {
                        val deadline = launch {
                            delay(TcpControlRequestReader.DEFAULT_TIMEOUT_MILLIS)
                            runCatching { client.close() }
                        }
                        try {
                            client.soTimeout =
                                TcpControlRequestReader.DEFAULT_TIMEOUT_MILLIS.toInt()
                            if (client is SSLSocket) client.startHandshake()
                            val line =
                                TcpControlRequestReader.readLine(client, acceptedAtNanos)?.trim()
                            if (line.isNullOrEmpty()) return@launch
                            val response =
                                synchronized(controlMutationLock) {
                                    coroutineContext.ensureActive()
                                    handleControlRequest(line, client.inetAddress, secure)
                                }
                            val out = client.getOutputStream()
                            out.write((response + "\n").toByteArray(Charsets.UTF_8))
                            out.flush()
                        } catch (_: SocketTimeoutException) {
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
                    runCatching { client.close() }
                    tcpControlClientPermits.release()
                }
                clientJob.start()
            }
        } catch (e: Exception) {
            if (isActive && currentResources === resources) {
                val detail = e.message?.takeIf { it.isNotBlank() } ?: e.javaClass.simpleName
                Log.w(TAG, "Control listener (TLS=$secure) failed: $detail")
                if (secure) {
                    lastTlsError = detail
                    onTlsStatusChanged(false, detail)
                }
            }
        } finally {
            ownedSocket?.let {
                resources.remove(it)
                runCatching { it.close() }
            }
            if (tcpControlSocket === ownedSocket) tcpControlSocket = null
            if (tlsControlSocket === ownedSocket) {
                tlsControlSocket = null
                if (currentResources === resources && lastTlsError == null) {
                    onTlsStatusChanged(false, null)
                }
            }
        }
    }

    private fun handleControlRequest(
        line: String,
        peerAddress: InetAddress?,
        secure: Boolean,
    ): String {
        val request = ControlRequest.parse(line)
        val auth = if (secure) controlAuthorizationProvider() else null
        val address = peerAddress?.hostAddress.orEmpty()
        val controller = auth?.authenticate(request.token, address)
        val denial =
            request.authorizationError(
                secure,
                isTrustedControlPeer(peerAddress),
                controller != null,
            )
        if (denial != null) {
            if (denial == "UNAUTHORIZED") {
                authRejectionsCount.incrementAndGet()
            }
            if (
                denial == "UNAUTHORIZED" &&
                    request.command != "VERIFY" &&
                    auth?.isRecentlyRevokedToken(request.token) != true
            ) {
                auth?.reportRejected(address)
            }
            return controlError(denial, "Use paired TLS control on a private LAN or tunnel")
        }

        return when (request.command) {
            "PAIR" -> handlePair(checkNotNull(auth), request.argument, address, controller)
            "UNPAIR" -> handleUnpair(checkNotNull(controller))
            "VERIFY" -> JSONObject().put("status", "OK").toString()
            "LIST" -> handleList()
            "METRICS" -> handleMetrics()
            "SET_GAMEPAD_SLOTS" ->
                handleSetGamepadSlots(request.argument, address, checkNotNull(controller))
            "SET_POLICY" -> handleSetPolicy(request.argument)
            "BIND" -> handleBind(request.argument)
            "UNBIND" -> handleUnbind(request.argument)
            "STATUS" -> handleStatus()
            else -> controlError("ERROR", "Unknown command")
        }
    }

    private fun handlePair(
        auth: ControlAuthorization,
        arg: String,
        address: String,
        existingController: PairedController?,
    ): String {
        return try {
            val payload = JSONObject(arg)
            val paired =
                auth.pair(
                    payload.getString("code"),
                    payload.optString("name", "PC"),
                    address,
                    existingController?.id,
                )
            if (paired != null && existingController != null) {
                gamepadStreamManager.releaseController(existingController.id)
            }
            if (paired == null) {
                controlError("DENIED", "Pairing code expired, locked, or incorrect")
            } else {
                JSONObject()
                    .put("status", "OK")
                    .put("serverId", ControlTlsIdentity.fingerprint)
                    .put("clientId", paired.second.id)
                    .put("token", paired.first)
                    .toString()
            }
        } catch (_: Exception) {
            controlError(
                "PAIRING_FAILED",
                "Pairing could not be saved; check the controller limit and try a new code",
            )
        }
    }

    private fun handleUnpair(controller: PairedController): String {
        revokeController(controller.id)
        return JSONObject().put("status", "OK").toString()
    }

    private fun handleList(): String {
        val arr = JSONArray()
        for (d in hostManager.exportedDevices()) {
            val policyKey = "${d.vendorHex}:${d.productHex}"
            val policyStr =
                when (AppPreferences.getDeviceHandoffPolicy(appContext, policyKey)) {
                    DeviceHandoffPolicy.ALWAYS_FORWARD -> "always"
                    DeviceHandoffPolicy.ONLY_DURING_STREAM -> "stream_only"
                    DeviceHandoffPolicy.ALWAYS_LOCAL -> "manual"
                }
            arr.put(
                JSONObject()
                    .put("busid", d.busId)
                    .put("vid", d.vendorHex.lowercase())
                    .put("pid", d.productHex.lowercase())
                    .put("description", d.friendlyName)
                    .put("shared", d.isShared)
                    .put("attached", d.isAttached)
                    .put("policy", policyStr),
            )
        }
        return JSONObject().put("status", "OK").put("devices", arr).toString()
    }

    private fun handleSetGamepadSlots(
        arg: String,
        targetIp: String,
        controller: PairedController,
    ): String {
        return try {
            val obj = JSONObject(arg)
            val udpPort = obj.optInt("udpPort", GamepadUdpBridge.DEFAULT_UDP_PORT)
            val keyB64 = obj.optString("keyBase64", "")
            val keyBytes = Base64.decode(keyB64, Base64.DEFAULT)
            require(keyBytes.size == 32 && udpPort in 1024..65535)
            val configHash = obj.optString("configHash", "")
            val leaseTtlMs = obj.optLong("leaseTtlMs", GamepadLeaseReducer.DEFAULT_LEASE_TTL_MS)
            val arr = obj.optJSONArray("bindings") ?: JSONArray()
            val list = mutableListOf<BoundGamepadSlotSpec>()
            require(arr.length() <= 4)
            for (i in 0 until arr.length()) {
                val item = arr.getJSONObject(i)
                val hw = item.optString("hardwareId", "").trim().lowercase()
                val slotIdx = item.optInt("slotIndex", 0)
                val label = item.optString("label", "Virtual Pad $slotIdx")
                val profile = item.optString("profile", "Xbox360")
                val serial =
                    if (item.isNull("serial")) null
                    else item.optString("serial", "").trim().ifEmpty { null }
                require(HW_ID_LOWER_REGEX.matches(hw) && slotIdx in 1..4)
                require(list.none { it.slotIndex == slotIdx })
                list.add(BoundGamepadSlotSpec(slotIdx, hw, label, profile, serial))
            }
            gamepadStreamManager.applySlotBindings(
                ownerId = controller.id,
                targetIp = targetIp,
                udpPort = udpPort,
                key = keyBytes,
                configHash = configHash,
                leaseTtlMs = leaseTtlMs,
                bindings = list,
            )
            if (gamepadWatchJob == null || gamepadWatchJob?.isActive != true) {
                gamepadWatchJob = scope.launch {
                    hostManager.connectedDevices.collect { gamepadStreamManager.reconcileDevices() }
                }
            }
            JSONObject().put("status", "OK").put("boundCount", list.size).toString()
        } catch (_: Exception) {
            Log.w(TAG, "Gamepad configuration rejected")
            controlError(
                "ERROR",
                "Invalid gamepad configuration or another PC owns the active lease",
            )
        }
    }

    private fun handleSetPolicy(arg: String): String {
        val sub = arg.split(" ", limit = 2)
        val hwKey = sub.getOrNull(0)?.trim()?.uppercase() ?: ""
        val polStr = sub.getOrNull(1)?.trim()?.lowercase() ?: ""
        val mapped =
            when (polStr) {
                "always" -> DeviceHandoffPolicy.ALWAYS_FORWARD
                "stream_only" -> DeviceHandoffPolicy.ONLY_DURING_STREAM
                "manual" -> DeviceHandoffPolicy.ALWAYS_LOCAL
                else -> null
            }
        return if (!HW_ID_UPPER_REGEX.matches(hwKey) || mapped == null) {
            controlError("ERROR", "Invalid hwId or policy")
        } else {
            AppPreferences.setDeviceHandoffPolicy(appContext, hwKey, mapped)
            JSONObject()
                .put("status", "OK")
                .put("hwid", hwKey.lowercase())
                .put("policy", polStr)
                .toString()
        }
    }

    private fun handleBind(busId: String): String {
        if (!UsbIpServerService.isValidBusId(busId)) {
            return JSONObject()
                .put("status", "ERROR")
                .put("busid", busId)
                .put("message", "Invalid BusId")
                .toString()
        }
        val target = hostManager.connectedDevices.value.find { it.busId == busId }
        if (target == null) {
            return JSONObject()
                .put("status", "ERROR")
                .put("busid", busId)
                .put("message", "Device not found")
                .toString()
        }
        if (!hostManager.setDeviceShared(busId, true)) {
            Log.w(TAG, "Blocked remote BIND on device $busId")
            return JSONObject()
                .put("status", "DENIED")
                .put("busid", busId)
                .put("message", "Storage device must be shared locally on host")
                .toString()
        }
        return JSONObject().put("status", "OK").put("busid", busId).toString()
    }

    private fun handleUnbind(busId: String): String {
        if (!UsbIpServerService.isValidBusId(busId)) {
            return JSONObject()
                .put("status", "ERROR")
                .put("busid", busId)
                .put("message", "Invalid BusId")
                .toString()
        }
        hostManager.setDeviceShared(busId, false)
        return JSONObject().put("status", "OK").put("busid", busId).toString()
    }

    private fun handleMetrics(): String {
        val devices = hostManager.exportedDevices()
        val uptimeSec =
            ((android.os.SystemClock.elapsedRealtime() - startedElapsedMs) / 1000L).coerceAtLeast(
                0L,
            )
        return RemoteHostMetricsSnapshot(
                uptimeSeconds = uptimeSec,
                activeSessions = devices.count { it.isAttached },
                exportedDevices = devices.size,
                gamepadPacketsSent = GamepadUdpBridge.totalPacketsSent.get(),
                rumblePacketsHandled = GamepadUdpBridge.totalRumbleReceived.get(),
                authRejections = authRejectionsCount.get(),
                usbUrbErrors = null,
            )
            .toJsonLine()
    }

    private fun handleStatus(): String {
        val versionName =
            try {
                @Suppress("DEPRECATION")
                appContext.packageManager.getPackageInfo(appContext.packageName, 0).versionName
                    ?: "unknown"
            } catch (_: Exception) {
                "unknown"
            }
        val obj =
            JSONObject()
                .put("status", "OK")
                .put("version", versionName)
                .put("platform", "android")
                .put("controlAuth", "tls-pinned-token-v1")
                .put("tlsPort", ControlTlsIdentity.PORT)
                .put("tlsReady", isTlsReady)
        lastTlsError?.let { obj.put("tlsError", it) }
        return obj.toString()
    }

    private fun controlError(code: String, message: String): String =
        JSONObject().put("status", code).put("message", message).toString()
}
