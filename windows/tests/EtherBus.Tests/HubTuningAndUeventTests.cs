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

    [Fact]
    public void UsbDescriptorParser_TryExtractFirstConfigurationValue_ExtractsNonZeroConfigAndRejectsMalformed()
    {
        // Valid 18B device descriptor + 9B configuration descriptor with bConfigurationValue = 2 (offset 5).
        byte[] configTwo =
        [
            18, 0x01, 0x00, 0x02, 0x00, 0x00, 0x00, 64, 0x6d, 0x04, 0x77, 0xc0, 0x00, 0x01, 1, 2, 0, 1,
            9, 0x02, 18, 0, 1, 2, 0, 0xa0, 50,
            9, 0x04, 0, 0, 1, 0x03, 0x01, 0x02, 0
        ];
        Assert.Equal((byte)2, UsbDescriptorParser.TryExtractFirstConfigurationValue(configTwo));

        // Zero bConfigurationValue must return null.
        byte[] configZero = (byte[])configTwo.Clone();
        configZero[18 + 5] = 0;
        Assert.Null(UsbDescriptorParser.TryExtractFirstConfigurationValue(configZero));

        // Truncated/malformed descriptors return null.
        Assert.Null(UsbDescriptorParser.TryExtractFirstConfigurationValue([18, 0x01, 0x00]));
    }

    [Fact]
    public void LinuxUsbIpHostExporter_EnsureDeviceConfigured_RestoresEmptyConfigWithoutOverwritingActive()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"etherbus-cfg-restore-{Guid.NewGuid():N}");
        string devRoot = Path.Combine(tempRoot, "devices");
        string devDir = Path.Combine(devRoot, "1-1.3");
        string usbipDriver = Path.Combine(tempRoot, "usbip-host");
        string genericDriver = Path.Combine(tempRoot, "usb");
        Directory.CreateDirectory(devDir);
        Directory.CreateDirectory(usbipDriver);
        Directory.CreateDirectory(genericDriver);
        try
        {
            var exporter = new LinuxUsbIpHostExporter(
                NullLogger<LinuxUsbIpHostExporter>.Instance,
                usbDevicesRoot: devRoot,
                usbipHostDriverRoot: usbipDriver,
                genericUsbDriverRoot: genericDriver);

            string cfgPath = Path.Combine(devDir, "bConfigurationValue");
            string statusPath = Path.Combine(devDir, "usbip_status");
            File.WriteAllText(cfgPath, "\n");
            File.WriteAllText(Path.Combine(devDir, "bNumConfigurations"), "1\n");
            byte[] descriptorConfigTwo =
            [
                18, 0x01, 0x00, 0x02, 0x00, 0x00, 0x00, 64, 0x6d, 0x04, 0x77, 0xc0, 0x00, 0x01, 1, 2, 0, 1,
                9, 0x02, 18, 0, 1, 2, 0, 0xa0, 50,
                9, 0x04, 0, 0, 1, 0x03, 0x01, 0x02, 0
            ];
            File.WriteAllBytes(Path.Combine(devDir, "descriptors"), descriptorConfigTwo);

            // Must refuse to configure when device is not bound to usbip-host (usbip_status absent) or Used (status=2).
            exporter.EnsureDeviceConfigured("1-1.3");
            Assert.Equal("", File.ReadAllText(cfgPath).Trim());

            File.WriteAllText(statusPath, "2\n");
            exporter.EnsureDeviceConfigured("1-1.3");
            Assert.Equal("", File.ReadAllText(cfgPath).Trim());

            // Once usbip_status == 1 (Available), empty bConfigurationValue is restored from descriptors (2).
            File.WriteAllText(statusPath, "1\n");
            exporter.EnsureDeviceConfigured("1-1.3");
            Assert.Equal("2", File.ReadAllText(cfgPath).Trim());

            // Already-configured value (e.g. 3) must remain untouched.
            File.WriteAllText(cfgPath, "3\n");
            exporter.EnsureDeviceConfigured("1-1.3");
            Assert.Equal("3", File.ReadAllText(cfgPath).Trim());

            // Without descriptors file, falls back to "1" only when bNumConfigurations == 1.
            File.Delete(Path.Combine(devDir, "descriptors"));
            File.WriteAllText(cfgPath, "");
            exporter.EnsureDeviceConfigured("1-1.3");
            Assert.Equal("1", File.ReadAllText(cfgPath).Trim());

            // Multi-config device (bNumConfigurations == 2): must remember observed active config per
            // (busnum, devnum), restore it for the same generation, and never guess across a new devnum.
            File.WriteAllText(Path.Combine(devDir, "busnum"), "1\n");
            File.WriteAllText(Path.Combine(devDir, "devnum"), "7\n");
            File.WriteAllText(Path.Combine(devDir, "bNumConfigurations"), "2\n");
            File.WriteAllText(cfgPath, "2\n");
            exporter.EnsureDeviceConfigured("1-1.3"); // observes & remembers (1, 7) -> "2"

            File.WriteAllText(cfgPath, "");
            exporter.EnsureDeviceConfigured("1-1.3"); // same generation (1, 7) -> restores "2"
            Assert.Equal("2", File.ReadAllText(cfgPath).Trim());

            // Hotplug replacement increments devnum to 8 -> must NOT apply stale remembered config "2" or guess "1".
            File.WriteAllText(Path.Combine(devDir, "devnum"), "8\n");
            File.WriteAllText(cfgPath, "");
            exporter.EnsureDeviceConfigured("1-1.3");
            Assert.Equal("", File.ReadAllText(cfgPath).Trim());
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void LinuxSysfsUsbEnumerator_ShortCircuitsVhciDevicesWithoutReadingAttributes()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"etherbus-vhci-enum-{Guid.NewGuid():N}");
        string devDir = Path.Combine(tempRoot, "4-1");
        Directory.CreateDirectory(devDir);
        try
        {
            // Bare directory with NO serial/idVendor/bDeviceClass files.
            // EnumerateSingle must short-circuit on /vhci_hcd. canonical path without opening any sysfs
            // attribute files (avoiding serial_show() / usb_lock_device() loopback deadlocks).
            var enumerator = new LinuxSysfsUsbEnumerator(
                logger: null,
                sysfsUsbDevicesRoot: tempRoot,
                resolveCanonicalPath: _ => "/sys/devices/platform/vhci_hcd.0/usb4/4-1");

            var dev = enumerator.EnumerateSingle("4-1");
            Assert.NotNull(dev);
            Assert.True(dev.IsImportedVirtualDevice);
            Assert.Equal(HubPolicyOutcome.ExcludedInvariant, HubPolicyEngine.Evaluate(dev, []).Outcome);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }
}
