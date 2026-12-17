package com.usbanywhere.server

import android.hardware.usb.UsbConstants
import com.usbanywhere.protocol.UsbIpConstants
import com.usbanywhere.protocol.UsbIpUrb
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.Closeable
import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.IOException
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.net.SocketTimeoutException
import java.nio.ByteBuffer
import java.util.concurrent.CountDownLatch
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.TimeUnit
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

class UsbIpServerLogicTest {

    private val bulk = UsbConstants.USB_ENDPOINT_XFER_BULK
    private val intr = UsbConstants.USB_ENDPOINT_XFER_INT
    private val iso = UsbConstants.USB_ENDPOINT_XFER_ISOC

    @Test
    fun stoppingNetworkRunClosesBlockedReadersAndRejectsLateSockets() {
        val resources = CloseableResources()
        val loopback = InetAddress.getLoopbackAddress()
        ServerSocket(0, 1, loopback).use { server ->
            Socket(loopback, server.localPort).use { sender ->
                val receiver = server.accept()
                assertTrue(resources.add(receiver))
                val started = CountDownLatch(1)
                val stopped = CountDownLatch(1)
                val reader = Thread {
                    started.countDown()
                    try {
                        receiver.getInputStream().read()
                    } catch (_: IOException) {} finally {
                        stopped.countDown()
                    }
                }
                reader.start()
                try {
                    assertTrue(started.await(2, TimeUnit.SECONDS))
                    resources.close()
                    assertTrue(stopped.await(2, TimeUnit.SECONDS))
                    assertFalse(resources.add(sender))
                    assertTrue(sender.isClosed)
                } finally {
                    resources.close()
                    reader.join(2000)
                }
            }
        }
    }

    @Test
    fun networkRunCleanupContinuesAfterFailedCloseAndIsIdempotent() {
        val resources = CloseableResources()
        var closeCount = 0
        resources.add(Closeable { throw IOException("Already disconnected") })
        resources.add(Closeable { closeCount++ })
        resources.close()
        resources.close()
        assertEquals(1, closeCount)
    }

    @Test
    fun usbIpFrameDeadlineExpiresEvenWhenPeerKeepsSending() {
        val loopback = InetAddress.getLoopbackAddress()
        ServerSocket(0, 1, loopback).use { server ->
            Socket(loopback, server.localPort).use { sender ->
                server.accept().use { receiver ->
                    val input = DeadlineSocketInputStream(receiver, timeoutMillis = 100)
                    input.beginFrame()
                    sender.getOutputStream().write(1)
                    assertEquals(1, input.read())
                    Thread.sleep(150)
                    sender.getOutputStream().write(2)
                    assertThrows(SocketTimeoutException::class.java) { input.read() }
                    input.endFrame()
                    assertEquals(2, input.read())
                }
            }
        }
    }

    @Test
    fun controlExecutorRejectsBacklogBeyondCapacityAndStopsCleanly() {
        val executor = boundedControlExecutor("test-control", capacity = 1)
        val started = CountDownLatch(1)
        val release = CountDownLatch(1)
        try {
            executor.submit {
                started.countDown()
                release.await()
            }
            assertTrue(started.await(2, TimeUnit.SECONDS))
            executor.submit {}
            assertThrows(RejectedExecutionException::class.java) { executor.submit {} }
        } finally {
            release.countDown()
            executor.shutdownNow()
            assertTrue(executor.awaitTermination(2, TimeUnit.SECONDS))
        }
    }

