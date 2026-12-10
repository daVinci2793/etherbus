using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using EtherBus.Core;

namespace EtherBus.Service;

/// <summary>
/// Manages service state snapshots and serves length-prefixed JSON commands over
/// Windows Named Pipes or Linux Unix Domain Sockets.
/// </summary>
public sealed class NamedPipeIpcServer
{
    private const int MaxConcurrentClients = 8;

    private readonly ILogger<NamedPipeIpcServer> _logger;
    private readonly UsbIpBackend _backend;
    private readonly ServiceStateStore _stateStore;
    private readonly LanHostDiscovery _lanDiscovery;
    private readonly DriverHealthChecker _driverChecker;
    private readonly Gamepads.GamepadSlotWorker _gamepadWorker;
    private readonly DateTimeOffset _startedAtUtc = DateTimeOffset.UtcNow;
    private readonly ConcurrentDictionary<string, DiscoveredHost> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<int, AttachedUsbDevice> _attached = new();
    private readonly List<SavedFavorite> _favorites = [];
    private ServiceConfig _config = new();
    private readonly object _stateLock = new();
    private long _snapshotVersion = 1;
    private volatile bool _isPowerSuspended;
    private volatile bool _isStreamActive;

    public NamedPipeIpcServer(
        ILogger<NamedPipeIpcServer> logger,
        UsbIpBackend backend,
        ServiceStateStore stateStore,
        LanHostDiscovery lanDiscovery,
        DriverHealthChecker driverChecker,
        Gamepads.GamepadSlotWorker gamepadWorker)
    {
        _logger = logger;
        _backend = backend;
        _stateStore = stateStore;
        _lanDiscovery = lanDiscovery;
        _driverChecker = driverChecker;
        _gamepadWorker = gamepadWorker;

        var loaded = _stateStore.Load();
        lock (_stateLock)
        {
            _favorites.AddRange(loaded.Favorites);
            if (loaded.Config is not null)
                _config = loaded.Config;
        }
    }

    public void SetPowerSuspended(bool suspended)
    {
        _isPowerSuspended = suspended;
        Interlocked.Increment(ref _snapshotVersion);
    }

    public void SetStreamActive(bool active)
    {
        _isStreamActive = active;
        Interlocked.Increment(ref _snapshotVersion);
    }

    private static (string Account, bool IsElevated) ResolveServiceIdentity()
    {
        if (OperatingSystem.IsWindows())
        {
            using var id = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(id);
            return (id.Name, principal.IsInRole(WindowsBuiltInRole.Administrator));
        }

        var user = Environment.UserName;
        return (user, string.Equals(user, "root", StringComparison.Ordinal));
    }

    public ServiceSnapshot BuildSnapshot()
    {
        List<SavedFavorite> favCopy;
        ServiceConfig cfgCopy;
        lock (_stateLock)
        {
            favCopy = [.. _favorites];
            cfgCopy = _config;
        }
        var (account, _) = ResolveServiceIdentity();

        return new ServiceSnapshot(
            Version: Interlocked.Read(ref _snapshotVersion),
            ServicePid: Environment.ProcessId,
            ServiceAccount: account,
            IsStreamActive: _isStreamActive,
            IsPowerSuspended: _isPowerSuspended,
            AttachedDevices: _attached.Values.OrderBy(d => d.Port).ToList(),
            DiscoveredHosts: _hosts.Values.OrderBy(h => h.ServerIp, StringComparer.OrdinalIgnoreCase).ToList(),
            Favorites: favCopy,
            CapturedAtUtc: DateTimeOffset.UtcNow,
            Config: cfgCopy);
    }

