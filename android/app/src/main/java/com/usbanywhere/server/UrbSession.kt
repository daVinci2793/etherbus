package com.usbanywhere.server

import android.hardware.usb.UsbConstants
import android.hardware.usb.UsbDeviceConnection
import android.hardware.usb.UsbRequest
import android.util.Log
import com.etherbus.core.UsbIpTransferRules
import com.usbanywhere.protocol.UsbIpCmdSubmit
import com.usbanywhere.protocol.UsbIpConstants
import com.usbanywhere.protocol.UsbIpUrb
import java.io.DataOutputStream
import java.nio.ByteBuffer
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Future
import java.util.concurrent.TimeUnit
import java.util.concurrent.TimeoutException
import java.util.concurrent.atomic.AtomicLong

/**
 * Executes the URBs of one attached device, the way the Linux usbip stub does:
 * - bulk/interrupt URBs are queued asynchronously with [UsbRequest] (or native usbfs) and completed
 *   by a reaper thread, so an interrupt IN that waits for input (gamepad idle) never times out and
 *   never blocks other traffic;
 * - control URBs run in order on their own bounded executor thread;
 * - UNLINK cancels the URB, removes queued control tasks, and suppresses its RET_SUBMIT;
 * - errors are reported as negative errno values;
 * - SET_CONFIGURATION / SET_INTERFACE are handled through the Android API.
 */
