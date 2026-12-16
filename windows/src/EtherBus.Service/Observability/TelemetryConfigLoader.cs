using System.Text.Json;
using System.Text.Json.Serialization;
using EtherBus.Core;

namespace EtherBus.Service.Observability;

/// <summary>
/// Loads and validates administrator-owned telemetry.json with zero references to OpenTelemetry.*
/// assemblies so default zero-egress installations never load the OTel SDK into memory.
/// </summary>
public static class TelemetryConfigLoader
{
    private const int MaxConfigBytes = 64 * 1024;

    private static readonly JsonSerializerOptions ConfigJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string GetDefaultConfigPath()
    {
        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "EtherBus",
                "telemetry.json");
        }

        return "/etc/etherbus/telemetry.json";
    }

    public static TelemetryConfigValidationResult LoadValidatedConfig(string? configPath = null, bool isEphemeral = false)
    {
        // Ephemeral non-elevated desktop sidecar runs never enable external OTLP export by default.
        if (isEphemeral && string.IsNullOrEmpty(configPath))
        {
            return new TelemetryConfigValidationResult(
                Result<TelemetryExportConfig>.Ok(new TelemetryExportConfig(Enabled: false)),
                []);
        }

        string path = string.IsNullOrWhiteSpace(configPath) ? GetDefaultConfigPath() : configPath;
        if (!File.Exists(path))
        {
            return new TelemetryConfigValidationResult(
                Result<TelemetryExportConfig>.Ok(new TelemetryExportConfig(Enabled: false)),
                []);
        }

        try
        {
            var info = new FileInfo(path);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null)
            {
                return new TelemetryConfigValidationResult(
                    Result<TelemetryExportConfig>.Fail("TELEMETRY_CONFIG_SYMLINK", "telemetry.json must be a regular file, not a symlink."),
                    []);
            }

            if (info.Attributes.HasFlag(FileAttributes.Directory) || info.Attributes.HasFlag(FileAttributes.Device))
            {
                return new TelemetryConfigValidationResult(
                    Result<TelemetryExportConfig>.Fail("TELEMETRY_CONFIG_NOT_REGULAR_FILE", "telemetry.json must be a regular file."),
                    []);
            }

            if (OperatingSystem.IsLinux())
            {
                var mode = File.GetUnixFileMode(path);
                if (mode.HasFlag(UnixFileMode.OtherWrite) || mode.HasFlag(UnixFileMode.GroupWrite))
                {
                    return new TelemetryConfigValidationResult(
                        Result<TelemetryExportConfig>.Fail("TELEMETRY_CONFIG_PERMISSIONS", "telemetry.json must not be group- or world-writable."),
                        []);
                }
            }

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 4096, FileOptions.SequentialScan);
            if (!fs.CanSeek)
            {
                return new TelemetryConfigValidationResult(
                    Result<TelemetryExportConfig>.Fail("TELEMETRY_CONFIG_NOT_REGULAR_FILE", "telemetry.json must be a seekable regular file (FIFOs and pipes are rejected)."),
                    []);
            }

            byte[] buffer = new byte[MaxConfigBytes + 1];
            int total = 0;
            while (total < buffer.Length)
            {
                int read = fs.Read(buffer, total, buffer.Length - total);
                if (read <= 0)
                {
                    break;
                }
                total += read;
            }

            if (total > MaxConfigBytes)
            {
                return new TelemetryConfigValidationResult(
                    Result<TelemetryExportConfig>.Fail("TELEMETRY_CONFIG_TOO_LARGE", $"telemetry.json exceeds {MaxConfigBytes} byte cap."),
                    []);
            }

            var parsed = JsonSerializer.Deserialize<TelemetryExportConfig>(buffer.AsSpan(0, total), ConfigJsonOptions);
            return TelemetryConfigValidator.ValidateExportConfig(parsed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new TelemetryConfigValidationResult(
                Result<TelemetryExportConfig>.Fail("TELEMETRY_CONFIG_READ_ERROR", $"Failed to load telemetry.json: {ex.Message}"),
                []);
        }
    }
}
