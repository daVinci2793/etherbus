using EtherBus.Core;
using Xunit;

namespace EtherBus.Tests;

public sealed class HubConfigValidatorTests
{
    [Fact]
    public void Validate_AcceptsDefaultClientAndValidHostConfiguration()
    {
        Assert.True(HubConfigValidator.Validate(HubConfiguration.DefaultClient).IsSuccess);

        var hostConfig = new HubConfiguration(
            SchemaVersion: 1,
            Role: NodeRole.Host,
            BindAddresses: ["10.100.0.2"],
            TcpKeepAliveIdleSeconds: 10,
            TcpKeepAliveIntervalSeconds: 3,
            TcpKeepAliveRetryCount: 3,
            ReclaimTimeoutSeconds: 15,
            MaxBoundDevices: 16,
            StaticPeers: [new StaticPeerEntry("workshop-pi", "10.100.0.10")],
            AllowlistRules:
            [
                new AllowlistRule("port-3", ControllerPath: "pci0000:00/0000:00:14.0", PortChain: "1.3", Label: "Serial-3"),
                new AllowlistRule("zigbee", HardwareId: "10C4:EA60", SerialNumber: "00124B")
            ]);

        var validated = HubConfigValidator.Validate(hostConfig);
        Assert.True(validated.IsSuccess);
        Assert.Equal("10c4:ea60", validated.Value!.AllowlistRules![1].HardwareId);
    }

    [Fact]
    public void Validate_RejectsWildcardBindIpv6AndMissingHostBindAddresses()
    {
        var missingBind = new HubConfiguration(Role: NodeRole.Host, BindAddresses: []);
        Assert.Equal("HUB_BIND_REQUIRED", HubConfigValidator.Validate(missingBind).ErrorCode);

        var wildcard = new HubConfiguration(Role: NodeRole.Host, BindAddresses: ["0.0.0.0"]);
        Assert.Equal("HUB_WILDCARD_BIND_FORBIDDEN", HubConfigValidator.Validate(wildcard).ErrorCode);

        var ipv6Bind = new HubConfiguration(Role: NodeRole.Host, BindAddresses: ["fd00::1"]);
        Assert.Equal("HUB_INVALID_BIND_ADDRESS", HubConfigValidator.Validate(ipv6Bind).ErrorCode);

        var ipv6Peer = new HubConfiguration(
            Role: NodeRole.Client,
            StaticPeers: [new StaticPeerEntry("ipv6-hub", "fd00::10")]);
        Assert.Equal("HUB_IPV6_UNSUPPORTED", HubConfigValidator.Validate(ipv6Peer).ErrorCode);
    }

    [Fact]
    public void Validate_EnforcesKernelMaxBusId16KeepaliveAndSchemaBounds()
    {
        var overCap = new HubConfiguration(Role: NodeRole.Client, MaxBoundDevices: 32);
        Assert.Equal("HUB_INVALID_MAX_BOUND", HubConfigValidator.Validate(overCap).ErrorCode);

        var badSchema = new HubConfiguration(SchemaVersion: 2);
        Assert.Equal("HUB_SCHEMA_UNSUPPORTED", HubConfigValidator.Validate(badSchema).ErrorCode);

        var badKeepalive = new HubConfiguration(TcpKeepAliveIdleSeconds: 2);
        Assert.Equal("HUB_INVALID_KEEPALIVE", HubConfigValidator.Validate(badKeepalive).ErrorCode);

        var badReclaim = new HubConfiguration(ReclaimTimeoutSeconds: 3);
        Assert.Equal("HUB_INVALID_RECLAIM_TIMEOUT", HubConfigValidator.Validate(badReclaim).ErrorCode);
    }

    [Fact]
    public void Validate_RejectsIncompletePortPinningDuplicateIdsAndSerialWithoutHardwareId()
    {
        var portOnly = new HubConfiguration(AllowlistRules: [new AllowlistRule("r1", PortChain: "1.3")]);
        Assert.Equal("HUB_INCOMPLETE_PORT_SELECTOR", HubConfigValidator.Validate(portOnly).ErrorCode);

        var vhciRule = new HubConfiguration(AllowlistRules: [new AllowlistRule("r1", ControllerPath: "platform/vhci_hcd.0", PortChain: "1")]);
        Assert.Equal("HUB_INVALID_CONTROLLER_PATH", HubConfigValidator.Validate(vhciRule).ErrorCode);

        var serialWithoutHw = new HubConfiguration(AllowlistRules: [new AllowlistRule("r1", SerialNumber: "ABC")]);
        Assert.Equal("HUB_SERIAL_REQUIRES_HARDWARE_ID", HubConfigValidator.Validate(serialWithoutHw).ErrorCode);

        var dupes = new HubConfiguration(AllowlistRules:
        [
            new AllowlistRule("dup", HardwareId: "0403:6001"),
            new AllowlistRule("dup", HardwareId: "10c4:ea60")
        ]);
        Assert.Equal("HUB_DUPLICATE_RULE_ID", HubConfigValidator.Validate(dupes).ErrorCode);
    }

    [Fact]
    public void IpcPeerIdentity_EnforcesRootOnlyAdminCommands()
    {
        var root = new IpcPeerIdentity(IsAdmin: true, Uid: 0, Gid: 0);
        var groupUser = new IpcPeerIdentity(IsAdmin: false, Uid: 1000, Gid: 998);

        Assert.True(groupUser.AuthorizeCommand("GetHubStatus").IsSuccess);
        Assert.True(groupUser.AuthorizeCommand("ListHubDevices").IsSuccess);

        foreach (string adminCmd in IpcPeerIdentity.AdminOnlyCommands)
        {
            Assert.False(groupUser.AuthorizeCommand(adminCmd).IsSuccess);
            Assert.Equal("IPC_ADMIN_REQUIRED", groupUser.AuthorizeCommand(adminCmd).ErrorCode);
            Assert.True(root.AuthorizeCommand(adminCmd).IsSuccess);
        }
    }
}