    @Test
    fun cancelAndRemovePurges32QueuedControlTasksSo33rdSucceeds() {
        val executor = boundedControlExecutor("test-control-purge", capacity = 32)
        val task0Started = CountDownLatch(1)
        val releaseTask0 = CountDownLatch(1)
        val task33Ran = CountDownLatch(1)
        try {
            executor.submit {
                task0Started.countDown()
                releaseTask0.await()
            }
            assertTrue(task0Started.await(2, TimeUnit.SECONDS))

            val queuedFutures = (1..32).map { executor.submit {} }
            queuedFutures.forEach { executor.cancelAndRemove(it) }
            assertEquals(0, executor.queue.size)

            // 33rd task must be accepted without RejectedExecutionException while task 0 is still
            // running.
            val future33 = executor.submit { task33Ran.countDown() }
            assertEquals(1, executor.queue.size)
            releaseTask0.countDown()
            assertTrue(task33Ran.await(2, TimeUnit.SECONDS))
            future33.get(2, TimeUnit.SECONDS)
        } finally {
            releaseTask0.countDown()
            executor.shutdownNow()
            assertTrue(executor.awaitTermination(2, TimeUnit.SECONDS))
        }
    }

    @Test
    fun openBoundServerSocketFailsClosedOnExplicitBindFailure() {
        val loopback = InetAddress.getLoopbackAddress()
        ServerSocket().use { occupied ->
            occupied.reuseAddress = false
            occupied.bind(java.net.InetSocketAddress(loopback, 0))
            // Binding another socket to a non-local explicit address must fail closed rather than
            // falling back to wildcard 0.0.0.0.
            val nonLocal = InetAddress.getByName("203.0.113.1")
            assertThrows(IOException::class.java) { openBoundServerSocket(0, nonLocal) }
        }
        assertEquals(null, resolveBindInetAddress(""))
        assertEquals(null, resolveBindInetAddress("0.0.0.0"))
        assertEquals(null, resolveBindInetAddress("::"))
        assertThrows(IOException::class.java) { resolveBindInetAddress("not-an-ip") }
    }

    @Test
    fun completedSubmitIsWrittenBeforeUnlinkReportsAlreadyCompleted() {
        val responses = PendingResponses<String>(DataOutputStream(ByteArrayOutputStream()))
        assertEquals(null, responses.putIfAbsent(42, "pending"))
        val completionStarted = CountDownLatch(1)
        val allowCompletion = CountDownLatch(1)
        val unlinkStarted = CountDownLatch(1)
        val unlinkResponding = CountDownLatch(1)
        val unlinkFinished = CountDownLatch(1)
        val order = mutableListOf<String>()

        val completion = Thread {
            responses.complete(42, "pending") {
                completionStarted.countDown()
                check(allowCompletion.await(2, TimeUnit.SECONDS))
                order.add("RET_SUBMIT")
            }
        }
        completion.start()
        assertTrue(completionStarted.await(2, TimeUnit.SECONDS))

        val unlink = Thread {
            unlinkStarted.countDown()
            responses.unlink(42) { pending ->
                unlinkResponding.countDown()
                order.add(
                    if (pending == null) "RET_UNLINK_ALREADY_COMPLETED" else "RET_UNLINK_CANCELED",
                )
            }
            unlinkFinished.countDown()
        }
        unlink.start()

        assertTrue(unlinkStarted.await(2, TimeUnit.SECONDS))
        val deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(2)
        while (
            unlink.state != Thread.State.BLOCKED &&
                unlinkResponding.count != 0L &&
                System.nanoTime() < deadline
        ) {
            Thread.yield()
        }
        assertEquals(Thread.State.BLOCKED, unlink.state)
        assertEquals(1L, unlinkResponding.count)
        allowCompletion.countDown()
        completion.join(2000)
        unlink.join(2000)

        assertFalse(completion.isAlive)
        assertFalse(unlink.isAlive)
        assertEquals(listOf("RET_SUBMIT", "RET_UNLINK_ALREADY_COMPLETED"), order)
    }

    @Test
    fun unlinkWinsAndSuppressesSubmitCompletion() {
        val responses = PendingResponses<String>(DataOutputStream(ByteArrayOutputStream()))
        responses.putIfAbsent(42, "pending")
        val order = mutableListOf<String>()

        responses.unlink(42) { pending ->
            order.add(
                if (pending == null) "RET_UNLINK_ALREADY_COMPLETED" else "RET_UNLINK_CANCELED",
            )
        }
        val completed = responses.complete(42, "pending") { order.add("RET_SUBMIT") }

        assertFalse(completed)
        assertEquals(listOf("RET_UNLINK_CANCELED"), order)
    }

