using EtherBus.Core;
using Xunit;

namespace EtherBus.Tests;

public sealed class TelemetryCoreTests
{
    [Fact]
    public void CorrelationIdPolicy_AcceptsValidIds_AndReplacesUntrustedOrInjectedValues()
    {
        Assert.True(CorrelationIdPolicy.IsValid("req-123_abc.9"));
        Assert.Equal("req-123_abc.9", CorrelationIdPolicy.Resolve("req-123_abc.9"));

        // Rejects newlines (including trailing \n!), spaces, empty strings, and >64-char values
        Assert.False(CorrelationIdPolicy.IsValid("req-1\n"));
        string trailingNl = CorrelationIdPolicy.Resolve("req-1\n");
        Assert.StartsWith("eb-", trailingNl, StringComparison.Ordinal);

        string injected = CorrelationIdPolicy.Resolve("req-1\r\nFAKE LOG");
        Assert.StartsWith("eb-", injected, StringComparison.Ordinal);
        Assert.True(CorrelationIdPolicy.IsValid(injected));

        string oversized = CorrelationIdPolicy.Resolve(new string('a', 65));
        Assert.StartsWith("eb-", oversized, StringComparison.Ordinal);

        Assert.Equal(IpcCommands.GetMetrics, CorrelationIdPolicy.NormalizeIpcCommandTag(IpcCommands.GetMetrics));
        Assert.Equal(CorrelationIdPolicy.UnknownCommandTag, CorrelationIdPolicy.NormalizeIpcCommandTag("EvilCommand\n"));
    }

    [Fact]
    public void LogRuntimeOptions_ParsesValidValues_AndFailsClosedOnInvalidInput()
    {
        var defaults = TelemetryConfigValidator.ParseLogRuntimeOptions(null, null);
        Assert.True(defaults.IsSuccess);
        Assert.Equal("Information", defaults.Value!.MinimumLevel);
        Assert.False(defaults.Value.UseJsonConsole);

        var custom = TelemetryConfigValidator.ParseLogRuntimeOptions("debug", "JSON");
        Assert.True(custom.IsSuccess);
        Assert.Equal("Debug", custom.Value!.MinimumLevel);
        Assert.True(custom.Value.UseJsonConsole);

        Assert.False(TelemetryConfigValidator.ParseLogRuntimeOptions("Verbose", null).IsSuccess);
        Assert.False(TelemetryConfigValidator.ParseLogRuntimeOptions("Information", "xml").IsSuccess);
    }

    [Fact]
    public void TelemetryExportConfig_FailsClosedOnInvalidEndpoints_Credentials_AndOutOfRangeBounds()
    {
        var disabled = TelemetryConfigValidator.ValidateExportConfig(new TelemetryExportConfig(Enabled: false));
        Assert.True(disabled.Config.IsSuccess);
        Assert.False(disabled.Config.Value!.Enabled);
        Assert.Empty(disabled.Warnings);

        var missing = TelemetryConfigValidator.ValidateExportConfig(new TelemetryExportConfig(Enabled: true, OtlpEndpoint: ""));
        Assert.False(missing.Config.IsSuccess);
        Assert.Equal("OTLP_ENDPOINT_MISSING", missing.Config.ErrorCode);

        var creds = TelemetryConfigValidator.ValidateExportConfig(new TelemetryExportConfig(
            Enabled: true, OtlpEndpoint: "https://user:secret@otel.example.com:4318"));
        Assert.False(creds.Config.IsSuccess);
        Assert.Equal("OTLP_CREDENTIALS_FORBIDDEN", creds.Config.ErrorCode);

        var loopbackHttp = TelemetryConfigValidator.ValidateExportConfig(new TelemetryExportConfig(
            Enabled: true, OtlpEndpoint: "http://127.0.0.1:4318"));
        Assert.True(loopbackHttp.Config.IsSuccess);
        Assert.Empty(loopbackHttp.Warnings);

        var remoteHttp = TelemetryConfigValidator.ValidateExportConfig(new TelemetryExportConfig(
            Enabled: true, OtlpEndpoint: "http://10.0.0.5:4318"));
        Assert.True(remoteHttp.Config.IsSuccess);
        Assert.Single(remoteHttp.Warnings);

        var badTimeout = TelemetryConfigValidator.ValidateExportConfig(new TelemetryExportConfig(
            Enabled: true, OtlpEndpoint: "https://otel.example.com:4318", ExportTimeoutSeconds: 30));
        Assert.False(badTimeout.Config.IsSuccess);
        Assert.Equal("OTLP_TIMEOUT_INVALID", badTimeout.Config.ErrorCode);
    }

