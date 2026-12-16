namespace EtherBus.Core;

/// <summary>
/// Mainline Linux `usbip-host` `usbip_status` numeric codes (`drivers/usb/usbip/usbip_common.h`).
/// </summary>
public enum LinuxUsbIpKernelStatus
{
    Available = 1,
    Used = 2,
    Error = 3
}

public sealed record KernelExportState(
    string BusId,
    KernelDeviceStatus Status,
    string? ActiveRemoteIp,
    long StateEnteredMonotonicMs,
    string? LastError = null);

public sealed record MatchBusIdCleanupPlan(
    IReadOnlyList<string> BusIdsToRemove,
    IReadOnlyList<string> ExternalBusIdsPreserved);

/// <summary>
/// Pure monotonic kernel-truth state machine reconciling EtherBus host state with mainline Linux `usbip_status`
/// and planning stale `match_busid` cleanup without clobbering externally owned registrations.
/// </summary>
public static class HubKernelStateEngine
{
    public static KernelExportState ReconcileStartup(
        string busId,
        LinuxUsbIpKernelStatus observedKernelStatus,
        long nowMonotonicMs) =>
        observedKernelStatus switch
        {
            LinuxUsbIpKernelStatus.Available => new KernelExportState(
                busId, KernelDeviceStatus.Available, null, nowMonotonicMs),
            LinuxUsbIpKernelStatus.Used => new KernelExportState(
                busId, KernelDeviceStatus.Reclaiming, "orphaned-kernel-session", nowMonotonicMs),
            _ => new KernelExportState(
                busId, KernelDeviceStatus.Error, null, nowMonotonicMs,
                "Kernel usbip_status reported SDEV_ST_ERROR on startup; device quarantined.")
        };

    public static Result<KernelExportState> BeginAttach(
        KernelExportState current,
        string remoteIp,
        long nowMonotonicMs)
    {
        if (current.Status != KernelDeviceStatus.Available)
        {
            return Result<KernelExportState>.Fail("DEVICE_NOT_AVAILABLE",
                $"Device '{current.BusId}' is currently {current.Status}; cannot accept new attach.");
        }

        if (string.IsNullOrWhiteSpace(remoteIp))
        {
            return Result<KernelExportState>.Fail("INVALID_REMOTE_IP", "Remote IP address is required.");
        }

        return Result<KernelExportState>.Ok(new KernelExportState(
            current.BusId,
            KernelDeviceStatus.Attaching,
            remoteIp.Trim(),
            nowMonotonicMs));
    }

    public static Result<KernelExportState> CompleteAttach(
        KernelExportState current,
        long nowMonotonicMs)
    {
        if (current.Status != KernelDeviceStatus.Attaching)
        {
            return Result<KernelExportState>.Fail("INVALID_STATE_TRANSITION",
                $"Device '{current.BusId}' cannot transition from {current.Status} to Active.");
        }

        return Result<KernelExportState>.Ok(current with
        {
            Status = KernelDeviceStatus.Active,
            StateEnteredMonotonicMs = nowMonotonicMs,
            LastError = null
        });
    }

    public static KernelExportState BeginReclaim(
        KernelExportState current,
        long nowMonotonicMs,
        string? reason = null) =>
        current with
        {
            Status = KernelDeviceStatus.Reclaiming,
            StateEnteredMonotonicMs = nowMonotonicMs,
            LastError = reason
        };

    public static KernelExportState ReconcileKernelStatus(
        KernelExportState current,
        LinuxUsbIpKernelStatus observedKernelStatus,
        long nowMonotonicMs,
        int reclaimTimeoutSeconds)
    {
        if (observedKernelStatus == LinuxUsbIpKernelStatus.Error)
        {
            return new KernelExportState(
                current.BusId,
                KernelDeviceStatus.Error,
                null,
                nowMonotonicMs,
                "Kernel usbip_status entered SDEV_ST_ERROR; device quarantined until reset or re-plug.");
        }

        if (current.Status == KernelDeviceStatus.Reclaiming)
        {
            if (observedKernelStatus == LinuxUsbIpKernelStatus.Available)
            {
                return new KernelExportState(current.BusId, KernelDeviceStatus.Available, null, nowMonotonicMs);
            }

            long elapsedMs = Math.Max(0, nowMonotonicMs - current.StateEnteredMonotonicMs);
            if (elapsedMs >= reclaimTimeoutSeconds * 1000L)
            {
                return new KernelExportState(
                    current.BusId,
                    KernelDeviceStatus.Error,
                    null,
                    nowMonotonicMs,
                    $"Kernel teardown exceeded reclaimTimeoutSeconds ({reclaimTimeoutSeconds}s); device quarantined.");
            }

            return current;
        }

        if (current.Status == KernelDeviceStatus.Active && observedKernelStatus == LinuxUsbIpKernelStatus.Available)
        {
            return new KernelExportState(current.BusId, KernelDeviceStatus.Available, null, nowMonotonicMs);
        }

        return current;
    }

    /// <summary>
    /// Computes which `match_busid` entries EtherBus must remove (`del &lt;busid&gt;`) so unplugged or
    /// unallowed devices never leave stale kernel matches that could hijack a replacement USB device,
    /// while leaving externally registered bus IDs untouched.
    /// </summary>
    public static MatchBusIdCleanupPlan PlanMatchBusIdCleanup(
        IReadOnlyCollection<string> kernelMatchBusIds,
        IReadOnlySet<string> etherBusOwnedBusIds,
        IReadOnlySet<string> currentlyAllowedBusIds)
    {
        var toRemove = new List<string>();
        var externalPreserved = new List<string>();

        foreach (string raw in kernelMatchBusIds)
        {
            string busId = raw.Trim();
            if (string.IsNullOrEmpty(busId))
            {
                continue;
            }

            if (!etherBusOwnedBusIds.Contains(busId))
            {
                externalPreserved.Add(busId);
                continue;
            }

            if (!currentlyAllowedBusIds.Contains(busId))
            {
                toRemove.Add(busId);
            }
        }

        return new MatchBusIdCleanupPlan(toRemove, externalPreserved);
    }

    public static bool CanBindAnotherDevice(
        IReadOnlyCollection<string> kernelMatchBusIds,
        int maxBoundDevices) =>
        kernelMatchBusIds.Count < Math.Min(maxBoundDevices, HubConfiguration.KernelMaxBusIdLimit);
}