    @Test
    fun tcpControlRequestReaderRejectsOversizedLine() {
        val loopback = InetAddress.getLoopbackAddress()
        ServerSocket(0, 1, loopback).use { server ->
            val writer = Thread {
                Socket(loopback, server.localPort).use { client ->
                    client.getOutputStream().write("123456789\n".toByteArray())
                }
            }
            writer.start()
            server.accept().use { client ->
                assertThrows(IOException::class.java) {
                    TcpControlRequestReader.readLine(client, timeoutMillis = 1000, maxBytes = 8)
                }
            }
            writer.join(2000)
            assertFalse(writer.isAlive)
        }
    }

    @Test
    fun tcpControlRequestReaderEnforcesAbsoluteDeadlineDuringSlowTrickle() {
        val loopback = InetAddress.getLoopbackAddress()
        ServerSocket(0, 1, loopback).use { server ->
            val writer = Thread {
                try {
                    Socket(loopback, server.localPort).use { client ->
                        val output = client.getOutputStream()
                        repeat(20) {
                            output.write('x'.code)
                            output.flush()
                            Thread.sleep(20)
                        }
                    }
                } catch (_: IOException) {
                    // Closing the reader socket ends the deliberately slow writer.
                } catch (_: InterruptedException) {
                    Thread.currentThread().interrupt()
                }
            }
            writer.start()
            server.accept().use { client ->
                val acceptedAt = System.nanoTime()
                val startedAt = System.nanoTime()
                assertThrows(SocketTimeoutException::class.java) {
                    TcpControlRequestReader.readLine(
                        client,
                        acceptedAtNanos = acceptedAt,
                        timeoutMillis = 150,
                        maxBytes = 1024,
                    )
                }
                assertTrue(TimeUnit.NANOSECONDS.toMillis(System.nanoTime() - startedAt) < 1000)
            }
            writer.join(2000)
            assertFalse(writer.isAlive)
        }
    }

    @Test
    fun speedFullSpeedGamepadDongle() {
        assertEquals(
            UsbIpConstants.USB_SPEED_FULL,
            UsbHostManager.deduceSpeed(listOf(intr to 32, intr to 32)),
        )
    }

    @Test
    fun speedHighSpeedDisk() {
        assertEquals(
            UsbIpConstants.USB_SPEED_HIGH,
            UsbHostManager.deduceSpeed(listOf(bulk to 512, bulk to 512)),
        )
    }

    @Test
    fun speedSuperSpeedDisk() {
        assertEquals(
            UsbIpConstants.USB_SPEED_SUPER,
            UsbHostManager.deduceSpeed(listOf(bulk to 1024, bulk to 1024, intr to 8)),
        )
    }

    @Test
    fun speedHighSpeedInterruptAndIso() {
        assertEquals(
            UsbIpConstants.USB_SPEED_HIGH,
            UsbHostManager.deduceSpeed(listOf(intr to 1024)),
        )
        assertEquals(
            UsbIpConstants.USB_SPEED_HIGH,
            UsbHostManager.deduceSpeed(listOf(iso to (0x0800 or 512))),
        )
        assertEquals(
            UsbIpConstants.USB_SPEED_FULL,
            UsbHostManager.deduceSpeed(listOf(iso to 192, bulk to 64)),
        )
    }

    @Test
    fun busIdIsStableFromDeviceName() {
        assertEquals("1-5", UsbHostManager.busIdFor("/dev/bus/usb/001/005", 1005))
        assertEquals("2-12", UsbHostManager.busIdFor("/dev/bus/usb/002/012", 2012))
        assertEquals("1-77", UsbHostManager.busIdFor("weird", 77))
    }

