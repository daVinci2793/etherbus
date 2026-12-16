using EtherBus.Core;
using Xunit;

namespace EtherBus.Tests;

public sealed class HubPolicyEngineTests
{
    private static PhysicalUsbDevice MakeDevice(
        string busId = "1-1.3",
        string sysfsPath = "/sys/devices/platform/scb/fd500000.pcie/pci0000:00/0000:00:00.0/0000:01:00.0/usb1/1-1/1-1.3",
        string controllerPath = "platform/scb/fd500000.pcie/pci0000:00/0000:00:00.0/0000:01:00.0",
        string portChain = "1.3",
        string vid = "0403",
        string pid = "6001",
        string? serial = null,
        byte deviceClass = 0x00,
        byte[]? interfaceClasses = null) =>
        new(busId, sysfsPath, controllerPath, portChain, vid, pid, serial, deviceClass, interfaceClasses ?? [0xFF], "FTDI Serial");

    [Fact]
    public void Evaluate_UnconditionallyExcludesVhciImportedDevice_EvenWhenRuleMatches()
    {
        var vhciDevice = MakeDevice(
            busId: "3-1",
            sysfsPath: "/sys/devices/platform/vhci_hcd.0/usb3/3-1",
            controllerPath: "platform/vhci_hcd.0",
            portChain: "1");
        var rule = new AllowlistRule("allow-ftdi", HardwareId: "0403:6001");

        var eval = HubPolicyEngine.Evaluate(vhciDevice, [rule]);

        Assert.Equal(HubPolicyOutcome.ExcludedInvariant, eval.Outcome);
        Assert.False(eval.IsAllowed);
    }

    [Fact]
    public void Evaluate_UnconditionallyExcludesUsbHubsAndRootHubs()
    {
        var hub = MakeDevice(deviceClass: PhysicalUsbDevice.UsbClassHub);
        var rootHub = MakeDevice(busId: "usb1", deviceClass: 0x00);
        var rule = new AllowlistRule("allow-ftdi", HardwareId: "0403:6001");

        Assert.Equal(HubPolicyOutcome.ExcludedInvariant, HubPolicyEngine.Evaluate(hub, [rule]).Outcome);
        Assert.Equal(HubPolicyOutcome.ExcludedInvariant, HubPolicyEngine.Evaluate(rootHub, [rule]).Outcome);
    }

    [Fact]
    public void Evaluate_DeniesByDefaultWhenNoAllowlistRuleMatches()
    {
        var device = MakeDevice();

        var eval = HubPolicyEngine.Evaluate(device, Array.Empty<AllowlistRule>());

        Assert.Equal(HubPolicyOutcome.DeniedDefault, eval.Outcome);
        Assert.False(eval.IsAllowed);
    }

    [Fact]
    public void Evaluate_BlocksMassStorageCompositeUnlessExplicitOptIn()
    {
        var compositeDisk = MakeDevice(interfaceClasses: [0x02, PhysicalUsbDevice.UsbClassMassStorage]);
        var deniedRule = new AllowlistRule("serial-port", HardwareId: "0403:6001", AllowMassStorage: false);
        var optedInRule = new AllowlistRule("disk-optin", HardwareId: "0403:6001", AllowMassStorage: true);

        Assert.Equal(HubPolicyOutcome.DeniedMassStorage, HubPolicyEngine.Evaluate(compositeDisk, [deniedRule]).Outcome);
        Assert.Equal(HubPolicyOutcome.Allowed, HubPolicyEngine.Evaluate(compositeDisk, [optedInRule]).Outcome);
    }

    [Fact]
    public void Evaluate_MatchesIdenticalAdaptersDeterministicallyByControllerAndPortChain()
    {
        var port3 = MakeDevice(busId: "1-1.3", portChain: "1.3", serial: null);
        var port4 = MakeDevice(busId: "1-1.4", portChain: "1.4", serial: null);
        var rule = new AllowlistRule(
            "console-port-3",
            ControllerPath: "platform/scb/fd500000.pcie/pci0000:00/0000:00:00.0/0000:01:00.0",
            PortChain: "1.3",
            Label: "Switch-Console-3");

        Assert.True(HubPolicyEngine.Evaluate(port3, [rule]).IsAllowed);
        Assert.Equal(HubPolicyOutcome.DeniedDefault, HubPolicyEngine.Evaluate(port4, [rule]).Outcome);
    }

    [Fact]
    public void Evaluate_FailsClosedWhenMultipleRulesMatchSameDevice()
    {
        var device = MakeDevice();
        var ruleA = new AllowlistRule("by-vid", HardwareId: "0403:6001");
        var ruleB = new AllowlistRule("by-port", ControllerPath: device.ControllerPath, PortChain: device.PortChain);

        var eval = HubPolicyEngine.Evaluate(device, [ruleA, ruleB]);

        Assert.Equal(HubPolicyOutcome.DeniedAmbiguous, eval.Outcome);
        Assert.False(eval.IsAllowed);
    }

    [Fact]
    public void EvaluateBatch_FailsClosedIfTwoDevicesCollideOnSamePortPinnedRule()
    {
        var dev1 = MakeDevice(busId: "1-1.3", portChain: "1.3");
        var dev2 = MakeDevice(busId: "2-1.3", portChain: "1.3");
        var rule = new AllowlistRule("port-pin", ControllerPath: dev1.ControllerPath, PortChain: "1.3");

        var results = HubPolicyEngine.EvaluateBatch([dev1, dev2], [rule]);

        Assert.All(results, r => Assert.Equal(HubPolicyOutcome.DeniedAmbiguous, r.Outcome));
    }

    [Fact]
    public void SysfsTopology_ExtractsControllerAndPortChainAndRejectsVhci()
    {
        var ok = HubSysfsTopology.ExtractControllerAndPortChain(
            "/sys/devices/pci0000:00/0000:00:14.0/usb1/1-1/1-1.3",
            "1-1.3");

        Assert.True(ok.IsSuccess);
        Assert.Equal("pci0000:00/0000:00:14.0", ok.Value.ControllerPath);
        Assert.Equal("1.3", ok.Value.PortChain);

        var vhci = HubSysfsTopology.ExtractControllerAndPortChain(
            "/sys/devices/platform/vhci_hcd.0/usb3/3-1",
            "3-1");
        Assert.False(vhci.IsSuccess);
        Assert.Equal("VHCI_EXCLUDED", vhci.ErrorCode);
    }

    [Fact]
    public void UsbDescriptorParser_ExtractsInterfaceClassesFromBinaryDescriptorsIncludingMassStorage()
    {
        // 18-byte device descriptor (class 0x00) + 9-byte config + 9-byte CDC (0x02) + 9-byte Mass Storage (0x08)
        byte[] raw =
        [
            18, 0x01, 0x00, 0x02, 0x00, 0x00, 0x00, 64, 0x6b, 0x1d, 0x04, 0x01, 0x00, 0x01, 1, 2, 3, 1,
            9, 0x02, 27, 0, 2, 1, 0, 0x80, 50,
            9, 0x04, 0, 0, 1, 0x02, 0x02, 0x01, 0,
            9, 0x04, 1, 0, 2, 0x08, 0x06, 0x50, 0
        ];

        var parsed = UsbDescriptorParser.ParseInterfaceClasses(raw);
        Assert.True(parsed.IsSuccess);
        Assert.Equal(new byte[] { 0x02, 0x08 }, parsed.Value);

        Assert.False(UsbDescriptorParser.ParseInterfaceClasses(raw.AsSpan(0, 10)).IsSuccess);
    }
}