    [Fact]
    public void LogRateLimiter_ThrottlesBursts_ReportsSuppressedCount_AndCapsTrackedKeys()
    {
        var limiter = new LogRateLimiter(windowMs: 5_000, maxKeys: 3);

        Assert.True(limiter.TryAcquire("udp-hmac", 1_000, out long sup1));
        Assert.Equal(0, sup1);

        Assert.False(limiter.TryAcquire("udp-hmac", 1_001, out long sup2));
        Assert.Equal(0, sup2);
        Assert.False(limiter.TryAcquire("udp-hmac", 5_999, out _));

        // Window elapsed: next acquire succeeds and reports exact 2 suppressed events
        Assert.True(limiter.TryAcquire("udp-hmac", 6_000, out long sup3));
        Assert.Equal(2, sup3);

        // Bounded key eviction works cleanly without unbounded growth
        Assert.True(limiter.TryAcquire("k1", 6_010, out _));
        Assert.True(limiter.TryAcquire("k2", 6_020, out _));
        Assert.True(limiter.TryAcquire("k3", 6_030, out _));
    }

    [Fact]
    public void TelemetryRedaction_ScrubsTokens_Headers_QuerySecrets_AndPemBlocks()
    {
        string raw = "AUTH 0123456789abcdef0123456789abcdef failed on https://u:pw@host/?token=abc123 -----BEGIN PRIVATE KEY-----\nabc\n-----END PRIVATE KEY-----";
        string scrubbed = TelemetryRedaction.ScrubDiagnosticText(raw);

        Assert.DoesNotContain("0123456789abcdef0123456789abcdef", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("pw@", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("abc123", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("BEGIN PRIVATE KEY", scrubbed, StringComparison.Ordinal);
    }

    [Fact]
    public void HidMaestroRumbleDecoder_RecognizesXboxLedOnlyOutput_AsKnownNonRumble()
    {
        // 5-byte XUSB_SET_STATE with LED flag (0x01) and vibration flag (0x02) unset
        byte[] ledOnly = [0x00, 0x06, 0x00, 0x00, 0x01];
        Assert.True(HidMaestroRumbleDecoder.IsKnownNonRumbleOutput(
            VirtualGamepadProfile.Xbox360, HidMaestroRumbleDecoder.XInputOutputSource, 0x00, ledOnly));

        // 5-byte XUSB_SET_STATE with vibration flag (0x02) set is a real rumble packet, not non-rumble
        byte[] rumble = [0x00, 0x00, 0x80, 0x40, 0x02];
        Assert.False(HidMaestroRumbleDecoder.IsKnownNonRumbleOutput(
            VirtualGamepadProfile.Xbox360, HidMaestroRumbleDecoder.XInputOutputSource, 0x00, rumble));

        // Unrecognized source or short payload remains unknown
        Assert.False(HidMaestroRumbleDecoder.IsKnownNonRumbleOutput(
            VirtualGamepadProfile.Xbox360, 0x09, 0x00, ledOnly));
        Assert.False(HidMaestroRumbleDecoder.IsKnownNonRumbleOutput(
            VirtualGamepadProfile.DualSense, HidMaestroRumbleDecoder.XInputOutputSource, 0x00, ledOnly));
    }

    [Fact]
    public void DiagnosticsReportFormatter_EnforcesStrictValueAllowlist_AndNeverLeaksSentinels()
    {
        const string sentinelIp = "198.51.100.42";
        const string sentinelNick = "SecretLivingRoomPi";
        const string sentinelFp = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string sentinelSerial = "SN-SECRET-9999";
        const string sentinelErr = "RAW-EXCEPTION-TOKEN-XYZ";
        const string sentinelAccount = "CONTOSO\\secretuser";
        const string sentinelPlatform = "custom-host-198.51.100.42";
        const string sentinelMetric = "etherbus.secret.custom_metric";
        const string sentinelTagVal = "secret-tag-leak";

        var now = new DateTimeOffset(2026, 12, 19, 18, 0, 0, TimeSpan.Zero);
        var health = new ServiceHealth(
            Pid: 1234,
            ServiceAccount: sentinelAccount,
            Version: "2.5.0",
            IsElevated: true,
            AttachedPortCount: 1,
            StartedAtUtc: now.AddHours(-2),
            IsWindowsService: true,
            ConfigurationError: sentinelErr);

        var driver = new DriverStatus(
            IsReady: true,
            Platform: "windows",
            BinaryPath: @"C:\Users\secret\usbip.exe",
            Summary: sentinelErr);

        var cfg = new ServiceConfig(
            DefaultHostIp: sentinelIp,
            HostNicknames: new Dictionary<string, string> { [sentinelFp] = sentinelNick });

        var snap = new ServiceSnapshot(
            Version: 7,
            ServicePid: 1234,
            ServiceAccount: sentinelAccount,
            IsStreamActive: true,
            IsPowerSuspended: false,
            AttachedDevices: [new AttachedUsbDevice(1, sentinelIp, "1-1.1", "Personal Controller", "dead:beef", now)],
            DiscoveredHosts: [new DiscoveredHost(sentinelIp, 1.4, [], now)],
            Favorites: [new SavedFavorite(sentinelIp, "1-1.1", "Personal Controller", "dead:beef", FavoriteAttachPolicy.Always, CustomSerial: sentinelSerial)],
            CapturedAtUtc: now,
            Config: cfg,
            GamepadSlotStatuses: [new GamepadSlotStatus(new GamepadSlotConfig(1, sentinelNick, BoundHostIp: sentinelIp, BoundHardwareId: "dead:beef", BoundSerial: sentinelSerial), GamepadSlotState.Active)],
            PortEnumerationError: sentinelErr);

        var localMetrics = new LocalMetricsSnapshot(
            CapturedAtUtc: now,
            UptimeSeconds: 7200,
            OtlpExportActive: true,
            Truncated: false,
            Counters:
            [
                new MetricCounterEntry("etherbus.gamepad.packets", "{packet}", new Dictionary<string, string> { ["outcome"] = "accepted", ["host"] = sentinelIp }, 4200),
                new MetricCounterEntry("etherbus.gamepad.packets", "{packet}", new Dictionary<string, string> { ["outcome"] = "invalid_hmac" }, 1),
                new MetricCounterEntry("etherbus.control.tls.requests", "{request}", new Dictionary<string, string> { ["direction"] = "outbound", ["outcome"] = sentinelTagVal }, 3),
                new MetricCounterEntry(sentinelMetric, "{x}", new Dictionary<string, string> { ["outcome"] = "ok" }, 99)
            ],
            Gauges:
            [
                new MetricGaugeEntry("etherbus.gamepad.slots_mounted", "{slot}", new Dictionary<string, string>(), 2)
            ],
            Histograms:
            [
                new MetricHistogramEntry(
                    "etherbus.ipc.request.duration",
                    "ms",
                    new Dictionary<string, string> { ["command"] = IpcCommands.GetMetrics },
                    Count: 10,
                    Sum: 15.0,
                    Min: 0.5,
                    Max: 4.0,
                    BucketBoundsMs: [0.5, 1.0, 2.0, 5.0],
                    BucketCounts: [1, 4, 4, 1])
            ]);

        var remoteHosts = new List<RemoteHostDiagnosticsEntry>
        {
            new(Paired: true, Reachable: true, ControlRpcRttMs: 1.25, Summary: new RemoteHostMetricsSummary(
                Status: "OK",
                Platform: "linux",
                UptimeSeconds: 3600,
                ActiveSessions: 0,
                ExportedDevices: 2,
                GamepadPacketsSent: 9001,
                GamepadPacketsReceived: null,
                RumblePacketsHandled: 12,
                AuthRejections: 0,
                UsbUrbErrors: 0,
                KernelReclaimErrors: null,
                DetectedGamepads: 2,
                ActiveGamepadStreams: 1)),
            new(Paired: true, Reachable: true, ControlRpcRttMs: 2.5, Summary: new RemoteHostMetricsSummary(
                Status: sentinelErr,
                Platform: sentinelPlatform,
                UptimeSeconds: 100,
                ActiveSessions: 0,
                ExportedDevices: 0))
        };

        string report = DiagnosticsReportFormatter.Format(new DiagnosticsReportInput(
            UiVersion: $"2.5.0-{sentinelIp}",
            Health: health,
            DriverStatus: driver,
            Snapshot: snap,
            LocalMetrics: localMetrics,
            RemoteHosts: remoteHosts,
            GeneratedAtUtc: now));

        // Zero sentinel secrets or personal metadata may appear anywhere in the formatted output.
        foreach (string sentinel in new[] { sentinelIp, sentinelNick, sentinelFp, sentinelSerial, sentinelErr, sentinelAccount, sentinelPlatform, sentinelMetric, sentinelTagVal, "Personal Controller", "dead:beef", @"C:\Users\secret" })
        {
            Assert.DoesNotContain(sentinel, report, StringComparison.OrdinalIgnoreCase);
        }

        // Allowlisted structural telemetry and honest N/A values render accurately.
        Assert.Contains("ServiceVersion: 2.5.0", report, StringComparison.Ordinal);
        Assert.Contains("Counter etherbus.gamepad.packets[outcome=accepted]: 4200", report, StringComparison.Ordinal);
        Assert.Contains("Counter etherbus.gamepad.packets[outcome=invalid_hmac]: 1", report, StringComparison.Ordinal);
        Assert.Contains("Counter etherbus.control.tls.requests[direction=outbound,outcome=other]: 3", report, StringComparison.Ordinal);
        Assert.Contains("Histogram etherbus.ipc.request.duration[command=GetMetrics]:", report, StringComparison.Ordinal);
        Assert.Contains("Host #1: paired=true reachable=true status=OK platform=Linux", report, StringComparison.Ordinal);
        Assert.Contains("gpSent=9001 gpRecv=N/A", report, StringComparison.Ordinal);
        Assert.Contains("reclaimErr=N/A detectedGp=2 activeGpStreams=1", report, StringComparison.Ordinal);
        Assert.Contains("status=Other platform=Unknown", report, StringComparison.Ordinal);
    }

    [Fact]
    public void DiagnosticsPeerProbeScheduler_AppliesCappedEqualJitterBackoff_IsolatesLocalErrors_AndPausesAuthErrors()
    {
        string sig = "100|192.0.2.20";
        var t0 = TimeSpan.FromSeconds(10);

        // Backoff progression with jitter01=1.0 (upper bound) and jitter01=0.0 (0.75x lower bound), capped at 60s.
        Assert.Equal(TimeSpan.FromSeconds(6), DiagnosticsPeerProbeScheduler.ComputeBackoffDelay(1, 1.0));
        Assert.Equal(TimeSpan.FromMilliseconds(4500), DiagnosticsPeerProbeScheduler.ComputeBackoffDelay(1, 0.0));
        Assert.Equal(TimeSpan.FromSeconds(12), DiagnosticsPeerProbeScheduler.ComputeBackoffDelay(2, 1.0));
        Assert.Equal(TimeSpan.FromSeconds(24), DiagnosticsPeerProbeScheduler.ComputeBackoffDelay(3, 1.0));
        Assert.Equal(TimeSpan.FromSeconds(48), DiagnosticsPeerProbeScheduler.ComputeBackoffDelay(4, 1.0));
        Assert.Equal(TimeSpan.FromSeconds(60), DiagnosticsPeerProbeScheduler.ComputeBackoffDelay(5, 1.0));
        Assert.Equal(TimeSpan.FromSeconds(45), DiagnosticsPeerProbeScheduler.ComputeBackoffDelay(50, 0.0)); // saturated cap

        // Transient failure backs off; healthy forceProbe always bypasses backoff.
        var s1 = DiagnosticsPeerProbeScheduler.RecordFailure(null, t0, "CONTROL_UNAVAILABLE", sig, jitter01: 1.0);
        Assert.Equal(1, s1.ConsecutiveFailures);
        Assert.False(s1.IsEligible(t0 + TimeSpan.FromSeconds(5)));
        Assert.True(s1.IsEligible(t0 + TimeSpan.FromSeconds(6)));
        Assert.True(s1.IsEligible(t0 + TimeSpan.FromSeconds(1), forceProbe: true));

        // Local-service IPC error does NOT penalize a healthy or existing peer state.
        var afterLocalErr = DiagnosticsPeerProbeScheduler.RecordFailure(s1, t0 + TimeSpan.FromSeconds(7), "SERVICE_UNAVAILABLE", sig, jitter01: 1.0);
        Assert.Equal(s1, afterLocalErr);

        // Permanent auth/unsupported failure pauses until manual refresh or pairing signature change.
        var paused = DiagnosticsPeerProbeScheduler.RecordFailure(s1, t0 + TimeSpan.FromSeconds(10), "UNAUTHORIZED", sig, jitter01: 1.0);
        Assert.True(paused.IsPausedUntilManualRefresh);
        Assert.False(paused.IsEligible(TimeSpan.FromHours(10)));
        Assert.True(paused.IsEligible(TimeSpan.FromHours(10), forceProbe: true));

        // PruneAndSync removes forgotten peers and resets any peer whose pairing/IP signature changed.
        string fpA = new('a', 64);
        string fpB = new('b', 64);
        var map = new Dictionary<string, PeerProbeState> { [fpA] = paused, [fpB] = s1 };
        var synced = DiagnosticsPeerProbeScheduler.PruneAndSync(map, [(fpA, "200|192.0.2.21")]);
        Assert.Empty(synced); // fpB pruned, fpA reset because signature changed!

        var kept = DiagnosticsPeerProbeScheduler.PruneAndSync(map, [(fpA, sig)]);
        Assert.Single(kept);
        Assert.True(kept[fpA].IsPausedUntilManualRefresh);
    }
}
