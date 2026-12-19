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
                    var sanitizedNicknames = HostNicknamePolicy.SanitizePersistedMap(loaded.Value.Config.HostNicknames);
                    _config = loaded.Value.Config with
                    {
                        HostNicknames = sanitizedNicknames.Count > 0 ? sanitizedNicknames : null
                    };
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
                Config = next with
                {
                    GamepadSlots = state.Config?.GamepadSlots ?? _config.GamepadSlots,
                    HostNicknames = state.Config?.HostNicknames ?? _config.HostNicknames
                }
            });
            if (!update.IsSuccess)
            {
                return Result<ServiceConfig>.Fail(update.ErrorCode, update.ErrorMessage);
            }

            _config = update.Value!.Config!;
            return Result<ServiceConfig>.Ok(_config);
        }
    }

    public Result<ServiceConfig> SetHostNickname(string fingerprint, string? rawNickname)
    {
        lock (_stateLock)
        {
            var applied = HostNicknamePolicy.ApplyNickname(_config.HostNicknames, fingerprint, rawNickname);
            if (!applied.IsSuccess)
            {
                return Result<ServiceConfig>.Fail(applied.ErrorCode, applied.ErrorMessage);
            }

            IReadOnlyDictionary<string, string>? nextMap = applied.Value!.Count > 0 ? applied.Value : null;
            var update = _stateStore.Update(state => state with
            {
                Favorites = [.. _favorites],
                Config = (state.Config ?? _config) with { HostNicknames = nextMap }
            });
            if (!update.IsSuccess)
            {
                return Result<ServiceConfig>.Fail(update.ErrorCode, update.ErrorMessage);
            }

            _config = update.Value!.Config!;
            return Result<ServiceConfig>.Ok(_config);
        }
    }

    public void RemoveHostNickname(string? fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint))
        {
            return;
        }

        lock (_stateLock)
        {
            if (_config.HostNicknames is null || _config.HostNicknames.Count == 0)
            {
                return;
            }

            var next = HostNicknamePolicy.RemoveFingerprint(_config.HostNicknames, fingerprint);
            if (HostNicknamePolicy.AreEqual(next, _config.HostNicknames))
            {
                return;
            }

            IReadOnlyDictionary<string, string>? nextMap = next.Count > 0 ? next : null;
            var update = _stateStore.Update(state => state with
            {
                Favorites = [.. _favorites],
                Config = (state.Config ?? _config) with { HostNicknames = nextMap }
            });
            if (update.IsSuccess)
            {
                _config = update.Value!.Config!;
            }
        }
    }

    internal sealed record HostMigrationStateSummary(
        IReadOnlyList<GamepadSlotConfig> UpdatedSlots,
        int UpdatedFavorites,
        int UpdatedGamepadSlots,
        bool UpdatedDefaultHost,
        int ActiveAttachmentsOnOldHost,
        IReadOnlyList<SavedFavorite> PreviousFavorites,
        ServiceConfig PreviousConfig);

    public Result<bool> RestoreAfterMigrationFailure(IReadOnlyList<SavedFavorite> previousFavorites, ServiceConfig previousConfig)
    {
        lock (_stateLock)
        {
            var restore = _stateStore.Update(state => state with
            {
                Favorites = [.. previousFavorites],
                Config = previousConfig
            });
            if (!restore.IsSuccess)
            {
                return Result<bool>.Fail(restore.ErrorCode, restore.ErrorMessage);
            }

            _favorites.Clear();
            _favorites.AddRange(previousFavorites);
            _config = previousConfig;
            return Result<bool>.Ok(true);
        }
    }

    public Result<HostMigrationStateSummary> MigrateHostState(string oldHost, string newHost)
    {
        var oldRes = HostNicknamePolicy.CanonicalizeHostAddress(oldHost);
        if (!oldRes.IsSuccess)
        {
            return Result<HostMigrationStateSummary>.Fail(oldRes.ErrorCode, oldRes.ErrorMessage);
        }

        var newRes = HostNicknamePolicy.CanonicalizeHostAddress(newHost);
        if (!newRes.IsSuccess)
        {
            return Result<HostMigrationStateSummary>.Fail(newRes.ErrorCode, newRes.ErrorMessage);
        }

        string oldCanon = oldRes.Value!;
        string newCanon = newRes.Value!;

        static bool HostMatches(string? candidate, string target)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return false;
            }

            string canon = HostNicknamePolicy.CanonicalizeHostAddress(candidate) is { IsSuccess: true } c
                ? c.Value!
                : candidate.Trim();
            return string.Equals(canon, target, StringComparison.OrdinalIgnoreCase);
        }

        lock (_stateLock)
        {
            SavedFavorite[] previousFavorites = [.. _favorites];
            ServiceConfig previousConfig = _config;

            int updatedFavorites = 0;
            var destinationFavorites = new List<SavedFavorite>(_favorites.Count);
            var existingOnDest = _favorites.Where(f => HostMatches(f.ServerIp, newCanon)).ToList();

            foreach (var fav in _favorites)
            {
                if (!HostMatches(fav.ServerIp, oldCanon))
                {
                    destinationFavorites.Add(fav);
                    continue;
                }

                bool duplicateOnDest = existingOnDest.Any(d =>
                    (!string.IsNullOrEmpty(fav.HardwareId) && string.Equals(d.HardwareId, fav.HardwareId, StringComparison.OrdinalIgnoreCase)) ||
                    string.Equals(d.BusId, fav.BusId, StringComparison.OrdinalIgnoreCase));
                updatedFavorites++;
                if (!duplicateOnDest)
                {
                    destinationFavorites.Add(fav with { ServerIp = newCanon });
                }
            }

            bool updatedDefault = HostMatches(_config.DefaultHostIp, oldCanon);
            string nextDefault = updatedDefault ? newCanon : _config.DefaultHostIp;

            int updatedSlotsCount = 0;
            var currentSlots = _config.GamepadSlots ?? [];
            var nextSlots = new List<GamepadSlotConfig>(currentSlots.Count);
            foreach (var slot in currentSlots)
            {
                if (HostMatches(slot.BoundHostIp, oldCanon))
                {
                    nextSlots.Add(slot with { BoundHostIp = newCanon });
                    updatedSlotsCount++;
                }
                else
                {
                    nextSlots.Add(slot);
                }
            }

            var update = _stateStore.Update(state => state with
            {
                Favorites = destinationFavorites,
                Config = (state.Config ?? _config) with
                {
                    DefaultHostIp = nextDefault,
                    GamepadSlots = nextSlots.Count > 0 ? nextSlots : state.Config?.GamepadSlots
                }
            });
            if (!update.IsSuccess)
            {
                return Result<HostMigrationStateSummary>.Fail(update.ErrorCode, update.ErrorMessage);
            }

            _favorites.Clear();
            _favorites.AddRange(destinationFavorites);
            _config = update.Value!.Config!;

            int activeOnOld = _attached.Values.Count(a => HostMatches(a.ServerIp, oldCanon));
            foreach (string key in _hosts.Keys)
            {
                if (HostMatches(key, oldCanon))
                {
                    _hosts.TryRemove(key, out _);
                }
            }

            return Result<HostMigrationStateSummary>.Ok(new HostMigrationStateSummary(
                UpdatedSlots: nextSlots,
                UpdatedFavorites: updatedFavorites,
                UpdatedGamepadSlots: updatedSlotsCount,
                UpdatedDefaultHost: updatedDefault,
                ActiveAttachmentsOnOldHost: activeOnOld,
                PreviousFavorites: previousFavorites,
                PreviousConfig: previousConfig));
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