    @Test
    fun massStorageDetectionProtectsAdoptedSsds() {
        assertTrue(
            UsbHostManager.isMassStorageDevice(UsbConstants.USB_CLASS_MASS_STORAGE, emptyList()),
        )
        assertTrue(
            UsbHostManager.isMassStorageDevice(0, listOf(UsbConstants.USB_CLASS_MASS_STORAGE)),
        )
        assertTrue(
            UsbHostManager.isMassStorageDevice(
                0,
                listOf(UsbConstants.USB_CLASS_HID, UsbConstants.USB_CLASS_MASS_STORAGE),
            ),
        )
        assertFalse(
            UsbHostManager.isMassStorageDevice(
                0,
                listOf(UsbConstants.USB_CLASS_VENDOR_SPEC, UsbConstants.USB_CLASS_HID),
            ),
        )
        assertFalse(
            UsbHostManager.isMassStorageDevice(
                UsbConstants.USB_CLASS_HID,
                listOf(UsbConstants.USB_CLASS_HID),
            ),
        )
    }

    @Test
    fun controlClassification() {
        fun setup(t: Int, r: Int, wValueLo: Int = 1, wValueHi: Int = 0) =
            byteArrayOf(t.toByte(), r.toByte(), wValueLo.toByte(), wValueHi.toByte(), 0, 0, 0, 0)
        assertEquals(
            UrbSession.ACTION_SET_CONFIGURATION,
            UrbSession.classifyControl(setup(0x00, 0x09)),
        )
        assertEquals(UrbSession.ACTION_SET_INTERFACE, UrbSession.classifyControl(setup(0x01, 0x0B)))
        assertEquals(
            UrbSession.ACTION_CLEAR_HALT,
            UrbSession.classifyControl(setup(0x02, 0x01, 0, 0)),
        )
        assertEquals(
            UrbSession.ACTION_PASSTHROUGH,
            UrbSession.classifyControl(setup(0x80, 0x06)),
        ) // GET_DESCRIPTOR
        assertEquals(
            UrbSession.ACTION_PASSTHROUGH,
            UrbSession.classifyControl(setup(0x21, 0x09)),
        ) // HID SET_REPORT
        assertEquals(
            UrbSession.ACTION_PASSTHROUGH,
            UrbSession.classifyControl(setup(0x02, 0x01, 1, 0)),
        ) // non-zero wValue
    }

    @Test
    fun failedIsoDescriptorsKeepOffsetsAndReportExdev() {
        val cmd =
            ByteBuffer.allocate(32)
                .putInt(0)
                .putInt(192)
                .putInt(0)
                .putInt(0)
                .putInt(192)
                .putInt(192)
                .putInt(0)
                .putInt(0)
                .array()
        val out = ByteBuffer.wrap(UrbSession.failedIsoDescriptors(cmd, 2))
        assertEquals(0, out.int)
        assertEquals(192, out.int)
        assertEquals(0, out.int)
        assertEquals(UsbIpConstants.EXDEV, out.int)
        assertEquals(192, out.int)
        assertEquals(192, out.int)
        assertEquals(0, out.int)
        assertEquals(UsbIpConstants.EXDEV, out.int)
    }

    @Test
    fun retSubmitWithErrnoStatusAndIsoDescriptors() {
        val bos = ByteArrayOutputStream()
        val iso = UrbSession.failedIsoDescriptors(ByteArray(0), 1)
        UsbIpUrb.writeRetSubmit(
            DataOutputStream(bos),
            7,
            UsbIpConstants.USBIP_DIR_IN,
            UsbIpConstants.EPIPE,
            0,
            0,
            1,
            1,
            null,
            iso,
        )
        val bytes = bos.toByteArray()
        assertEquals(48 + 16, bytes.size)
        val dis = DataInputStream(ByteArrayInputStream(bytes))
        assertEquals(UsbIpConstants.USBIP_RET_SUBMIT, dis.readInt())
        assertEquals(7, dis.readInt())
        repeat(3) { dis.readInt() }
        assertEquals(-32, dis.readInt())
    }

