using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace EtherBus.Core;

public sealed record RemoteHostDiagnosticsEntry(
    bool Paired,
    bool Reachable,
    double? ControlRpcRttMs,
    RemoteHostMetricsSummary? Summary);

public sealed record DiagnosticsReportInput(
    string UiVersion,
    ServiceHealth? Health,
    DriverStatus? DriverStatus,
    ServiceSnapshot? Snapshot,
    LocalMetricsSnapshot? LocalMetrics,
    IReadOnlyList<RemoteHostDiagnosticsEntry> RemoteHosts,
    DateTimeOffset GeneratedAtUtc);

/// <summary>
/// Pure strict-allowlist redacted diagnostics formatter.
/// Only allowlisted structural fields, numeric telemetry, and fixed vocabulary tokens are emitted.
/// IP addresses, hostnames, nicknames, TLS fingerprints, USB serials, device names, client IDs,
/// and free-form error strings are excluded by construction.
/// </summary>
public static partial class DiagnosticsReportFormatter
{
    private static readonly FrozenSet<string> AllowedMetricNames = FrozenSet.ToFrozenSet(
    [
        "etherbus.gamepad.packets",
        "etherbus.gamepad.deadman_triggers",
        "etherbus.gamepad.rumble_packets",
        "etherbus.gamepad.lease_renewals",
        "etherbus.gamepad.slots_mounted",
        "etherbus.hub.devices_bound",
        "etherbus.hub.sessions_active",
        "etherbus.hub.attaches",
        "etherbus.hub.attach.duration",
        "etherbus.hub.session.duration",
        "etherbus.hub.reclaim.duration",
        "etherbus.hub.quarantines",
        "etherbus.hub.hotplug.reconcile.duration",
        "etherbus.hub.netlink.overflows",
        "etherbus.hub.policy_evaluations",
        "etherbus.ipc.requests",
        "etherbus.ipc.request.duration",
        "etherbus.control.tls.requests",
        "etherbus.usbip.client.operations"
    ], StringComparer.Ordinal);

    private static readonly FrozenSet<string> AllowedTagKeys = FrozenSet.ToFrozenSet(
    [
        "outcome",
        "slot",
        "direction",
        "op",
        "command",
        "reason",
        "trigger"
    ], StringComparer.Ordinal);

    private static readonly FrozenSet<string> AllowedTagValues = FrozenSet.ToFrozenSet(
    [
        "ok",
        "accepted",
        "redundant_disconnect",
        "invalid_hmac",
        "malformed",
        "unmapped_slot",
        "replay",
        "sent",
        "send_error",
        "error",
        "rejected",
        "dropped",
        "coalesced",
        "stale",
        "unauthorized",
        "identity_changed",
        "timeout",
        "inbound",
        "outbound",
        "attach",
        "detach",
        "query",
        "list",
        "startup",
        "uevent",
        "periodic",
        "1",
        "2",
        "3",
        "4",
        "other"
    ], StringComparer.OrdinalIgnoreCase);

    public static string Format(DiagnosticsReportInput input)
    {
        var sb = new StringBuilder(1024);
        sb.AppendLine("=== EtherBus Redacted Diagnostics ===");
        sb.AppendLine(CultureInfo.InvariantCulture, $"GeneratedUtc: {input.GeneratedAtUtc:yyyy-MM-ddTHH:mm:ssZ}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"UiVersion: {SanitizeVersion(input.UiVersion)}");

        sb.AppendLine();
        sb.AppendLine("[Local Service]");
        if (input.Health is null)
        {
            sb.AppendLine("Status: Offline");
        }
        else
        {
            sb.AppendLine("Status: Online");
            sb.AppendLine(CultureInfo.InvariantCulture, $"ServiceVersion: {SanitizeVersion(input.Health.Version)}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"Mode: {(input.Health.IsWindowsService ? "WindowsService" : "Sidecar")}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"Elevated: {input.Health.IsElevated}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"AttachedPorts: {Math.Max(0, input.Health.AttachedPortCount)}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"HasConfigurationError: {!string.IsNullOrWhiteSpace(input.Health.ConfigurationError)}");
        }

        if (input.DriverStatus is not null)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"DriverPlatform: {NormalizePlatform(input.DriverStatus.Platform)}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"DriverReady: {input.DriverStatus.IsReady}");
        }

        if (input.Snapshot is not null)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"StreamActive: {input.Snapshot.IsStreamActive}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"PowerSuspended: {input.Snapshot.IsPowerSuspended}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"DiscoveredHostCount: {input.Snapshot.DiscoveredHosts.Count}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"SavedFavoriteCount: {input.Snapshot.Favorites.Count}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"PortEnumerationErrorPresent: {!string.IsNullOrWhiteSpace(input.Snapshot.PortEnumerationError)}");

