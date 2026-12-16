using System.Net.Sockets;
using System.Text;
using EtherBus.Core;
using EtherBus.Service.Hub;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EtherBus.Tests;

public sealed class HubTuningAndUeventTests
{
    [Fact]
    public void LinuxUeventParser_MatchesPhysicalUsbDeviceEventsAndIgnoresVhciAndNoise()
    {
        static byte[] MakeUevent(params string[] lines) =>
            Encoding.UTF8.GetBytes(string.Join('\0', lines) + "\0");

        byte[] usbAdd = MakeUevent(
            "add@/devices/pci0000:00/0000:00:14.0/usb1/1-1/1-1.3",
            "ACTION=add",
            "DEVPATH=/devices/pci0000:00/0000:00:14.0/usb1/1-1/1-1.3",
            "SUBSYSTEM=usb",
            "DEVTYPE=usb_device");
        Assert.True(LinuxUeventParser.IsRelevantPhysicalUsbEvent(usbAdd));

        byte[] usbInterfaceNoise = MakeUevent(
            "ACTION=add",
            "DEVPATH=/devices/pci0000:00/0000:00:14.0/usb1/1-1/1-1.3/1-1.3:1.0",
            "SUBSYSTEM=usb",
            "DEVTYPE=usb_interface");
        Assert.False(LinuxUeventParser.IsRelevantPhysicalUsbEvent(usbInterfaceNoise));

        byte[] vhciImported = MakeUevent(
            "ACTION=add",
            "DEVPATH=/devices/platform/vhci_hcd.0/usb3/3-1",
            "SUBSYSTEM=usb",
            "DEVTYPE=usb_device");
        Assert.False(LinuxUeventParser.IsRelevantPhysicalUsbEvent(vhciImported));

        byte[] netEvent = MakeUevent(
            "ACTION=change",
            "DEVPATH=/devices/virtual/net/wg0",
            "SUBSYSTEM=net");
        Assert.False(LinuxUeventParser.IsRelevantPhysicalUsbEvent(netEvent));
    }

    [Fact]
    public void HubSocketTuning_ComputesBoundedTcpUserTimeoutAlignedWithKeepalives()
    {
        var defaultCfg = new HubConfiguration(
            TcpKeepAliveIdleSeconds: 10,
            TcpKeepAliveIntervalSeconds: 3,
            TcpKeepAliveRetryCount: 3);
        // (10 + 3*3)*1000 - 500 = 18500 ms
        Assert.Equal(18_500, HubSocketTuning.ComputeTcpUserTimeoutMs(defaultCfg));

        var aggressiveCfg = new HubConfiguration(
            TcpKeepAliveIdleSeconds: 5,
            TcpKeepAliveIntervalSeconds: 2,
            TcpKeepAliveRetryCount: 3);
        // (5 + 2*3)*1000 - 500 = 10500 ms
        Assert.Equal(10_500, HubSocketTuning.ComputeTcpUserTimeoutMs(aggressiveCfg));
    }

    [Fact]
    public void HubSocketTuning_SelectsAdaptiveReconcileInterval()
    {
        Assert.Equal(TimeSpan.FromSeconds(1), HubSocketTuning.ComputeReconcileInterval(hasReclaimingDevices: true, hasActiveSessions: false, ueventMonitorActive: true));
        Assert.Equal(TimeSpan.FromSeconds(1), HubSocketTuning.ComputeReconcileInterval(hasReclaimingDevices: true, hasActiveSessions: true, ueventMonitorActive: true));
        Assert.Equal(TimeSpan.FromSeconds(2), HubSocketTuning.ComputeReconcileInterval(hasReclaimingDevices: false, hasActiveSessions: true, ueventMonitorActive: true));
        Assert.Equal(TimeSpan.FromSeconds(15), HubSocketTuning.ComputeReconcileInterval(hasReclaimingDevices: false, hasActiveSessions: false, ueventMonitorActive: true));
        Assert.Equal(TimeSpan.FromSeconds(2), HubSocketTuning.ComputeReconcileInterval(hasReclaimingDevices: false, hasActiveSessions: false, ueventMonitorActive: false));
    }

    [Fact]
    public async Task ApplyKernelKeepAlives_And_UeventMonitor_WorkCleanlyOnLinux()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var cfg = new HubConfiguration(
            TcpKeepAliveIdleSeconds: 6,
            TcpKeepAliveIntervalSeconds: 2,
            TcpKeepAliveRetryCount: 3);