    public Task RunAsync(CancellationToken stoppingToken) =>
        OperatingSystem.IsWindows()
            ? RunWindowsNamedPipeAsync(stoppingToken)
            : RunUnixDomainSocketAsync(stoppingToken);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private async Task RunWindowsNamedPipeAsync(CancellationToken stoppingToken)
    {
        var activeClientTasks = new List<Task>();
        var firstInstance = true;

        _logger.LogInformation("Starting Named Pipe IPC server on \\\\.\\pipe\\{PipeName}", IpcConstants.PipeName);

        while (!stoppingToken.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = PipeSecurityFactory.CreateServerStream(IpcConstants.PipeName, MaxConcurrentClients, firstInstance);
                firstInstance = false;

                await server.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false);
                var connectedStream = server;
                server = null;

                var clientTask = HandleStreamClientAsync(connectedStream, () => connectedStream.IsConnected, stoppingToken);
                activeClientTasks.Add(clientTask);
                activeClientTasks.RemoveAll(t => t.IsCompleted);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                server?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                server?.Dispose();
                _logger.LogError(ex, "Named Pipe accept loop error; backing off briefly.");
                await Task.Delay(TimeSpan.FromMilliseconds(500), stoppingToken).ConfigureAwait(false);
            }
        }

        if (activeClientTasks.Count > 0)
            await Task.WhenAll(activeClientTasks).ConfigureAwait(false);
    }

    private async Task RunUnixDomainSocketAsync(CancellationToken stoppingToken)
    {
        var runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        var socketPath = string.Equals(Environment.UserName, "root", StringComparison.Ordinal)
            ? "/run/etherbus/control.sock"
            : Path.Combine(string.IsNullOrWhiteSpace(runtimeDir) ? "/tmp" : runtimeDir, "etherbus.sock");

        var dir = Path.GetDirectoryName(socketPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (File.Exists(socketPath)) File.Delete(socketPath);

        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(socketPath));
        listener.Listen(MaxConcurrentClients);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(socketPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite);
        }

        _logger.LogInformation("Starting Unix Domain Socket IPC server on {SocketPath}", socketPath);
        var activeClientTasks = new List<Task>();

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var clientSocket = await listener.AcceptAsync(stoppingToken).ConfigureAwait(false);
                var stream = new NetworkStream(clientSocket, ownsSocket: true);
                var task = HandleStreamClientAsync(stream, () => clientSocket.Connected, stoppingToken);
                activeClientTasks.Add(task);
                activeClientTasks.RemoveAll(t => t.IsCompleted);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Clean shutdown
        }
        finally
        {
            if (activeClientTasks.Count > 0)
                await Task.WhenAll(activeClientTasks).ConfigureAwait(false);
            if (File.Exists(socketPath))
                File.Delete(socketPath);
        }
    }

    private async Task HandleStreamClientAsync(Stream stream, Func<bool> isConnected, CancellationToken ct)
    {
        await using (stream.ConfigureAwait(false))
        {
            while (isConnected() && !ct.IsCancellationRequested)
            {
                var readRes = await IpcFraming.ReadFrameAsync<IpcRequest>(stream, ct).ConfigureAwait(false);
                if (!readRes.IsSuccess)
                {
                    if (readRes.ErrorCode != "EOF")
                        _logger.LogWarning("Closing IPC client due to framing error {Code}: {Msg}", readRes.ErrorCode, readRes.ErrorMessage);
                    break;
                }

                var request = readRes.Value!;
                var response = await DispatchAsync(request, ct).ConfigureAwait(false);
                await IpcFraming.WriteFrameAsync(stream, response, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<IpcResponse> DispatchAsync(IpcRequest req, CancellationToken ct)
    {
        if (req.ProtocolVersion != IpcConstants.ProtocolVersion)
        {
            return new IpcResponse(req.RequestId, false, "PROTOCOL_MISMATCH",
                $"Unsupported protocol version {req.ProtocolVersion}; expected {IpcConstants.ProtocolVersion}.");
        }

        try
        {
            switch (req.Command)
            {
                case IpcCommands.GetHealth:
                {
                    var (account, isElevated) = ResolveServiceIdentity();
                    bool isWinSvc = OperatingSystem.IsWindows() &&
                        Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService();
                    var asmVer = System.Reflection.CustomAttributeExtensions
                        .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(NamedPipeIpcServer).Assembly)
                        ?.InformationalVersion?.Split('+')[0] ?? "0.0.0";
                    var health = new ServiceHealth(
                        Pid: Environment.ProcessId,
                        ServiceAccount: account,
                        Version: asmVer,
                        IsElevated: isElevated,
                        AttachedPortCount: _attached.Count,
                        StartedAtUtc: _startedAtUtc,
                        IsWindowsService: isWinSvc);
                    return Ok(req.RequestId, health);
                }

                case IpcCommands.GetSnapshot:
                {
                    var livePorts = await _backend.ListAttachedPortsAsync(ct).ConfigureAwait(false);
                    _attached.Clear();
                    foreach (var p in livePorts) _attached[p.Port] = p;
                    return Ok(req.RequestId, BuildSnapshot());
                }

                case IpcCommands.QueryHost:
                {
                    var payload = Deserialize<QueryHostPayload>(req.PayloadJson);
                    if (payload is null)
                        return Fail(req.RequestId, "BAD_PAYLOAD", "QueryHost payload is required.");

                    var hostRes = await _backend.QueryHostAsync(payload.ServerIp, ct).ConfigureAwait(false);
                    if (!hostRes.IsSuccess)
                        return Fail(req.RequestId, hostRes.ErrorCode, hostRes.ErrorMessage);

                    _hosts[hostRes.Value!.ServerIp] = hostRes.Value!;
                    // Server-Authoritative Policy Sync: align saved favorites with host-reported policy
                    bool policySynced = false;
                    List<SavedFavorite>? syncedFavs = null;
                    ServiceConfig syncedCfg;
                    lock (_stateLock)
                    {
                        for (int i = 0; i < _favorites.Count; i++)
                        {
                            var f = _favorites[i];
                            if (!string.Equals(f.ServerIp, hostRes.Value!.ServerIp, StringComparison.OrdinalIgnoreCase)) continue;
                            var match = hostRes.Value!.Devices.FirstOrDefault(d =>
                                !string.IsNullOrEmpty(f.HardwareId) &&
                                string.Equals(d.HardwareId, f.HardwareId, StringComparison.OrdinalIgnoreCase));
                            if (match?.HostPolicy is FavoriteAttachPolicy hp && hp != f.Policy)
                            {
                                _favorites[i] = f with { Policy = hp, BusId = match.BusId };
                                policySynced = true;
                            }
                        }
                        syncedCfg = _config;
                        if (policySynced) syncedFavs = [.. _favorites];
                    }
                    if (policySynced && syncedFavs is not null)
                        _stateStore.Save(new PersistedServiceState(syncedFavs, syncedCfg));
                    Interlocked.Increment(ref _snapshotVersion);
                    return Ok(req.RequestId, hostRes.Value!);
                }

                case IpcCommands.AttachDevice:
                {
                    var payload = Deserialize<AttachDevicePayload>(req.PayloadJson);
                    if (payload is null)
                        return Fail(req.RequestId, "BAD_PAYLOAD", "AttachDevice payload is required.");

                    var attachRes = await _backend.AttachDeviceAsync(payload.ServerIp, payload.BusId, ct).ConfigureAwait(false);
                    if (!attachRes.IsSuccess)
                        return Fail(req.RequestId, attachRes.ErrorCode, attachRes.ErrorMessage);

                    Interlocked.Increment(ref _snapshotVersion);
                    return Ok(req.RequestId, new { output = attachRes.Value });
                }

                case IpcCommands.DetachPort:
                {
                    var payload = Deserialize<DetachPortPayload>(req.PayloadJson);
                    if (payload is null)
                        return Fail(req.RequestId, "BAD_PAYLOAD", "DetachPort payload is required.");

                    var detachRes = await _backend.DetachPortAsync(payload.Port, ct).ConfigureAwait(false);
                    if (!detachRes.IsSuccess)
                        return Fail(req.RequestId, detachRes.ErrorCode, detachRes.ErrorMessage);

                    _attached.TryRemove(payload.Port, out _);
                    Interlocked.Increment(ref _snapshotVersion);
                    return Ok(req.RequestId, new { detachedPort = payload.Port });
                }

                case IpcCommands.DetachAll:
                {
                    var ports = _attached.Keys.ToList();
                    foreach (var port in ports)
                    {
                        await _backend.DetachPortAsync(port, ct).ConfigureAwait(false);
                        _attached.TryRemove(port, out _);
                    }
                    Interlocked.Increment(ref _snapshotVersion);
                    return Ok(req.RequestId, new { detachedCount = ports.Count });
                }

                case IpcCommands.SaveFavorite:
                {
                    var fav = Deserialize<SavedFavorite>(req.PayloadJson);
                    if (fav is null)
                        return Fail(req.RequestId, "BAD_PAYLOAD", "SavedFavorite payload is required.");

                    var hostRes = DeviceLifecycleEngine.ValidateHostAddress(fav.ServerIp);
                    if (!hostRes.IsSuccess) return Fail(req.RequestId, hostRes.ErrorCode, hostRes.ErrorMessage);
                    var busRes = DeviceLifecycleEngine.ValidateBusId(fav.BusId);
                    if (!busRes.IsSuccess) return Fail(req.RequestId, busRes.ErrorCode, busRes.ErrorMessage);

                    List<SavedFavorite> snapshot;
                    ServiceConfig cfg;
                    lock (_stateLock)
                    {
                        _favorites.RemoveAll(f =>
                            string.Equals(f.ServerIp, fav.ServerIp, StringComparison.OrdinalIgnoreCase) &&
                            ((!string.IsNullOrEmpty(fav.HardwareId) && string.Equals(f.HardwareId, fav.HardwareId, StringComparison.OrdinalIgnoreCase)) ||
                             string.Equals(f.BusId, fav.BusId, StringComparison.OrdinalIgnoreCase)));
                        _favorites.Add(fav);
                        snapshot = [.. _favorites];
                        cfg = _config;
                    }
                    _stateStore.Save(new PersistedServiceState(snapshot, cfg));
                    if (!string.IsNullOrEmpty(fav.HardwareId))
                        await _backend.SetRemotePolicyAsync(fav.ServerIp, fav.HardwareId, fav.Policy, ct).ConfigureAwait(false);
                    Interlocked.Increment(ref _snapshotVersion);
                    return Ok(req.RequestId, fav);
                }

                case IpcCommands.RemoveFavorite:
                {
                    var payload = Deserialize<RemoveFavoritePayload>(req.PayloadJson);
                    if (payload is null)
                        return Fail(req.RequestId, "BAD_PAYLOAD", "RemoveFavorite payload is required.");

                    List<SavedFavorite> snapshot;
                    ServiceConfig cfg;
                    lock (_stateLock)
                    {
                        _favorites.RemoveAll(f =>
                            string.Equals(f.ServerIp, payload.ServerIp, StringComparison.OrdinalIgnoreCase) &&
                            ((!string.IsNullOrEmpty(payload.HardwareId) && string.Equals(f.HardwareId, payload.HardwareId, StringComparison.OrdinalIgnoreCase)) ||
                             string.Equals(f.BusId, payload.BusId, StringComparison.OrdinalIgnoreCase)));
                        snapshot = [.. _favorites];
                        cfg = _config;
                    }
                    _stateStore.Save(new PersistedServiceState(snapshot, cfg));
                    Interlocked.Increment(ref _snapshotVersion);
                    return Ok(req.RequestId, new { removed = true });
                }

                case IpcCommands.GetConfig:
                {
                    ServiceConfig cfg;
                    lock (_stateLock) cfg = _config;
                    return Ok(req.RequestId, cfg);
                }

                case IpcCommands.UpdateConfig:
                {
                    var next = Deserialize<ServiceConfig>(req.PayloadJson);
                    if (next is null)
                        return Fail(req.RequestId, "BAD_PAYLOAD", "ServiceConfig payload is required.");

                    if (!string.IsNullOrWhiteSpace(next.DefaultHostIp))
                    {
                        var hostCheck = DeviceLifecycleEngine.ValidateHostAddress(next.DefaultHostIp);
                        if (!hostCheck.IsSuccess) return Fail(req.RequestId, hostCheck.ErrorCode, hostCheck.ErrorMessage);
                    }

                    if (next.SunshinePort < 1024 || next.SunshinePort > 65535)
                        return Fail(req.RequestId, "INVALID_PORT", "Sunshine port must be between 1024 and 65535.");

                    List<SavedFavorite> favs;
                    lock (_stateLock)
                    {
                        _config = next;
                        favs = [.. _favorites];
                    }
                    _stateStore.Save(new PersistedServiceState(favs, next));
                    Interlocked.Increment(ref _snapshotVersion);
                    return Ok(req.RequestId, next);
                }

                case IpcCommands.ScanLan:
                {
                    var scanRes = await _lanDiscovery.ScanAsync(ct).ConfigureAwait(false);
                    foreach (var ip in scanRes.DiscoveredHosts)
                    {
                        var hostRes = await _backend.QueryHostAsync(ip, ct).ConfigureAwait(false);
                        if (hostRes.IsSuccess)
                            _hosts[hostRes.Value!.ServerIp] = hostRes.Value!;
                    }
                    Interlocked.Increment(ref _snapshotVersion);
                    return Ok(req.RequestId, scanRes);
                }

                case IpcCommands.GetDriverStatus:
                    return Ok(req.RequestId, _driverChecker.Check());

                case IpcCommands.GetGamepadSlots:
                    return Ok(req.RequestId, _gamepadWorker.GetSlotsResponse());

                case IpcCommands.ConfigureGamepadSlots:
                {
                    var payload = Deserialize<ConfigureGamepadSlotsPayload>(req.PayloadJson);
                    if (payload is null)
                        return Fail(req.RequestId, "BAD_PAYLOAD", "ConfigureGamepadSlots payload is required.");

                    var res = await _gamepadWorker.ConfigureSlotsAsync(payload.Slots, ct).ConfigureAwait(false);
                    if (!res.IsSuccess)
                        return Fail(req.RequestId, res.ErrorCode, res.ErrorMessage);

                    lock (_stateLock) _config = _config with { GamepadSlots = payload.Slots };
                    Interlocked.Increment(ref _snapshotVersion);
                    return Ok(req.RequestId, res.Value!);
                }

                case IpcCommands.NeutralizeSlot:
                {
                    var payload = Deserialize<NeutralizeSlotPayload>(req.PayloadJson);
                    if (payload is null)
                        return Fail(req.RequestId, "BAD_PAYLOAD", "NeutralizeSlot payload is required.");

                    var res = await _gamepadWorker.NeutralizeSlotAsync(payload.SlotIndex, ct).ConfigureAwait(false);
                    return res.IsSuccess ? Ok(req.RequestId, new { ok = true }) : Fail(req.RequestId, res.ErrorCode, res.ErrorMessage);
                }

                default:
                    return Fail(req.RequestId, "UNKNOWN_COMMAND", $"Unknown command '{req.Command}'.");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error dispatching IPC command {Command}", req.Command);
            return Fail(req.RequestId, "INTERNAL_ERROR", ex.Message);
        }
    }

    private static T? Deserialize<T>(string? json) =>
        string.IsNullOrWhiteSpace(json) ? default : JsonSerializer.Deserialize<T>(json, IpcFraming.JsonOptions);

    private static IpcResponse Ok<T>(string requestId, T payload) =>
        new(requestId, true, PayloadJson: JsonSerializer.Serialize(payload, IpcFraming.JsonOptions));

    private static IpcResponse Fail(string requestId, string code, string message) =>
        new(requestId, false, code, message);
}