            var slots = input.Snapshot.GamepadSlotStatuses ?? [];
            sb.AppendLine(CultureInfo.InvariantCulture, $"GamepadSlotsConfigured: {slots.Count}");
            if (slots.Count > 0)
            {
                string states = string.Join(", ", slots
                    .OrderBy(s => s.Config.SlotIndex)
                    .Select(s => $"Slot{s.Config.SlotIndex}={s.State}({s.Config.Profile})"));
                sb.AppendLine(CultureInfo.InvariantCulture, $"GamepadSlotStates: {states}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("[Local Telemetry]");
        if (input.LocalMetrics is null)
        {
            sb.AppendLine("Status: Unavailable");
        }
        else
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"CapturedUtc: {input.LocalMetrics.CapturedAtUtc:yyyy-MM-ddTHH:mm:ssZ}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"UptimeSeconds: {Math.Max(0, input.LocalMetrics.UptimeSeconds)}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"OtlpExportActive: {input.LocalMetrics.OtlpExportActive}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"SeriesTruncated: {input.LocalMetrics.Truncated}");

            foreach (var g in input.LocalMetrics.Gauges
                .Where(e => AllowedMetricNames.Contains(e.Name))
                .OrderBy(e => e.Name, StringComparer.Ordinal))
            {
                string tags = FormatAllowedTags(g.Tags);
                sb.AppendLine(CultureInfo.InvariantCulture, $"Gauge {g.Name}{tags}: {g.Value:0.##}");
            }

            foreach (var c in input.LocalMetrics.Counters
                .Where(e => AllowedMetricNames.Contains(e.Name))
                .OrderBy(e => e.Name, StringComparer.Ordinal)
                .ThenBy(e => FormatAllowedTags(e.Tags), StringComparer.Ordinal))
            {
                string tags = FormatAllowedTags(c.Tags);
                sb.AppendLine(CultureInfo.InvariantCulture, $"Counter {c.Name}{tags}: {c.Value}");
            }

            foreach (var h in input.LocalMetrics.Histograms
                .Where(e => AllowedMetricNames.Contains(e.Name))
                .OrderBy(e => e.Name, StringComparer.Ordinal)
                .ThenBy(e => FormatAllowedTags(e.Tags), StringComparer.Ordinal))
            {
                string tags = FormatAllowedTags(h.Tags);
                double avg = h.Count > 0 ? h.Sum / h.Count : 0;
                double p95 = EstimateQuantileMs(h, 0.95);
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"Histogram {h.Name}{tags}: count={h.Count} avg={avg:0.##}ms p95~={p95:0.##}ms min={h.Min:0.##}ms max={h.Max:0.##}ms");
            }
        }