class UrbSession(
    private val busId: String,
    private val connection: UsbDeviceConnection,
    private val hostManager: UsbHostManager,
    private val output: DataOutputStream,
    private val onPacketTransferred: (packets: Long, bytes: Long) -> Unit,
    private val onFatal: () -> Unit,
) {
    companion object {
        private const val TAG = "UrbSession"
        private const val REAP_POLL_MS = 250L

        const val ACTION_PASSTHROUGH = ControlTransferRunner.ACTION_PASSTHROUGH
        const val ACTION_SET_CONFIGURATION = ControlTransferRunner.ACTION_SET_CONFIGURATION
        const val ACTION_SET_INTERFACE = ControlTransferRunner.ACTION_SET_INTERFACE
        const val ACTION_CLEAR_HALT = ControlTransferRunner.ACTION_CLEAR_HALT

        fun classifyControl(setup: ByteArray): Int = ControlTransferRunner.classifyControl(setup)

        fun isFatalDeviceGoneError(rc: Int): Boolean =
            ControlTransferRunner.isFatalDeviceGoneError(rc)

        fun isValidStandardWValue(wValue: Int): Boolean =
            ControlTransferRunner.isValidStandardWValue(wValue)

        fun validateIsoDescriptors(
            cmdDescriptors: ByteArray?,
            numPackets: Int,
            bufferLength: Int,
        ): Boolean =
            IsochronousTransferCodec.validateIsoDescriptors(
                cmdDescriptors,
                numPackets,
                bufferLength,
            )

        fun packIsoInCompact(
            rawBuffer: ByteArray,
            packetLengths: IntArray,
            packetActualLengths: IntArray,
        ): ByteArray =
            IsochronousTransferCodec.packIsoInCompact(rawBuffer, packetLengths, packetActualLengths)

        fun failedIsoDescriptors(cmdDescriptors: ByteArray, count: Int): ByteArray =
            IsochronousTransferCodec.failedIsoDescriptors(cmdDescriptors, count)

        fun sanitizeConfigDescriptor(raw: ByteArray): ByteArray =
            UsbDescriptorHelper.sanitizeConfigDescriptor(raw)

        fun extractDescriptorFallback(
            raw: ByteArray?,
            bmRequestType: Int,
            bRequest: Int,
            wValue: Int,
            wIndex: Int,
            wLength: Int,
            manufacturer: String? = null,
            product: String? = null,
            serialNumber: String? = null,
        ): ByteArray? =
            UsbDescriptorHelper.extractDescriptorFallback(
                raw = raw,
                bmRequestType = bmRequestType,
                bRequest = bRequest,
                wValue = wValue,
                wIndex = wIndex,
                wLength = wLength,
                manufacturer = manufacturer,
                product = product,
                serialNumber = serialNumber,
            )
    }

    private sealed class Pending(val cmd: UsbIpCmdSubmit) {
        class Async(cmd: UsbIpCmdSubmit, val request: UsbRequest, val buffer: ByteBuffer) :
            Pending(cmd)

        class Native(cmd: UsbIpCmdSubmit) : Pending(cmd)

        /** Runs on the control thread. */
        class Sync(cmd: UsbIpCmdSubmit) : Pending(cmd) {
            @Volatile var future: Future<*>? = null
        }
    }

    private val pending = PendingResponses<Pending>(output)
    private val controlExecutor = boundedControlExecutor("UsbIpControl-$busId")
    private val liveRequests = ConcurrentHashMap<UsbRequest, Int>()
    private val liveRequestBytes = AtomicLong()
    private val fd: Int =
        if (NativeUsbfsBridge.isAvailable) {
            try {
                connection.fileDescriptor
            } catch (_: Exception) {
                -1
            }
        } else {
            -1
        }
    private val controlRunner = ControlTransferRunner(busId, connection, hostManager, fd, onFatal)
    @Volatile
    private var nativeHandle: Long =
        if (NativeUsbfsBridge.isAvailable && fd >= 0) {
            NativeUsbfsBridge.nativeCreateSession(fd)
        } else {
            0L
        }
    @Volatile private var running = true
    private var isClosed = false
    private val reaper = Thread({ reapLoop() }, "UsbIpReaper-$busId")

    init {
        reaper.isDaemon = true
        reaper.start()
    }

    // ---------------------------------------------------------------- submit

    @Synchronized
    fun submit(cmd: UsbIpCmdSubmit, outPayload: ByteArray?, isoDescriptors: ByteArray?) {
        if (!running) return
        if (cmd.endpoint == 0) {
            if (cmd.transferBufferLength > 65535) {
                failSubmit(cmd)
                return
            }
            submitControl(cmd, outPayload)
            return
        }

        val ep = hostManager.findEndpoint(busId, cmd.endpoint, cmd.direction)
        if (ep == null) {
            Log.w(
                TAG,
                "seq=${cmd.seqNum}: endpoint ${cmd.endpoint} dir=${cmd.direction} not found on $busId",
            )
            reply(cmd, UsbIpConstants.EPIPE, 0, null)
            return
        }

        val handle = nativeHandle
        if (handle != 0L) {
            submitNative(handle, cmd, ep.type, outPayload, isoDescriptors)
            return
        }

        if (ep.type == UsbConstants.USB_ENDPOINT_XFER_ISOC || isoDescriptors != null) {
            // Android's public API has no isochronous transfers.
            val n = cmd.numberOfPackets.coerceAtLeast(0)
            Log.w(
                TAG,
                "seq=${cmd.seqNum}: isochronous transfers require native usbfs bridge (ep ${cmd.endpoint})",
            )
            reply(
                cmd,
                0,
                0,
                null,
                errorCount = n,
                isoDescriptors = failedIsoDescriptors(isoDescriptors ?: ByteArray(0), n),
            )
            return
        }

        val len = cmd.transferBufferLength
        if (liveRequests.size >= 256 || liveRequestBytes.get() + len > 8 * 1024 * 1024) {
            failSubmit(cmd)
            return
        }
        val buffer = ByteBuffer.allocateDirect(len)
        if (cmd.direction == UsbIpConstants.USBIP_DIR_OUT && outPayload != null) {
            buffer.put(outPayload, 0, minOf(len, outPayload.size))
            buffer.flip()
        }

        val request = UsbRequest()
        if (!request.initialize(connection, ep)) {
            Log.w(TAG, "seq=${cmd.seqNum}: UsbRequest.initialize failed for ep ${cmd.endpoint}")
            request.close()
            failSubmit(cmd)
            return
        }
        val p = Pending.Async(cmd, request, buffer)
        request.clientData = p
        if (pending.putIfAbsent(cmd.seqNum, p) != null) {
            request.close()
            Log.w(TAG, "seq=${cmd.seqNum}: duplicate seqNum rejected")
            reply(cmd, UsbIpConstants.EPIPE, 0, null)
            return
        }
        liveRequests[request] = len
        liveRequestBytes.addAndGet(len.toLong())

        val queued =
            try {
                request.queue(buffer)
            } catch (e: Exception) {
                Log.w(TAG, "seq=${cmd.seqNum}: queue threw ${e.javaClass.simpleName}: ${e.message}")
                false
            }
        if (!queued) {
            completePending(cmd.seqNum, p) {
                releaseRequest(request)
                failSubmit(cmd)
            }
        }
    }

    private fun submitNative(
        handle: Long,
        cmd: UsbIpCmdSubmit,
        epType: Int,
        outPayload: ByteArray?,
        isoDescriptors: ByteArray?,
    ) {
        val isIn = cmd.direction == UsbIpConstants.USBIP_DIR_IN
        val epAddr = (cmd.endpoint and 0x0F) or (if (isIn) 0x80 else 0x00)
        val p = Pending.Native(cmd)
        if (pending.putIfAbsent(cmd.seqNum, p) != null) {
            Log.w(TAG, "seq=${cmd.seqNum}: duplicate seqNum rejected")
            reply(cmd, UsbIpConstants.EPIPE, 0, null)
            return
        }

        val isIso = epType == UsbConstants.USB_ENDPOINT_XFER_ISOC || isoDescriptors != null
        val rc =
            if (isIso) {
                if (
                    !validateIsoDescriptors(
                        isoDescriptors,
                        cmd.numberOfPackets,
                        cmd.transferBufferLength,
                    )
                ) {
                    completePending(cmd.seqNum, p) {
                        val n = cmd.numberOfPackets.coerceAtLeast(0)
                        Log.w(TAG, "seq=${cmd.seqNum}: invalid ISO descriptors")
                        reply(
                            cmd,
                            UsbIpConstants.EPIPE,
                            0,
                            null,
                            errorCount = n,
                            isoDescriptors =
                                if (n > 0) failedIsoDescriptors(isoDescriptors ?: ByteArray(0), n)
                                else null,
                        )
                    }
                    return
                }
                NativeUsbfsBridge.nativeSubmitIso(
                    handle,
                    cmd.seqNum,
                    epAddr,
                    isIn,
                    cmd.transferBufferLength,
                    cmd.numberOfPackets,
                    outPayload,
                    isoDescriptors!!,
                )
            } else {
                NativeUsbfsBridge.nativeSubmitBulkOrInt(
                    handle,
                    cmd.seqNum,
                    epAddr,
                    epType == UsbConstants.USB_ENDPOINT_XFER_INT,
                    isIn,
                    cmd.transferFlags,
                    cmd.transferBufferLength,
                    outPayload,
                )
            }

        if (rc != 0) {
            completePending(cmd.seqNum, p) {
                if (isFatalDeviceGoneError(rc) || hostManager.findNativeDevice(busId) == null) {
                    Log.w(TAG, "Device $busId disappeared during submit (rc=$rc), closing session")
                    reply(
                        cmd,
                        if (isFatalDeviceGoneError(rc)) rc else UsbIpConstants.ENODEV,
                        0,
                        null,
                    )
                    onFatal()
                } else {
                    Log.w(
                        TAG,
                        "seq=${cmd.seqNum}: native submit failed rc=$rc (DisconnectOnDeviceGone)",
                    )
                    if (isIso) {
                        val n = cmd.numberOfPackets.coerceAtLeast(0)
                        reply(
                            cmd,
                            rc,
                            0,
                            null,
                            errorCount = n,
                            isoDescriptors =
                                if (n > 0) failedIsoDescriptors(isoDescriptors ?: ByteArray(0), n)
                                else null,
                        )
                    } else {
                        reply(cmd, rc, 0, null)
                    }
                }
            }
        }
    }

    /** Queueing failed: the device is probably gone. */
    private fun failSubmit(cmd: UsbIpCmdSubmit) {
        if (hostManager.findNativeDevice(busId) == null) {
            Log.w(TAG, "Device $busId disappeared, closing session")
            reply(cmd, UsbIpConstants.ENODEV, 0, null)
            onFatal()
        } else {
            reply(cmd, UsbIpConstants.EPIPE, 0, null)
        }
    }

    private fun submitControl(cmd: UsbIpCmdSubmit, outPayload: ByteArray?) {
        val p = Pending.Sync(cmd)
        if (pending.putIfAbsent(cmd.seqNum, p) != null) {
            Log.w(TAG, "seq=${cmd.seqNum}: duplicate control seqNum rejected")
            reply(cmd, UsbIpConstants.EPIPE, 0, null)
            return
        }
        try {
            p.future = controlExecutor.submit {
                if (pending[cmd.seqNum] !== p) return@submit // unlinked before it started
                val result = controlRunner.execute(cmd, outPayload)
                completePending(cmd.seqNum, p) {
                    if (result.status != UsbIpConstants.USBIP_STATUS_OK) {
                        reply(cmd, result.status, 0, null, actualOverride = 0)
                    } else {
                        reply(
                            cmd,
                            result.status,
                            result.inData?.size ?: 0,
                            result.inData,
                            actualOverride = result.actualOutLength,
                        )
                    }
                }
            }
        } catch (e: Exception) {
            completePending(cmd.seqNum, p) {
                Log.w(TAG, "seq=${cmd.seqNum}: control transfer could not be queued: ${e.message}")
                failSubmit(cmd)
            }
        }
    }

    // ---------------------------------------------------------------- unlink

    @Synchronized
    fun unlink(seqNum: Int, unlinkSeqNum: Int) {
        pending.unlink(unlinkSeqNum) { p ->
            val status =
                if (p != null) {
                    when (p) {
                        is Pending.Async ->
                            try {
                                p.request.cancel()
                            } catch (_: Exception) {}
                        is Pending.Native ->
                            if (nativeHandle != 0L)
                                NativeUsbfsBridge.nativeCancelUrb(nativeHandle, unlinkSeqNum)
                        is Pending.Sync -> controlExecutor.cancelAndRemove(p.future)
                    }
                    UsbIpConstants.ECONNRESET
                } else {
                    0 // already completed: its RET_SUBMIT was (or is being) sent
                }
            try {
                UsbIpUrb.writeRetUnlink(output, seqNum, status)
            } catch (e: Exception) {
                Log.d(TAG, "RET_UNLINK write failed: ${e.message}")
                onFatal()
            }
        }
    }

    // ---------------------------------------------------------------- completion

    private fun reapLoop() {
        runCatching {
            android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_URGENT_AUDIO)
        }
        val handle = nativeHandle
        if (handle != 0L) {
            reapNativeLoop(handle)
        } else {
            reapUsbRequestLoop()
        }
    }

    private fun reapNativeLoop(handle: Long) {
        val meta = IntArray(7)
        while (running) {
            val arrays = NativeUsbfsBridge.nativeReapUrb(handle, REAP_POLL_MS.toInt(), meta)
            when (meta[0]) {
                NativeUsbfsBridge.RESULT_TIMEOUT,
                NativeUsbfsBridge.RESULT_CANCELED -> continue
                NativeUsbfsBridge.RESULT_ENODEV -> {
                    if (running) {
                        Log.w(TAG, "Native usbfs reported device disconnected on $busId")
                        onFatal()
                    }
                    break
                }
                NativeUsbfsBridge.RESULT_COMPLETED -> {
                    val seqNum = meta[1]
                    val status = meta[2]
                    val actualLen = meta[3]
                    val startFrame = meta[4]
                    val errCount = meta[6]
                    val p = pending[seqNum] as? Pending.Native ?: continue
                    val inData = arrays?.getOrNull(0)
                    val isoDesc = arrays?.getOrNull(1)
                    completePending(seqNum, p) {
                        reply(
                            p.cmd,
                            status,
                            actualLen,
                            inData,
                            errorCount = errCount,
                            isoDescriptors = isoDesc,
                            startFrame = startFrame,
                        )
                    }
                }
            }
        }
    }

    private fun reapUsbRequestLoop() {
        while (running) {
            val req =
                try {
                    connection.requestWait(REAP_POLL_MS)
                } catch (_: TimeoutException) {
                    continue
                } catch (e: Exception) {
                    if (running)
                        Log.w(TAG, "requestWait failed: ${e.javaClass.simpleName}: ${e.message}")
                    if (!running) break
                    try {
                        Thread.sleep(50)
                    } catch (_: InterruptedException) {
                        break
                    }
                    continue
                } ?: continue
            complete(req)
        }
    }

    private fun complete(req: UsbRequest) {
        val p = req.clientData as? Pending.Async
        if (p == null) {
            releaseRequest(req)
            return
        }
        val cmd = p.cmd
        val transferred = p.buffer.position()
        val owned = pending[cmd.seqNum] === p
        releaseRequest(req)
        if (!owned) return // unlinked: the client already got RET_UNLINK

        completePending(cmd.seqNum, p) {
            if (cmd.direction == UsbIpConstants.USBIP_DIR_IN) {
                val data = ByteArray(transferred)
                p.buffer.flip()
                p.buffer.get(data)
                reply(cmd, UsbIpConstants.USBIP_STATUS_OK, transferred, data)
            } else if (cmd.transferBufferLength > 0 && transferred == 0) {
                // Android leaves the buffer untouched when the transfer fails
                Log.w(TAG, "seq=${cmd.seqNum}: OUT transfer on ep ${cmd.endpoint} failed")
                reply(cmd, UsbIpConstants.EPIPE, 0, null)
            } else {
                reply(cmd, UsbIpConstants.USBIP_STATUS_OK, transferred, null)
            }
        }
    }

    private fun completePending(seqNum: Int, expected: Pending, respond: () -> Unit): Boolean =
        pending.complete(seqNum, expected, respond)

    private fun releaseRequest(request: UsbRequest) {
        liveRequests.remove(request)?.let { liveRequestBytes.addAndGet(-it.toLong()) }
        try {
            request.close()
        } catch (_: Exception) {}
    }

    private fun reply(
        cmd: UsbIpCmdSubmit,
        status: Int,
        actualLength: Int,
        data: ByteArray?,
        errorCount: Int = 0,
        isoDescriptors: ByteArray? = null,
        actualOverride: Int? = null,
        startFrame: Int = 0,
    ) {
        val actual = actualOverride ?: actualLength
        try {
            synchronized(output) {
                UsbIpUrb.writeRetSubmit(
                    output = output,
                    seqNum = cmd.seqNum,
                    direction = cmd.direction,
                    status =
                        UsbIpTransferRules.completionStatus(
                            status,
                            cmd.transferFlags,
                            cmd.direction == UsbIpConstants.USBIP_DIR_IN,
                            cmd.numberOfPackets > 0,
                            cmd.transferBufferLength,
                            actual,
                        ),
                    actualLength = actual,
                    startFrame = startFrame,
                    numberOfPackets = cmd.numberOfPackets,
                    errorCount = errorCount,
                    data = data,
                    isoDescriptors = isoDescriptors,
                )
            }
            onPacketTransferred(
                1,
                if (cmd.direction == UsbIpConstants.USBIP_DIR_IN) actual.toLong()
                else cmd.transferBufferLength.toLong(),
            )
        } catch (e: Exception) {
            Log.d(TAG, "RET_SUBMIT write failed: ${e.message}")
            onFatal()
        }
    }

    // ---------------------------------------------------------------- shutdown

    @Synchronized
    fun shutdown() {
        if (!running) return
        running = false
        controlExecutor.shutdownNow()
        val handle = nativeHandle
        if (handle != 0L) {
            try {
                NativeUsbfsBridge.nativeCancelAll(handle)
            } catch (_: Throwable) {}
        }
        for (request in liveRequests.keys) {
            try {
                request.cancel()
            } catch (_: Exception) {}
        }
        pending.clear()
        try {
            reaper.join(2000)
            controlExecutor.awaitTermination(
                ControlTransferRunner.CONTROL_TIMEOUT_MS + 1000L,
                TimeUnit.MILLISECONDS,
            )
        } catch (_: InterruptedException) {
            Thread.currentThread().interrupt()
        }
    }

    @Synchronized
    fun close(releaseConnection: () -> Unit) {
        if (isClosed) return
        shutdown()
        isClosed = true
        val cleanup = {
            releaseConnection()
            liveRequests.keys.toList().forEach(::releaseRequest)
            val handle = nativeHandle
            if (handle != 0L) {
                nativeHandle = 0L
                try {
                    NativeUsbfsBridge.nativeDestroySession(handle)
                } catch (_: Throwable) {}
            }
        }
        if (!reaper.isAlive && controlExecutor.isTerminated) {
            cleanup()
        } else {
            Log.w(
                TAG,
                "USB workers still stopping; retaining device ownership until cleanup is safe",
            )
            Thread(
                    {
                        reaper.join()
                        controlExecutor.awaitTermination(Long.MAX_VALUE, TimeUnit.NANOSECONDS)
                        cleanup()
                    },
                    "UsbIpCleanup-$busId",
                )
                .apply {
                    isDaemon = true
                    start()
                }
        }
    }
}
