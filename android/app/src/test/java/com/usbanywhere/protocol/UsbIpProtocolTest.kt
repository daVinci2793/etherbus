package com.usbanywhere.protocol

import com.usbanywhere.data.UsbExportedDevice
import com.usbanywhere.data.UsbInterfaceInfo
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.IOException
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test

class UsbIpProtocolTest {

    @Test
    fun fixedStringsReserveTerminatorAndRejectUnterminatedPeerInput() {
        val output = ByteArrayOutputStream()
        UsbIpPackets.writeFixedString(DataOutputStream(output), "1-" + "7".repeat(40), 32)
        val bytes = output.toByteArray()
        assertEquals(32, bytes.size)
        assertEquals(0.toByte(), bytes.last())
        assertEquals(
            31,
            UsbIpPackets.readFixedString(DataInputStream(ByteArrayInputStream(bytes)), 32).length,
        )
        assertThrows(IOException::class.java) {
            UsbIpPackets.readFixedString(
                DataInputStream(ByteArrayInputStream(ByteArray(32) { 65 })),
                32,
            )
        }
    }

    @Test
    fun testFixedStringRoundTrip() {
        val testStr = "1-1.3"
        val bos = ByteArrayOutputStream()
        val dos = DataOutputStream(bos)

        UsbIpPackets.writeFixedString(dos, testStr, UsbIpConstants.SYSFS_BUSID_SIZE)
        dos.flush()

        val dis = DataInputStream(ByteArrayInputStream(bos.toByteArray()))
        val recovered = UsbIpPackets.readFixedString(dis, UsbIpConstants.SYSFS_BUSID_SIZE)

        assertEquals(testStr, recovered)
    }

    @Test
    fun testRepDevlistRoundTrip() {
        val interfaces =
            listOf(
                UsbInterfaceInfo(0, 3, 0, 0, 1),
                UsbInterfaceInfo(1, 3, 1, 2, 2),
            )
        val originalDevice =
            UsbExportedDevice(
                busId = "1-1",
                path = "/sys/devices/usb1/1-1",
                busNum = 1,
                devNum = 42,
                speed = UsbIpConstants.USB_SPEED_HIGH,
                vendorId = 0x046D,
                productId = 0xC24F,
                bcdDevice = 0x0200,
                deviceClass = 0,
                deviceSubclass = 0,
                deviceProtocol = 0,
                configurationValue = 1,
                numConfigurations = 1,
                interfaces = interfaces,
                productName = "Logitech G Pro Gaming Mouse",
                manufacturerName = "Logitech",
            )

        val bos = ByteArrayOutputStream()
        val dos = DataOutputStream(bos)

        UsbIpPackets.writeRepDevlist(dos, listOf(originalDevice))
        dos.flush()

        val dis = DataInputStream(ByteArrayInputStream(bos.toByteArray()))
        val version = dis.readShort().toInt()
        val opcode = dis.readShort()
        val status = dis.readInt()

        assertEquals(UsbIpConstants.USBIP_VERSION, version)
        assertEquals(UsbIpConstants.OP_REP_DEVLIST, opcode)
        assertEquals(UsbIpConstants.USBIP_STATUS_OK, status)

        val recoveredList = UsbIpPackets.readRepDevlist(dis)
        assertEquals(1, recoveredList.size)

        val recoveredDev = recoveredList[0]
        assertEquals("1-1", recoveredDev.busId)
        assertEquals(0x046D, recoveredDev.vendorId)
        assertEquals(0xC24F, recoveredDev.productId)
        assertEquals(UsbIpConstants.USB_SPEED_HIGH, recoveredDev.speed)
        assertEquals(2, recoveredDev.interfaces.size)
        assertEquals(3, recoveredDev.interfaces[0].interfaceClass)
    }

    @Test
    fun testUrbReturnSubmitRoundTrip() {
        val bos = ByteArrayOutputStream()
        val dos = DataOutputStream(bos)

        val seqNum = 1001
        val payload = byteArrayOf(0x01, 0x02, 0x03, 0x04, 0x05)

        UsbIpUrb.writeRetSubmit(
            output = dos,
            seqNum = seqNum,
            direction = UsbIpConstants.USBIP_DIR_IN,
            status = UsbIpConstants.USBIP_STATUS_OK,
            actualLength = payload.size,
            startFrame = 0,
            numberOfPackets = 0,
            errorCount = 0,
            data = payload,
        )
        dos.flush()

        val dis = DataInputStream(ByteArrayInputStream(bos.toByteArray()))
        val cmd = dis.readInt()
        val readSeq = dis.readInt()
        val readDev = dis.readInt()
        val readDir = dis.readInt()
        val readEp = dis.readInt()
        val readStatus = dis.readInt()
        val readLen = dis.readInt()
        dis.readInt() // startFrame
        dis.readInt() // numPackets
        dis.readInt() // errorCount
        val setup = ByteArray(8)
        dis.readFully(setup)

        val readPayload = ByteArray(readLen)
        dis.readFully(readPayload)

        assertEquals(UsbIpConstants.USBIP_RET_SUBMIT, cmd)
        assertEquals(seqNum, readSeq)
        assertEquals(0, readDev)
        assertEquals(0, readDir)
        assertEquals(0, readEp)
        assertEquals(UsbIpConstants.USBIP_STATUS_OK, readStatus)
        assertEquals(payload.size, readLen)
        assertEquals(0x05.toByte(), readPayload[4])
    }

    @Test
    fun writeRetSubmitRefusesTruncatedOrNullInPayloadBeforeWritingHeader() {
        val bosNull = ByteArrayOutputStream()
        assertThrows(IOException::class.java) {
            UsbIpUrb.writeRetSubmit(
                output = DataOutputStream(bosNull),
                seqNum = 99,
                direction = UsbIpConstants.USBIP_DIR_IN,
                status = UsbIpConstants.USBIP_STATUS_OK,
                actualLength = 16,
                startFrame = 0,
                numberOfPackets = 0,
                errorCount = 0,
                data = null,
            )
        }
        assertEquals(0, bosNull.size())

        val bosShort = ByteArrayOutputStream()
        assertThrows(IOException::class.java) {
            UsbIpUrb.writeRetSubmit(
                output = DataOutputStream(bosShort),
                seqNum = 100,
                direction = UsbIpConstants.USBIP_DIR_IN,
                status = UsbIpConstants.USBIP_STATUS_OK,
                actualLength = 16,
                startFrame = 0,
                numberOfPackets = 0,
                errorCount = 0,
                data = ByteArray(8),
            )
        }
        assertEquals(0, bosShort.size())
    }
}