        sb.AppendLine();
        sb.AppendLine("[Remote Hosts (Anonymized)]");
        if (input.RemoteHosts.Count == 0)
        {
            sb.AppendLine("Count: 0");
        }
        else
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"Count: {input.RemoteHosts.Count}");
            var ordered = input.RemoteHosts
                .OrderByDescending(h => h.Paired)
                .ThenByDescending(h => h.Reachable)
                .ThenBy(h => NormalizePlatform(h.Summary?.Platform), StringComparer.Ordinal)
                .ToList();

            for (int i = 0; i < ordered.Count; i++)
            {
                var h = ordered[i];
                string rtt = h.ControlRpcRttMs is double ms && double.IsFinite(ms) && ms >= 0
                    ? $"{ms:0.##}ms"
                    : "N/A";
                if (!h.Paired)
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"Host #{i + 1}: paired=false reachable=N/A");
                    continue;
                }

                if (!h.Reachable || h.Summary is null)
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"Host #{i + 1}: paired=true reachable=false controlRpcRtt={rtt}");
                    continue;
                }

                var s = h.Summary;
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"Host #{i + 1}: paired=true reachable=true status={NormalizeRemoteStatus(s.Status)} platform={NormalizePlatform(s.Platform)} " +
                    $"uptime={Math.Max(0, s.UptimeSeconds)}s controlRpcRtt={rtt} sessions={Math.Max(0, s.ActiveSessions)} exported={Math.Max(0, s.ExportedDevices)} " +
                    $"gpSent={FormatOptionalLong(s.GamepadPacketsSent)} gpRecv={FormatOptionalLong(s.GamepadPacketsReceived)} " +
                    $"rumble={Math.Max(0, s.RumblePacketsHandled)} authRej={Math.Max(0, s.AuthRejections)} " +
                    $"urbErr={FormatOptionalLong(s.UsbUrbErrors)} reclaimErr={FormatOptionalLong(s.KernelReclaimErrors)} " +
                    $"detectedGp={FormatOptionalInt(s.DetectedGamepads)} activeGpStreams={FormatOptionalInt(s.ActiveGamepadStreams)}");
            }
        }

        return sb.ToString();
    }

    public static double EstimateQuantileMs(MetricHistogramEntry histogram, double quantile)
    {
        if (histogram.Count <= 0 || histogram.BucketCounts.Count == 0)
        {
            return 0;
        }

        long target = (long)Math.Ceiling(histogram.Count * Math.Clamp(quantile, 0.0, 1.0));
        long cumulative = 0;
        for (int i = 0; i < histogram.BucketCounts.Count; i++)
        {
            cumulative += histogram.BucketCounts[i];
            if (cumulative >= target)
            {
                return i < histogram.BucketBoundsMs.Count
                    ? histogram.BucketBoundsMs[i]
                    : histogram.Max;
            }
        }

        return histogram.Max;
    }

    public static string NormalizePlatform(string? rawPlatform) =>
        rawPlatform?.Trim().ToLowerInvariant() switch
        {
            "linux" or "linux-hub" => "Linux",
            "android" or "android-tv" => "Android",
            "windows" or "win32" or "win-x64" => "Windows",
            _ => "Unknown"
        };

    private static string NormalizeRemoteStatus(string? rawStatus) =>
        rawStatus?.Trim().ToLowerInvariant() switch
        {
            "ok" or "ready" or "healthy" => "OK",
            "degraded" or "warning" => "Degraded",
            _ => "Other"
        };

    private static string SanitizeVersion(string? rawVersion)
    {
        string trimmed = rawVersion?.Trim() ?? string.Empty;
        return VersionRegex().IsMatch(trimmed) ? trimmed : "unknown";
    }

    private static string FormatOptionalLong(long? value) =>
        value is long v && v >= 0 ? v.ToString(CultureInfo.InvariantCulture) : "N/A";

    private static string FormatOptionalInt(int? value) =>
        value is int v && v >= 0 ? v.ToString(CultureInfo.InvariantCulture) : "N/A";

    private static string FormatAllowedTags(IReadOnlyDictionary<string, string>? tags)
    {
        if (tags is null || tags.Count == 0)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        foreach (var (key, val) in tags.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (!AllowedTagKeys.Contains(key))
            {
                continue;
            }

            string? safeVal = SanitizeTagValue(key, val);
            if (safeVal is not null)
            {
                parts.Add($"{key}={safeVal}");
            }
        }

        return parts.Count == 0 ? string.Empty : $"[{string.Join(",", parts)}]";
    }

    private static string? SanitizeTagValue(string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value.Trim();
        if (string.Equals(key, "command", StringComparison.Ordinal))
        {
            return IpcCommands.IsKnownCommand(trimmed) ? trimmed : "other";
        }

        return AllowedTagValues.Contains(trimmed) ? trimmed.ToLowerInvariant() : "other";
    }

    [GeneratedRegex(@"^\d{1,4}\.\d{1,4}\.\d{1,4}(?:-(?:alpha|beta|rc|dev|preview)(?:\.\d{1,4})?)?$", RegexOptions.IgnoreCase)]
    private static partial Regex VersionRegex();
}
