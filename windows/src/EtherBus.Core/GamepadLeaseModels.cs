using System.Text.Json.Serialization;

namespace EtherBus.Core;

public enum PhysicalGamepadTransport
{
    Unknown = 0,
    Usb = 1,
    Bluetooth = 2
}

public enum GamepadLeaseStatus
{
    Idle = 0,
    Synced = 1,
    Expired = 2
}

public enum GamepadSlotStreamState
{
    WaitingForController = 0,
    Streaming = 1,
    Ambiguous = 2,
    BusyRawUsb = 3,
    Error = 4
}

public enum GamepadLeaseApplyAction
{
    NoopRenew = 0,
    Reconfigure = 1,
    Clear = 2
}

public sealed record EvdevAxisCalibration(
    int Minimum,
    int Maximum,
    int Flat = 0,
    int Fuzz = 0);

public sealed record PhysicalGamepadDescriptor(
    string DevicePath,
    string DeviceKey,
    string HardwareId,
    string Name,
    string? SerialNumber,
    PhysicalGamepadTransport Transport,
    bool SupportsRumble,
    string? UsbBusId,
    IReadOnlyDictionary<ushort, EvdevAxisCalibration> AxisCalibrations);

public sealed record PhysicalGamepadSummary(
    string DeviceKey,
    string HardwareId,
    string Name,
    string? SerialNumber,
    string Transport,
    bool SupportsRumble,
    string? UsbBusId);

public sealed record RemoteGamepadDevice(
    string ServerIp,
    string DeviceKey,
    string VendorId,
    string ProductId,
    string Name,
    string? SerialNumber = null,
    string Transport = "usb",
    bool SupportsRumble = false,
    string? UsbBusId = null)
{
    public string HardwareId =>
        !string.IsNullOrWhiteSpace(VendorId) && !string.IsNullOrWhiteSpace(ProductId)
            ? $"{VendorId.Trim().ToLowerInvariant()}:{ProductId.Trim().ToLowerInvariant()}"
            : string.Empty;
}

public sealed record GamepadSlotBindingSpec(
    int SlotIndex,
    string HardwareId,
    string Label,
    string Profile = "Xbox360",
    string? Serial = null);

public sealed record GamepadLeaseSnapshot(
    GamepadLeaseStatus Status,
    string? OwnerClientId,
    string? DestinationIp,
    int UdpPort,
    string ConfigHash,
    long LeaseExpiresAtMs,
    long LastSyncedAtMs,
    IReadOnlyList<GamepadSlotBindingSpec> Bindings)
{
    public static readonly GamepadLeaseSnapshot Empty = new(
        GamepadLeaseStatus.Idle,
        OwnerClientId: null,
        DestinationIp: null,
        UdpPort: GamepadUdpCodec.DefaultUdpPort,
        ConfigHash: string.Empty,
        LeaseExpiresAtMs: 0,
        LastSyncedAtMs: 0,
        Bindings: []);
}

public sealed record GamepadSlotLeaseSummary(
    int SlotIndex,
    string HardwareId,
    string? Serial,
    string Label,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] GamepadSlotStreamState State,
    string? MatchedDeviceKey = null,
    string? MatchedDeviceName = null,
    bool SupportsRumble = false,
    long PacketsSent = 0,
    long RumbleFramesApplied = 0,
    string? LastError = null);

public sealed record GamepadLeasePublicStatus(
    [property: JsonConverter(typeof(JsonStringEnumConverter))] GamepadLeaseStatus Status,
    string? OwnerClientId,
    string? DestinationIp,
    int UdpPort,
    double ExpiresInSeconds,
    IReadOnlyList<GamepadSlotLeaseSummary> Slots);
