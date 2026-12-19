namespace EtherBus.Core;

public enum FavoriteAttachPolicy
{
    Always,
    OnlyDuringStream,
    Manual
}

public sealed record RemoteUsbDevice(
    string ServerIp,
    string BusId,
    string Description,
    string VendorId,
    string ProductId,
    FavoriteAttachPolicy? HostPolicy = null)
{
    public string HardwareId =>
        !string.IsNullOrWhiteSpace(VendorId) && !string.IsNullOrWhiteSpace(ProductId)
            ? $"{VendorId.Trim().ToLowerInvariant()}:{ProductId.Trim().ToLowerInvariant()}"
            : string.Empty;
}

public sealed record AttachedUsbDevice(
    int Port,
    string ServerIp,
    string BusId,
    string Description,
    string HardwareId,
    DateTimeOffset AttachedAtUtc);

public sealed record SavedFavorite(
    string ServerIp,
    string BusId,
    string Description,
    string HardwareId,
    FavoriteAttachPolicy Policy,
    string ReceiveMode = "standard",
    string? CustomSerial = null);

public sealed record DiscoveredHost(
    string ServerIp,
    double LatencyMs,
    IReadOnlyList<RemoteUsbDevice> Devices,
    DateTimeOffset LastQueriedUtc,
    IReadOnlyList<RemoteGamepadDevice>? Gamepads = null);

public sealed record ServiceConfig(
    bool AutoScanOnStart = true,
    bool AutoConnectFavorites = true,
    bool SunshineHandoff = true,
    bool AutoDetachOnSleep = true,
    string DefaultHostIp = "",
    int SunshinePort = 47989,
    IReadOnlyList<GamepadSlotConfig>? GamepadSlots = null,
    IReadOnlyDictionary<string, string>? HostNicknames = null);

public sealed record ServiceSnapshot(
    long Version,
    int ServicePid,
    string ServiceAccount,
    bool IsStreamActive,
    bool IsPowerSuspended,
    IReadOnlyList<AttachedUsbDevice> AttachedDevices,
    IReadOnlyList<DiscoveredHost> DiscoveredHosts,
    IReadOnlyList<SavedFavorite> Favorites,
    DateTimeOffset CapturedAtUtc,
    ServiceConfig? Config = null,
    IReadOnlyList<GamepadSlotStatus>? GamepadSlotStatuses = null,
    string? PortEnumerationError = null);

public sealed record DriverStatus(
    bool IsReady,
    string Platform,
    string? BinaryPath,
    string Summary);

public sealed record ScanLanResult(
    IReadOnlyList<string> DiscoveredHosts,
    double DurationMs);

public sealed record ReconciliationPlan(
    IReadOnlyList<int> PortsToDetach,
    IReadOnlyList<SavedFavorite> FavoritesToAttach,
    IReadOnlyList<string> Diagnostics);
