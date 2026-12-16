using System.Collections.Concurrent;
using System.Security.Principal;
using EtherBus.Core;

namespace EtherBus.Service;

/// <summary>
/// Thread-safe in-memory state store responsible for building versioned immutable
/// <see cref="ServiceSnapshot"/> instances and persisting configuration and favorites.
/// </summary>
internal sealed class ServiceSnapshotStore
{
    private readonly ServiceStateStore _stateStore;
    private readonly ConcurrentDictionary<string, DiscoveredHost> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, AttachedUsbDevice> _attached = new();
    private readonly List<SavedFavorite> _favorites = [];
    private readonly Lock _stateLock = new();
    private ServiceConfig _config = new();
    private string? _portEnumerationError;
    private long _snapshotVersion;
    private ServiceSnapshot? _publishedSnapshot;
    private volatile bool _isPowerSuspended;
    private volatile bool _isStreamActive;

    public ServiceSnapshotStore(ServiceStateStore stateStore)
    {
        _stateStore = stateStore;
        var loaded = _stateStore.Load();
        lock (_stateLock)
        {
            if (loaded.IsSuccess)
            {
                _favorites.AddRange(loaded.Value!.Favorites);
                if (loaded.Value.Config is not null)
                {
                    _config = loaded.Value.Config;
                }
            }
        }
    }

    public int AttachedPortCount
    {
        get
        {
            lock (_stateLock)
            {
                return _attached.Count;
            }
        }
    }

    public void SetPowerSuspended(bool suspended) => _isPowerSuspended = suspended;

    public void SetStreamActive(bool active) => _isStreamActive = active;

    public static (string Account, bool IsElevated) ResolveServiceIdentity()
    {
        if (OperatingSystem.IsWindows())
        {
            using var id = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(id);
            return (id.Name, principal.IsInRole(WindowsBuiltInRole.Administrator));
        }

        string user = Environment.UserName;
        return (user, string.Equals(user, "root", StringComparison.Ordinal));
    }

    public ServiceSnapshot BuildSnapshot()
    {
        lock (_stateLock)
        {
            var (account, _) = ResolveServiceIdentity();
            var snapshot = new ServiceSnapshot(
                Version: _snapshotVersion,
                ServicePid: Environment.ProcessId,
                ServiceAccount: account,
                IsStreamActive: _isStreamActive,
                IsPowerSuspended: _isPowerSuspended,
                AttachedDevices: [.. _attached.Values.OrderBy(d => d.Port)],
                DiscoveredHosts: [.. _hosts.Values.OrderBy(h => h.ServerIp, StringComparer.OrdinalIgnoreCase)],
                Favorites: [.. _favorites],
                CapturedAtUtc: DateTimeOffset.UtcNow,
                Config: _config,
                PortEnumerationError: _portEnumerationError);
            if (_publishedSnapshot is null || !SnapshotContent.Equal(_publishedSnapshot, snapshot))
            {
                _snapshotVersion++;
            }

            return _publishedSnapshot = snapshot with { Version = _snapshotVersion };
        }
    }

    public void UpdateAttachedPorts(IReadOnlyList<AttachedUsbDevice> livePorts)
    {
        lock (_stateLock)
        {
            var observed = livePorts.Select(port =>
                _attached.TryGetValue(port.Port, out var previous) &&
                previous with { AttachedAtUtc = default } == port with { AttachedAtUtc = default }
                    ? port with { AttachedAtUtc = previous.AttachedAtUtc }
                    : port).ToArray();
            _attached.Clear();
            foreach (var port in observed)
            {
                _attached[port.Port] = port;
            }

            _portEnumerationError = null;
        }
    }

    public void RecordPortEnumerationFailure(string errorMessage)
    {
        lock (_stateLock)
        {
            _portEnumerationError = errorMessage;
        }
    }

    public void RemoveAttachedPort(int port)
    {
        lock (_stateLock)
        {
            _attached.Remove(port);
        }
    }

    public IReadOnlyList<int> GetAttachedPortNumbers()
    {
        lock (_stateLock)
        {
            return [.. _attached.Keys];
        }
    }

    public void RecordDiscoveredHost(DiscoveredHost host) => _hosts[host.ServerIp] = host;

    public bool RemoveDiscoveredHost(string serverIp) => _hosts.TryRemove(serverIp, out _);

    public void ReplaceDiscoveredHosts(IEnumerable<DiscoveredHost> hosts)
    {
        var updated = new Dictionary<string, DiscoveredHost>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in hosts)
        {
            updated[host.ServerIp] = host;
        }

