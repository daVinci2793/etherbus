using EtherBus.Core;

namespace EtherBus.Service.Hub;

public interface ILinuxEvdevEnumerator
{
    IReadOnlyList<PhysicalGamepadDescriptor> EnumerateGamepads();
}

public interface IGamepadLeaseCoordinator
{
    bool IsUsbDeviceClaimedByGamepadLease(string hardwareId, string? serialNumber);
    void NotifyTopologyChanged();
    IReadOnlyList<PhysicalGamepadSummary> GetDetectedGamepads();
    GamepadLeasePublicStatus GetPublicLeaseStatus();
    (long PacketsSent, long RumbleFramesApplied, int ActiveStreams) GetTelemetryCounts();
    Result<GamepadLeaseApplyAction> ApplySetGamepadSlots(
        string clientId,
        string remoteIp,
        string jsonPayload,
        Func<string, bool> isClientStillAuthorized);
    void RevokePeer(string clientId);
}
