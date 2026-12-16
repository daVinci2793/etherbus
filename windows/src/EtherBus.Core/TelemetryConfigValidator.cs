using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace EtherBus.Core;

/// <summary>
/// Pure correlation-ID validation and sanitization preventing untrusted IPC/network identifiers
/// from injecting control characters or unbounded attribute values into logs and traces.
/// </summary>
public static partial class CorrelationIdPolicy
{
    public const string UnknownCommandTag = "unknown";

    public static bool IsValid(string? candidate) =>
        !string.IsNullOrEmpty(candidate) && ValidIdRegex().IsMatch(candidate);

    public static string Resolve(string? untrustedRequestId)
    {
        if (IsValid(untrustedRequestId))
        {
            return untrustedRequestId!;
        }

        return GenerateInternal();
    }

    public static string GenerateInternal()
    {
        Span<byte> bytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(bytes);
        return $"eb-{Convert.ToHexStringLower(bytes)}";
    }

    public static string NormalizeIpcCommandTag(string? command) =>
        IpcCommands.IsKnownCommand(command) ? command! : UnknownCommandTag;

    [GeneratedRegex("\\A[A-Za-z0-9._-]{1,64}\\z")]
    private static partial Regex ValidIdRegex();
}

/// <summary>
/// Pure fail-closed validators for runtime log options, Phase 2 opt-in OTLP export config,
/// and defense-in-depth telemetry scrubbing.
/// </summary>
public static partial class TelemetryConfigValidator
{
    private static readonly HashSet<string> ValidLogLevels = new(StringComparer.OrdinalIgnoreCase)
    {
        "Trace",
        "Debug",
        "Information",
        "Warning",
        "Error",
        "Critical"
    };

