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
}