    @Test
    fun extractDescriptorFallbackServesDeviceConfigAndHidReportForKeyboard() {
        // Synthetic USB keyboard rawDescriptors: 18B Device + 9B Config + 9B Interface (HID Boot
        // Keyboard) + 9B HID (report len 63) + 7B Endpoint
        val raw =
            byteArrayOf(
                // Device descriptor (18B)
                18,
                0x01,
                0x00,
                0x02,
                0x00,
                0x00,
                0x00,
                64,
                0x37,
                0x38,
                0x0D,
                0x30,
                0x00,
                0x01,
                1,
                2,
                0,
                1,
                // Config descriptor (9B, totalLength = 34 = 0x0022)
                9,
                0x02,
                34,
                0x00,
                1,
                1,
                0,
                0xA0.toByte(),
                50,
                // Interface descriptor (9B, iface=0, class=3 HID, subclass=1 Boot, protocol=1
                // Keyboard)
                9,
                0x04,
                0,
                0,
                1,
                0x03,
                0x01,
                0x01,
                0,
                // HID descriptor (9B, report descriptor length = 63 = 0x003F)
                9,
                0x21,
                0x11,
                0x01,
                0,
                1,
                0x22,
                63,
                0x00,
                // Endpoint descriptor (7B)
                7,
                0x05,
                0x81.toByte(),
                0x03,
                8,
                0x00,
                10,
            )

        val devDesc = UrbSession.extractDescriptorFallback(raw, 0x80, 0x06, 0x0100, 0, 64)!!
        assertEquals(18, devDesc.size)
        assertEquals(0x37, devDesc[8].toInt() and 0xFF)
        assertEquals(0x38, devDesc[9].toInt() and 0xFF)

        val cfgDesc = UrbSession.extractDescriptorFallback(raw, 0x80, 0x06, 0x0200, 0, 255)!!
        assertEquals(34, cfgDesc.size)

        val hidDesc = UrbSession.extractDescriptorFallback(raw, 0x81, 0x06, 0x2100, 0, 9)!!
        assertEquals(9, hidDesc.size)
        assertEquals(0x21, hidDesc[1].toInt() and 0xFF)

        val repDesc = UrbSession.extractDescriptorFallback(raw, 0x81, 0x06, 0x2200, 0, 63)!!
        assertEquals(63, repDesc.size)
        assertEquals(0x05, repDesc[0].toInt() and 0xFF)
        assertEquals(0xC0, repDesc[62].toInt() and 0xFF)
    }

    @Test
    fun extractDescriptorFallbackServesStringsAndSanitizesZeroInterval() {
        val rawWithZeroIntvlAndStrings =
            byteArrayOf(
                // Device descriptor: iManufacturer=1, iProduct=2, iSerialNumber=3
                18,
                0x01,
                0x00,
                0x02,
                0x00,
                0x00,
                0x00,
                64,
                0x6D,
                0x04,
                0x2B,
                0xC5.toByte(),
                0x00,
                0x01,
                1,
                2,
                3,
                1,
                // Config descriptor (totalLength = 32 = 9 + 9 + 7 + 7)
                9,
                0x02,
                32,
                0x00,
                1,
                1,
                0,
                0xA0.toByte(),
                50,
                // Interface descriptor (2 endpoints)
                9,
                0x04,
                0,
                0,
                2,
                0x03,
                0x00,
                0x00,
                0,
                // Interrupt endpoint with broken bInterval = 0 -> must clamp to 1
                7,
                0x05,
                0x81.toByte(),
                0x03,
                64,
                0x00,
                0,
                // Bulk endpoint with bInterval = 0 -> must remain 0
                7,
                0x05,
                0x02,
                0x02,
                64,
                0x00,
                0,
            )

        val cfg =
            UrbSession.extractDescriptorFallback(
                rawWithZeroIntvlAndStrings,
                0x80,
                0x06,
                0x0200,
                0,
                255,
            )!!
        assertEquals(32, cfg.size)
        // First endpoint offset = 9 + 9 = 18; bInterval offset = 18 + 6 = 24
        assertEquals(1, cfg[24].toInt() and 0xFF)
        // Bulk endpoint offset = 18 + 7 = 25; bInterval offset = 25 + 6 = 31 (stays 0)
        assertEquals(0, cfg[31].toInt() and 0xFF)

        val lang =
            UrbSession.extractDescriptorFallback(
                rawWithZeroIntvlAndStrings,
                0x80,
                0x06,
                0x0300,
                0,
                4,
            )!!
        assertEquals(4, lang.size)
        assertEquals(0x03, lang[1].toInt() and 0xFF)
        assertEquals(0x09, lang[2].toInt() and 0xFF)
        assertEquals(0x04, lang[3].toInt() and 0xFF)

        val ser =
            UrbSession.extractDescriptorFallback(
                rawWithZeroIntvlAndStrings,
                0x80,
                0x06,
                0x0303,
                0x0409,
                255,
                manufacturer = "Vendor",
                product = "Controller",
                serialNumber = "SN42",
            )!!
        assertEquals(2 + 4 * 2, ser.size)
        assertEquals(ser.size, ser[0].toInt() and 0xFF)
        assertEquals(0x03, ser[1].toInt() and 0xFF)
        assertEquals("SN42", String(ser, 2, ser.size - 2, Charsets.UTF_16LE))
    }