    public static Result<LogRuntimeOptions> ParseLogRuntimeOptions(string? levelEnv, string? formatEnv)
    {
        string minimumLevel = "Information";
        if (!string.IsNullOrWhiteSpace(levelEnv))
        {
            string trimmed = levelEnv.Trim();
            if (!ValidLogLevels.Contains(trimmed))
            {
                return Result<LogRuntimeOptions>.Fail(
                    "INVALID_LOG_LEVEL",
                    $"Unsupported ETHERBUS_LOG_LEVEL '{trimmed}'. Expected Trace, Debug, Information, Warning, Error, or Critical.");
            }

            minimumLevel = ValidLogLevels.First(v => string.Equals(v, trimmed, StringComparison.OrdinalIgnoreCase));
        }

        bool useJson = false;
        if (!string.IsNullOrWhiteSpace(formatEnv))
        {
            string trimmed = formatEnv.Trim();
            if (string.Equals(trimmed, "json", StringComparison.OrdinalIgnoreCase))
            {
                useJson = true;
            }
            else if (!string.Equals(trimmed, "text", StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(trimmed, "console", StringComparison.OrdinalIgnoreCase))
            {
                return Result<LogRuntimeOptions>.Fail(
                    "INVALID_LOG_FORMAT",
                    $"Unsupported ETHERBUS_LOG_FORMAT '{trimmed}'. Expected 'text' or 'json'.");
            }
        }

        return Result<LogRuntimeOptions>.Ok(new LogRuntimeOptions(minimumLevel, useJson));
    }

    public static TelemetryConfigValidationResult ValidateExportConfig(TelemetryExportConfig? config)
    {
        var warnings = new List<string>();
        if (config is null || !config.Enabled)
        {
            var disabled = (config ?? new TelemetryExportConfig()) with { Enabled = false };
            return new TelemetryConfigValidationResult(Result<TelemetryExportConfig>.Ok(disabled), warnings);
        }

        if (string.IsNullOrWhiteSpace(config.OtlpEndpoint))
        {
            return new TelemetryConfigValidationResult(
                Result<TelemetryExportConfig>.Fail("OTLP_ENDPOINT_MISSING", "Telemetry export is enabled, but otlpEndpoint is empty."),
                warnings);
        }

        if (!Uri.TryCreate(config.OtlpEndpoint.Trim(), UriKind.Absolute, out var uri))
        {
            return new TelemetryConfigValidationResult(
                Result<TelemetryExportConfig>.Fail("OTLP_ENDPOINT_INVALID", "otlpEndpoint must be a valid absolute HTTP or HTTPS URI."),
                warnings);
        }

        bool isHttp = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        bool isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        if (!isHttp && !isHttps)
        {
            return new TelemetryConfigValidationResult(
                Result<TelemetryExportConfig>.Fail("OTLP_SCHEME_UNSUPPORTED", "otlpEndpoint scheme must be http or https."),
                warnings);
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return new TelemetryConfigValidationResult(
                Result<TelemetryExportConfig>.Fail("OTLP_CREDENTIALS_FORBIDDEN", "otlpEndpoint must not contain embedded userinfo credentials."),
                warnings);
        }

        if (isHttp && !IsLoopbackHost(uri.Host))
        {
            warnings.Add($"OTLP endpoint uses plaintext HTTP to non-loopback host '{uri.Host}'; prefer HTTPS outside loopback.");
        }

        if (string.IsNullOrWhiteSpace(config.ServiceName) || !ValidServiceNameRegex().IsMatch(config.ServiceName.Trim()))
        {
            return new TelemetryConfigValidationResult(
                Result<TelemetryExportConfig>.Fail("OTLP_SERVICE_NAME_INVALID", "serviceName must be 1..64 ASCII characters matching [a-zA-Z0-9._-]."),
                warnings);
        }

        if (config.ServiceInstanceId is not null &&
            (string.IsNullOrWhiteSpace(config.ServiceInstanceId) || !ValidServiceNameRegex().IsMatch(config.ServiceInstanceId.Trim())))
        {
            return new TelemetryConfigValidationResult(
                Result<TelemetryExportConfig>.Fail("OTLP_INSTANCE_ID_INVALID", "serviceInstanceId must be 1..64 ASCII characters matching [a-zA-Z0-9._-]."),
                warnings);
        }

        if (double.IsNaN(config.TraceSamplingRatio) || config.TraceSamplingRatio is < 0.0 or > 1.0)
        {
            return new TelemetryConfigValidationResult(
                Result<TelemetryExportConfig>.Fail("OTLP_SAMPLING_INVALID", "traceSamplingRatio must be between 0.0 and 1.0."),
                warnings);
        }

        if (config.MetricExportIntervalSeconds is < 5 or > 300)
        {
            return new TelemetryConfigValidationResult(
                Result<TelemetryExportConfig>.Fail("OTLP_INTERVAL_INVALID", "metricExportIntervalSeconds must be between 5 and 300."),
                warnings);
        }

        if (config.ExportTimeoutSeconds is < 1 or > 5)
        {
            return new TelemetryConfigValidationResult(
                Result<TelemetryExportConfig>.Fail("OTLP_TIMEOUT_INVALID", "exportTimeoutSeconds must be between 1 and 5."),
                warnings);
        }

        if (config.MaxQueueSize is < 128 or > 8192)
        {
            return new TelemetryConfigValidationResult(
                Result<TelemetryExportConfig>.Fail("OTLP_QUEUE_SIZE_INVALID", "maxQueueSize must be between 128 and 8192."),
                warnings);
        }

        var normalized = config with
        {
            OtlpEndpoint = uri.GetLeftPart(UriPartial.Path),
            ServiceName = config.ServiceName.Trim(),
            ServiceInstanceId = config.ServiceInstanceId?.Trim()
        };

        return new TelemetryConfigValidationResult(Result<TelemetryExportConfig>.Ok(normalized), warnings);
    }

    private static bool IsLoopbackHost(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip);
    }

    [GeneratedRegex("\\A[A-Za-z0-9._-]{1,64}\\z")]
    private static partial Regex ValidServiceNameRegex();
}

/// <summary>
/// Defense-in-depth scrubbing helper for diagnostic strings; primary secret protection remains
/// strict structured-field allowlisting and fixed domain error codes.
/// </summary>
public static partial class TelemetryRedaction
{
    public static string ScrubDiagnosticText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        string scrubbed = PemBlockRegex().Replace(text, "[REDACTED_PEM]");
        scrubbed = AuthHeaderRegex().Replace(scrubbed, "$1[REDACTED]");
        scrubbed = QuerySecretRegex().Replace(scrubbed, "$1=[REDACTED]");
        scrubbed = UriUserInfoRegex().Replace(scrubbed, "$1[REDACTED]@");
        return scrubbed.Length <= 256 ? scrubbed : scrubbed[..256];
    }

    [GeneratedRegex("-----BEGIN [A-Z0-9 ]+-----[\\s\\S]*?-----END [A-Z0-9 ]+-----")]
    private static partial Regex PemBlockRegex();

    [GeneratedRegex("(?i)(AUTH\\s+|Authorization\\s*:\\s*(?:Bearer\\s+)?|token\\s*[=:]\\s*\"?)[^\\s\",;]+")]
    private static partial Regex AuthHeaderRegex();

    [GeneratedRegex("(?i)([?&](?:token|key|secret|password|auth|code))=[^&\\s]+")]
    private static partial Regex QuerySecretRegex();

    [GeneratedRegex("(https?://)[^/@\\s]+@")]
    private static partial Regex UriUserInfoRegex();
}
