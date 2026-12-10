using System.Text.Json;
using EtherBus.Core;
using Microsoft.Extensions.Logging;

namespace EtherBus.Service;

public sealed record PersistedServiceState(
    IReadOnlyList<SavedFavorite> Favorites,
    ServiceConfig? Config = null);

/// <summary>
/// Atomic JSON state persistence for EtherBus.Service.
/// Stores in %ProgramData%\EtherBus\state.json (Windows) or /etc/etherbus/state.json (Linux root)
/// / $XDG_CONFIG_HOME/etherbus/state.json (Linux non-root / ephemeral).
/// </summary>
public sealed class ServiceStateStore
{
    private readonly ILogger<ServiceStateStore> _logger;
    private readonly string _statePath;
    private readonly object _ioLock = new();

    public ServiceStateStore(ILogger<ServiceStateStore> logger, string? explicitPath = null)
    {
        _logger = logger;
        _statePath = explicitPath ?? ResolveDefaultStatePath();
    }

    public string StatePath => _statePath;

    public static string ResolveDefaultStatePath()
    {
        if (OperatingSystem.IsWindows())
        {
            var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            return Path.Combine(programData, "EtherBus", "state.json");
        }

        if (string.Equals(Environment.UserName, "root", StringComparison.Ordinal))
            return "/etc/etherbus/state.json";

        var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var baseDir = !string.IsNullOrWhiteSpace(xdg)
            ? xdg
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(baseDir, "etherbus", "state.json");
    }

    public PersistedServiceState Load()
    {
        lock (_ioLock)
        {
            try
            {
                if (!File.Exists(_statePath))
                    return new PersistedServiceState(Array.Empty<SavedFavorite>());

                var json = File.ReadAllText(_statePath);
                var parsed = JsonSerializer.Deserialize<PersistedServiceState>(json, IpcFraming.JsonOptions);
                return parsed ?? new PersistedServiceState(Array.Empty<SavedFavorite>());
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to load state from {Path}; starting with empty favorites.", _statePath);
                return new PersistedServiceState(Array.Empty<SavedFavorite>());
            }
        }
    }

    public Result<string> Save(PersistedServiceState state)
    {
        lock (_ioLock)
        {
            try
            {
                var dir = Path.GetDirectoryName(_statePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                var tmpPath = _statePath + ".tmp";
                var json = JsonSerializer.Serialize(state, new JsonSerializerOptions(IpcFraming.JsonOptions) { WriteIndented = true });
                File.WriteAllText(tmpPath, json);
                File.Move(tmpPath, _statePath, overwrite: true);
                return Result<string>.Ok(_statePath);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to persist state to {Path}", _statePath);
                return Result<string>.Fail("STATE_SAVE_ERROR", ex.Message);
            }
        }
    }
}
