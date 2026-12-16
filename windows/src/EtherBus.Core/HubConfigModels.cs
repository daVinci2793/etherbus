namespace EtherBus.Core;

public sealed record StaticPeerEntry(string Name, string Host);

public sealed record AllowlistRule(
    string Id,
    string? ControllerPath = null,
    string? PortChain = null,
    string? HardwareId = null,
    string? SerialNumber = null,
    bool AllowMassStorage = false,
    string? Label = null);

/// <summary>
/// Administrator-authored read-only configuration loaded from `/etc/etherbus/hub.json`.
/// An absent configuration file cleanly defaults to `NodeRole.Client`.
/// </summary>
public sealed record HubConfiguration(
    int SchemaVersion = HubConfiguration.CurrentSchemaVersion,
    NodeRole Role = NodeRole.Client,
    IReadOnlyList<string>? BindAddresses = null,
    int TcpKeepAliveIdleSeconds = 10,
    int TcpKeepAliveIntervalSeconds = 3,
    int TcpKeepAliveRetryCount = 3,
    int ReclaimTimeoutSeconds = 15,
    int MaxBoundDevices = HubConfiguration.KernelMaxBusIdLimit,
    IReadOnlyList<StaticPeerEntry>? StaticPeers = null,
    IReadOnlyList<AllowlistRule>? AllowlistRules = null)
{
    public const int CurrentSchemaVersion = 1;
    public const int KernelMaxBusIdLimit = 16;

    public static HubConfiguration DefaultClient => new(
        SchemaVersion: CurrentSchemaVersion,
        Role: NodeRole.Client,
        BindAddresses: Array.Empty<string>(),
        StaticPeers: Array.Empty<StaticPeerEntry>(),
        AllowlistRules: Array.Empty<AllowlistRule>());
}