        foreach (string existingKey in _hosts.Keys)
        {
            if (!updated.ContainsKey(existingKey))
            {
                _hosts.TryRemove(existingKey, out _);
            }
        }
        foreach (var kv in updated)
        {
            _hosts[kv.Key] = kv.Value;
        }
    }

    public Result<bool> SyncHostPolicies(DiscoveredHost host)
    {
        _hosts[host.ServerIp] = host;
        lock (_stateLock)
        {
            var syncedFavs = new List<SavedFavorite>(_favorites.Count);
            bool policySynced = false;
            foreach (var favorite in _favorites)
            {
                if (!string.Equals(favorite.ServerIp, host.ServerIp, StringComparison.OrdinalIgnoreCase))
                {
                    syncedFavs.Add(favorite);
                    continue;
                }

                var match = host.Devices.FirstOrDefault(d =>
                    !string.IsNullOrEmpty(favorite.HardwareId) &&
                    string.Equals(d.HardwareId, favorite.HardwareId, StringComparison.OrdinalIgnoreCase));
                if (match?.HostPolicy is FavoriteAttachPolicy hostPolicy && hostPolicy != favorite.Policy)
                {
                    syncedFavs.Add(favorite with { Policy = hostPolicy, BusId = match.BusId });
                    policySynced = true;
                }
                else
                {
                    syncedFavs.Add(favorite);
                }
            }

            if (!policySynced)
            {
                return Result<bool>.Ok(false);
            }

            var update = _stateStore.Update(state => state with { Favorites = syncedFavs });
            if (!update.IsSuccess)
            {
                return Result<bool>.Fail(update.ErrorCode, update.ErrorMessage);
            }

            _favorites.Clear();
            _favorites.AddRange(syncedFavs);
            return Result<bool>.Ok(true);
        }
    }

    public Result<SavedFavorite> SaveFavorite(SavedFavorite fav)
    {
        lock (_stateLock)
        {
            var updated = _favorites.Where(f =>
                !string.Equals(f.ServerIp, fav.ServerIp, StringComparison.OrdinalIgnoreCase) ||
                !((!string.IsNullOrEmpty(fav.HardwareId) && string.Equals(f.HardwareId, fav.HardwareId, StringComparison.OrdinalIgnoreCase)) ||
                  string.Equals(f.BusId, fav.BusId, StringComparison.OrdinalIgnoreCase)))
                .Append(fav)
                .ToArray();
            var update = _stateStore.Update(state => state with { Favorites = updated });
            if (!update.IsSuccess)
            {
                return Result<SavedFavorite>.Fail(update.ErrorCode, update.ErrorMessage);
            }

            _favorites.Clear();
            _favorites.AddRange(updated);
            return Result<SavedFavorite>.Ok(fav);
        }
    }

    public Result<bool> RemoveFavorite(RemoveFavoritePayload payload)
    {
        lock (_stateLock)
        {
            var updated = _favorites.Where(f =>
                !string.Equals(f.ServerIp, payload.ServerIp, StringComparison.OrdinalIgnoreCase) ||
                !((!string.IsNullOrEmpty(payload.HardwareId) && string.Equals(f.HardwareId, payload.HardwareId, StringComparison.OrdinalIgnoreCase)) ||
                  string.Equals(f.BusId, payload.BusId, StringComparison.OrdinalIgnoreCase)))
                .ToArray();
            var update = _stateStore.Update(state => state with { Favorites = updated });
            if (!update.IsSuccess)
            {
                return Result<bool>.Fail(update.ErrorCode, update.ErrorMessage);
            }

            _favorites.Clear();
            _favorites.AddRange(updated);
            return Result<bool>.Ok(true);
        }
    }

    public ServiceConfig GetConfig()
    {
        lock (_stateLock)
        {
            return _config;
        }
    }

    public Result<ServiceConfig> UpdateConfig(ServiceConfig next)
    {
        lock (_stateLock)
        {
            var update = _stateStore.Update(state => state with
            {
                Favorites = [.. _favorites],
                Config = next with { GamepadSlots = state.Config?.GamepadSlots ?? _config.GamepadSlots }
            });
            if (!update.IsSuccess)
            {
                return Result<ServiceConfig>.Fail(update.ErrorCode, update.ErrorMessage);
            }

            _config = update.Value!.Config!;
            return Result<ServiceConfig>.Ok(_config);
        }
    }

    public void SetCommittedGamepadSlots(IReadOnlyList<GamepadSlotConfig> committedSlots)
    {
        lock (_stateLock)
        {
            _config = _config with { GamepadSlots = committedSlots };
        }
    }
}