        LinuxUsbIpHostListener.ApplyKernelKeepAlives(socket, cfg);

        if (OperatingSystem.IsLinux())
        {
            byte[] raw = new byte[4];
            int len = socket.GetRawSocketOption(
                HubSocketTuning.LinuxSolTcp,
                HubSocketTuning.LinuxTcpUserTimeoutOption,
                raw);
            Assert.Equal(4, len);
            Assert.Equal(HubSocketTuning.ComputeTcpUserTimeoutMs(cfg), BitConverter.ToInt32(raw));

            var monitor = new LinuxUsbUeventMonitor(NullLogger<LinuxUsbUeventMonitor>.Instance);
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));
            await monitor.RunAsync(() => { }, cts.Token);
            Assert.False(monitor.IsActive);
        }
    }

    [Fact]
    public void UsbDescriptorParser_FailsClosed_OnTruncatedConfigurationOrMissingConfigs()
    {
        // Truncated cleanly on an interface descriptor boundary: wTotalLength claims 27 bytes (config + 2 interfaces),
        // but only 18 bytes of the config (config + 1st non-storage interface) are present.
        byte[] truncatedConfig =
        [
            18, 0x01, 0x00, 0x02, 0x00, 0x00, 0x00, 64, 0x6b, 0x1d, 0x04, 0x01, 0x00, 0x01, 1, 2, 3, 1,
            9, 0x02, 27, 0, 2, 1, 0, 0x80, 50,
            9, 0x04, 0, 0, 1, 0x02, 0x02, 0x01, 0
        ];
        var res1 = UsbDescriptorParser.ParseInterfaceClasses(truncatedConfig);
        Assert.False(res1.IsSuccess);
        Assert.Equal("USB_DESCRIPTOR_TRUNCATED", res1.ErrorCode);

        // Device descriptor claims bNumConfigurations = 2, but only 1 configuration is present.
        byte[] missingSecondConfig =
        [
            18, 0x01, 0x00, 0x02, 0x00, 0x00, 0x00, 64, 0x6b, 0x1d, 0x04, 0x01, 0x00, 0x01, 1, 2, 3, 2,
            9, 0x02, 18, 0, 1, 1, 0, 0x80, 50,
            9, 0x04, 0, 0, 1, 0x02, 0x02, 0x01, 0
        ];
        var res2 = UsbDescriptorParser.ParseInterfaceClasses(missingSecondConfig);
        Assert.False(res2.IsSuccess);
        Assert.Equal("USB_DESCRIPTOR_TRUNCATED", res2.ErrorCode);
    }

    [Fact]
    public void UnbindDevice_SkipsRebind_WhenDeviceNotBoundToUsbIpHost()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"etherbus-unbind-test-{Guid.NewGuid():N}");
        string devRoot = Path.Combine(tempRoot, "devices");
        string devDir = Path.Combine(devRoot, "1-1");
        string usbipDriver = Path.Combine(tempRoot, "usbip-host");
        string genericDriver = Path.Combine(tempRoot, "usb");
        Directory.CreateDirectory(devDir);
        Directory.CreateDirectory(usbipDriver);
        Directory.CreateDirectory(genericDriver);
        try
        {
            File.WriteAllText(Path.Combine(usbipDriver, "match_busid"), "");
            File.WriteAllText(Path.Combine(usbipDriver, "rebind"), "UNTOUCHED");

            var exporter = new LinuxUsbIpHostExporter(
                NullLogger<LinuxUsbIpHostExporter>.Instance,
                usbDevicesRoot: devRoot,
                usbipHostDriverRoot: usbipDriver,
                genericUsbDriverRoot: genericDriver);

            var result = exporter.UnbindDevice("1-1");
            // On a plain temp file, writing "del 1-1" leaves "1-1" in match_busid, verifying ownership-retention detection,
            // while usbip_status absence guarantees usbip-host `rebind` is never touched.
            Assert.False(result.IsSuccess);
            Assert.Equal("MATCH_BUSID_STILL_PRESENT", result.ErrorCode);
            Assert.Equal("UNTOUCHED", File.ReadAllText(Path.Combine(usbipDriver, "rebind")));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }
}
