namespace EtherBus.Core;

/// <summary>
/// Pure socket and reconciliation timing helpers for Linux USB/IP hosting.
/// Aligns Linux `TCP_USER_TIMEOUT` (RFC 5482) with `TCP_KEEPIDLE`/`TCP_KEEPINTVL`/`TCP_KEEPCNT`
/// so both idle and actively-streaming blackholed USB/IP links terminate cleanly within bounded time.
/// </summary>
public static class HubSocketTuning
{
    public const int IpTosLowDelay = 0x10;
    public const int LinuxSolTcp = 6;
    public const int LinuxTcpUserTimeoutOption = 18;

    /// <summary>
    /// Computes Linux `TCP_USER_TIMEOUT` in milliseconds slightly below `keepIdle + keepInterval * keepRetryCount`
    /// so active unacknowledged URB streams do not stall for Linux's default ~15-minute `tcp_retries2` backoff,
    /// while preserving full keepalive retry count on idle links.
    /// </summary>
    public static int ComputeTcpUserTimeoutMs(HubConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        long keepaliveTotalMs = (config.TcpKeepAliveIdleSeconds +
            ((long)config.TcpKeepAliveIntervalSeconds * config.TcpKeepAliveRetryCount)) * 1000L;
        long targetMs = Math.Max(3000L, keepaliveTotalMs - 500L);
        return (int)Math.Min(targetMs, int.MaxValue);
    }

    /// <summary>
    /// Computes adaptive background reconcile interval:
    /// fast 1s polling while any device is awaiting kernel teardown (`Reclaiming`),
    /// 2s polling while any device has an active/attaching TCP session (since socket close emits no USB uevent),
    /// calm 15s fallback when idle and netlink hotplug is active, or 2s fallback when netlink is unavailable.
    /// </summary>
    public static TimeSpan ComputeReconcileInterval(
        bool hasReclaimingDevices,
        bool hasActiveSessions,
        bool ueventMonitorActive)
    {
        if (hasReclaimingDevices)
        {
            return TimeSpan.FromSeconds(1);
        }

        if (hasActiveSessions || !ueventMonitorActive)
        {
            return TimeSpan.FromSeconds(2);
        }

        return TimeSpan.FromSeconds(15);
    }
}
