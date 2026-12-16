using System.Text.Json;
using EtherBus.Core;

namespace EtherBus.Service.Hub;

/// <summary>
/// Loads administrator-authored read-only `/etc/etherbus/hub.json` configuration.
/// An absent configuration file cleanly resolves to `NodeRole.Client` with zero errors;
/// a present but malformed or invalid file fails closed.
/// </summary>
public sealed class HubConfigurationLoader(ILogger<HubConfigurationLoader> logger, string? configPath = null)
{
    public const string DefaultLinuxConfigPath = "/etc/etherbus/hub.json";
    public const int MaxConfigBytes = 256 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private readonly ILogger<HubConfigurationLoader> _logger = logger;
    public string ConfigPath { get; } = string.IsNullOrWhiteSpace(configPath) ? ResolveDefaultPath() : configPath;

    public static string ResolveDefaultPath()
    {
        string? envOverride = Environment.GetEnvironmentVariable("ETHERBUS_HUB_CONFIG");
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            return envOverride;
        }

        return OperatingSystem.IsLinux()
            ? DefaultLinuxConfigPath
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "EtherBus", "hub.json");
    }

    public Result<HubConfiguration> Load() => LoadFromFile(ConfigPath, _logger);

    public static Result<HubConfiguration> LoadFromFile(string path, ILogger? logger = null)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                logger?.LogDebug("Hub configuration file '{Path}' is absent; activating default Client role.", path);
                return Result<HubConfiguration>.Ok(HubConfiguration.DefaultClient);
            }

            if (info.Attributes.HasFlag(FileAttributes.Directory) || info.Attributes.HasFlag(FileAttributes.Device))
            {
                return Result<HubConfiguration>.Fail("HUB_CONFIG_NOT_REGULAR_FILE", $"Hub configuration '{path}' must be a regular file.");
            }

            if (info.Length > MaxConfigBytes)
            {
                return Result<HubConfiguration>.Fail("HUB_CONFIG_TOO_LARGE", $"Hub configuration '{path}' exceeds {MaxConfigBytes} bytes.");
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 4096, FileOptions.SequentialScan);
            if (!stream.CanSeek)
            {
                return Result<HubConfiguration>.Fail("HUB_CONFIG_NOT_REGULAR_FILE", $"Hub configuration '{path}' must be a seekable regular file (FIFOs and pipes are rejected).");
            }

            byte[] buffer = new byte[MaxConfigBytes + 1];
            int total = 0;
            while (total < buffer.Length)
            {
                int read = stream.Read(buffer, total, buffer.Length - total);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }
            if (total > MaxConfigBytes)
            {
                return Result<HubConfiguration>.Fail("HUB_CONFIG_TOO_LARGE", $"Hub configuration '{path}' exceeds {MaxConfigBytes} bytes.");
            }

            string json = System.Text.Encoding.UTF8.GetString(buffer, 0, total);
            var parsed = JsonSerializer.Deserialize<HubConfiguration>(json, JsonOptions);
            var validated = HubConfigValidator.Validate(parsed);
            if (!validated.IsSuccess)
            {
                logger?.LogError("Hub configuration '{Path}' failed validation ({Code}): {Message}",
                    path, validated.ErrorCode, validated.ErrorMessage);
                return validated;
            }

            logger?.LogInformation("Loaded validated hub configuration from '{Path}' (Role={Role}, Rules={RuleCount}, BindAddresses={BindCount}).",
                path,
                validated.Value!.Role,
                validated.Value.AllowlistRules?.Count ?? 0,
                validated.Value.BindAddresses?.Count ?? 0);
            return validated;
        }
        catch (FileNotFoundException)
        {
            logger?.LogDebug("Hub configuration file '{Path}' is absent; activating default Client role.", path);
            return Result<HubConfiguration>.Ok(HubConfiguration.DefaultClient);
        }
        catch (DirectoryNotFoundException)
        {
            logger?.LogDebug("Hub configuration directory for '{Path}' is absent; activating default Client role.", path);
            return Result<HubConfiguration>.Ok(HubConfiguration.DefaultClient);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger?.LogError(ex, "Failed to read or parse hub configuration '{Path}'.", path);
            return Result<HubConfiguration>.Fail("HUB_CONFIG_READ_ERROR", $"Could not read or parse '{path}': {ex.Message}");
        }
    }
}
