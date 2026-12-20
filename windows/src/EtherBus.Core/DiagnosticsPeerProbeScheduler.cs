namespace EtherBus.Core;

public enum PeerProbeFailureKind
{
    None = 0,
    LocalService = 1,
    TransientPeer = 2,
    PermanentPeer = 3
}

public sealed record PeerProbeState(
    int ConsecutiveFailures,
    TimeSpan NextEligibleAt,
    string? LastErrorCode,
    PeerProbeFailureKind LastFailureKind,
    string PeerSignature)
{
    public bool IsPausedUntilManualRefresh =>
        LastFailureKind == PeerProbeFailureKind.PermanentPeer && NextEligibleAt == TimeSpan.MaxValue;

    public bool IsEligible(TimeSpan now, bool forceProbe = false) =>
        forceProbe || now >= NextEligibleAt;

    public TimeSpan? RemainingBackoff(TimeSpan now)
    {
        if (IsPausedUntilManualRefresh)
        {
            return null;
        }

        var remaining = NextEligibleAt - now;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }
}

/// <summary>
/// Pure functional per-peer probe scheduler implementing capped exponential backoff with equal jitter
/// (AWS Builders' Library / Google SRE client-side throttling principles) on a monotonic clock.
/// Healthy peers remain at base polling cadence while unreachable peers back off independently,
/// local-service IPC hiccups never penalize remote peers, and auth/unsupported peers pause until
/// manual refresh or pairing change.
/// </summary>
public static class DiagnosticsPeerProbeScheduler
{
    public static readonly TimeSpan BaseInterval = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(60);
    private const int MaxExponent = 5;

    public static PeerProbeFailureKind ClassifyErrorCode(string? errorCode) =>
        errorCode switch
        {
            null or "" => PeerProbeFailureKind.TransientPeer,
            "SERVICE_UNAVAILABLE" or "IPC_ERROR" or "COMMAND_TIMEOUT" => PeerProbeFailureKind.LocalService,
            "UNAUTHORIZED" or "REMOTE_METRICS_UNSUPPORTED" or "HOST_IDENTITY_CHANGED" => PeerProbeFailureKind.PermanentPeer,
            _ => PeerProbeFailureKind.TransientPeer
        };

    /// <summary>
    /// Computes capped exponential backoff with equal jitter in [0.75x, 1.0x] of
    /// min(60 s, 3 s * 2^clamp(consecutiveFailures, 1, 5)).
    /// </summary>
    public static TimeSpan ComputeBackoffDelay(int consecutiveFailures, double jitter01)
    {
        int exp = Math.Clamp(consecutiveFailures, 1, MaxExponent);
        double uncappedMs = BaseInterval.TotalMilliseconds * (1 << exp);
        double cappedMs = Math.Min(MaxBackoff.TotalMilliseconds, uncappedMs);
        double clampedJitter = double.IsFinite(jitter01) ? Math.Clamp(jitter01, 0.0, 1.0) : 1.0;
        double jitteredMs = cappedMs * (0.75 + 0.25 * clampedJitter);
        return TimeSpan.FromMilliseconds(Math.Round(jitteredMs));
    }

    public static PeerProbeState RecordSuccess(string peerSignature) =>
        new(
            ConsecutiveFailures: 0,
            NextEligibleAt: TimeSpan.Zero,
            LastErrorCode: null,
            LastFailureKind: PeerProbeFailureKind.None,
            PeerSignature: peerSignature);

    public static PeerProbeState RecordFailure(
        PeerProbeState? previous,
        TimeSpan now,
        string? errorCode,
        string peerSignature,
        double jitter01)
    {
        var kind = ClassifyErrorCode(errorCode);
        if (kind == PeerProbeFailureKind.LocalService)
        {
            // Local daemon saturation or IPC timeout must not push a healthy remote peer into backoff.
            return previous is not null && string.Equals(previous.PeerSignature, peerSignature, StringComparison.Ordinal)
                ? previous
                : RecordSuccess(peerSignature);
        }

        int priorFailures = previous is not null && string.Equals(previous.PeerSignature, peerSignature, StringComparison.Ordinal)
            ? previous.ConsecutiveFailures
            : 0;
        int nextFailures = Math.Min(100, priorFailures + 1);

        if (kind == PeerProbeFailureKind.PermanentPeer)
        {
            return new PeerProbeState(
                ConsecutiveFailures: nextFailures,
                NextEligibleAt: TimeSpan.MaxValue,
                LastErrorCode: errorCode,
                LastFailureKind: kind,
                PeerSignature: peerSignature);
        }

        TimeSpan delay = ComputeBackoffDelay(nextFailures, jitter01);
        TimeSpan nextEligible = now <= TimeSpan.MaxValue - delay ? now + delay : TimeSpan.MaxValue;
        return new PeerProbeState(
            ConsecutiveFailures: nextFailures,
            NextEligibleAt: nextEligible,
            LastErrorCode: errorCode,
            LastFailureKind: kind,
            PeerSignature: peerSignature);
    }

    /// <summary>
    /// Prunes state for forgotten peers and resets any peer whose pairing timestamp or alias list changed.
    /// </summary>
    public static Dictionary<string, PeerProbeState> PruneAndSync(
        IReadOnlyDictionary<string, PeerProbeState> current,
        IEnumerable<(string Fingerprint, string PeerSignature)> activePeers)
    {
        var next = new Dictionary<string, PeerProbeState>(StringComparer.OrdinalIgnoreCase);
        foreach (var (fp, sig) in activePeers)
        {
            if (current.TryGetValue(fp, out var existing) &&
                string.Equals(existing.PeerSignature, sig, StringComparison.Ordinal))
            {
                next[fp] = existing;
            }
        }

        return next;
    }

    public static string BuildPeerSignature(PairedHost peer) =>
        $"{peer.PairedAt.UtcTicks}|{string.Join(",", peer.Hosts.OrderBy(static h => h, StringComparer.OrdinalIgnoreCase))}";
}