    @Test
    fun selectVideoDevicePermissionPrefersHorizonUsbCameraWhenPresent() {
        assertEquals(
            "horizonos.permission.USB_CAMERA",
            UsbHostManager.selectVideoDevicePermission(hasHorizonUsbCameraPermission = true),
        )
        assertEquals(
            android.Manifest.permission.CAMERA,
            UsbHostManager.selectVideoDevicePermission(hasHorizonUsbCameraPermission = false),
        )
    }

    @Test
    fun hubDeviceFilterMatchesOnlyPureHubs() {
        assertTrue(UsbHostManager.isHubDevice(UsbConstants.USB_CLASS_HUB, emptyList()))
        assertTrue(UsbHostManager.isHubDevice(0, listOf(UsbConstants.USB_CLASS_HUB)))
        assertFalse(
            UsbHostManager.isHubDevice(
                0,
                listOf(UsbConstants.USB_CLASS_HUB, UsbConstants.USB_CLASS_HID),
            ),
        )
        assertFalse(UsbHostManager.isHubDevice(0, listOf(UsbConstants.USB_CLASS_HID)))
        assertFalse(UsbHostManager.isHubDevice(0, emptyList()))
    }

    @Test
    fun standardWValueAndIsoPacketCountValidation() {
        assertTrue(UrbSession.isValidStandardWValue(0x0001))
        assertTrue(UrbSession.isValidStandardWValue(0x00FF))
        assertFalse(UrbSession.isValidStandardWValue(0x0100))

        assertTrue(UsbIpServerWorker.isValidIsoPacketCount(0))
        assertTrue(UsbIpServerWorker.isValidIsoPacketCount(-1))
        assertTrue(UsbIpServerWorker.isValidIsoPacketCount(1))
        assertTrue(UsbIpServerWorker.isValidIsoPacketCount(1024))
        assertFalse(UsbIpServerWorker.isValidIsoPacketCount(-2))
        assertFalse(UsbIpServerWorker.isValidIsoPacketCount(1025))
    }

    @Test
    fun isoDescriptorValidationChecksBoundsAndLimits() {
        val valid =
            ByteBuffer.allocate(32)
                .putInt(0)
                .putInt(128)
                .putInt(0)
                .putInt(0)
                .putInt(128)
                .putInt(64)
                .putInt(0)
                .putInt(0)
                .array()
        assertTrue(UrbSession.validateIsoDescriptors(valid, 2, 192))
        assertFalse(UrbSession.validateIsoDescriptors(valid, 2, 191)) // overflow offset + len
        assertFalse(UrbSession.validateIsoDescriptors(valid, 3, 256)) // short descriptor array
        assertFalse(UrbSession.validateIsoDescriptors(valid, 1025, 192)) // >1024 packets

        val negativeOffset =
            ByteBuffer.allocate(16).putInt(-1).putInt(16).putInt(0).putInt(0).array()
        assertFalse(UrbSession.validateIsoDescriptors(negativeOffset, 1, 64))
    }

    @Test
    fun isoInCompactionPacksActualLengthsContiguously() {
        val raw =
            byteArrayOf(
                1,
                2,
                99,
                99,
                3,
                4,
                5,
                99,
                99,
                99,
                99,
                99,
            )
        val compacted =
            UrbSession.packIsoInCompact(
                rawBuffer = raw,
                packetLengths = intArrayOf(4, 4, 4),
                packetActualLengths = intArrayOf(2, 3, 0),
            )
        assertArrayEquals(byteArrayOf(1, 2, 3, 4, 5), compacted)
    }

    @Test
    fun errorRetSubmitCarriesZeroPayload() {
        val bos = ByteArrayOutputStream()
        UsbIpUrb.writeRetSubmit(
            DataOutputStream(bos),
            seqNum = 42,
            direction = UsbIpConstants.USBIP_DIR_IN,
            status = UsbIpConstants.EPIPE,
            actualLength = 0,
            startFrame = 0,
            numberOfPackets = 0,
            errorCount = 0,
            data = null,
        )
        val bytes = bos.toByteArray()
        assertEquals(48, bytes.size)
        val dis = DataInputStream(ByteArrayInputStream(bytes))
        assertEquals(UsbIpConstants.USBIP_RET_SUBMIT, dis.readInt())
        assertEquals(42, dis.readInt())
        repeat(3) { dis.readInt() }
        assertEquals(UsbIpConstants.EPIPE, dis.readInt())
        assertEquals(0, dis.readInt())
    }

    @Test
    fun fatalDeviceGoneErrorCodes() {
        assertTrue(UrbSession.isFatalDeviceGoneError(UsbIpConstants.ENODEV))
        assertTrue(UrbSession.isFatalDeviceGoneError(UsbIpConstants.ESHUTDOWN))
        assertTrue(UrbSession.isFatalDeviceGoneError(UsbIpConstants.EACCES))
        assertTrue(UrbSession.isFatalDeviceGoneError(UsbIpConstants.EPERM))
        assertFalse(UrbSession.isFatalDeviceGoneError(UsbIpConstants.EPIPE))
    }

    @Test
    fun udpDiscoveryAcceptsCurrentAndLegacyProbesAndHonorsExplicitBindAddress() {
        assertTrue(ControlPlaneServer.isValidDiscoveryProbe("USBANYWHERE_DISCOVERY_PROBE"))
        assertTrue(ControlPlaneServer.isValidDiscoveryProbe("USBANYWHERE_DISCOVER"))
        assertFalse(ControlPlaneServer.isValidDiscoveryProbe("RANDOM_PROBE"))

        val loopback = InetAddress.getLoopbackAddress()
        openBoundDatagramSocket(0, loopback).use { sock ->
            assertEquals(loopback, sock.localAddress)
        }
        openBoundDatagramSocket(0, null).use { sock ->
            assertTrue(sock.localAddress.isAnyLocalAddress)
        }
    }

    @Test
    fun gamepadFastReadFailureTriggersBackoffWithoutSlowingNormalTimeouts() {
        assertTrue(UsbGamepadStreamManager.shouldBackoffAfterReadFailure(-1, 0L))
        assertTrue(UsbGamepadStreamManager.shouldBackoffAfterReadFailure(0, 5L))
        assertFalse(UsbGamepadStreamManager.shouldBackoffAfterReadFailure(-1, 50L))
        assertFalse(UsbGamepadStreamManager.shouldBackoffAfterReadFailure(20, 1L))
    }
}
