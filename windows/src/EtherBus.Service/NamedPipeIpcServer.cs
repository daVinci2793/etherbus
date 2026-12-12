using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text.Json;
using EtherBus.Core;
using Microsoft.Extensions.Logging;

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
    private readonly RemoteControlClient _controlClient;
    private readonly ControlCredentialStore _credentials;
    private readonly DateTimeOffset _startedAtUtc = DateTimeOffset.UtcNow;
    private readonly ConcurrentDictionary<string, DiscoveredHost> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<int, AttachedUsbDevice> _attached = new();
    private readonly List<SavedFavorite> _favorites = [];
    private ServiceConfig _config = new();
    private readonly object _stateLock = new();
    private long _snapshotVersion;
    private ServiceSnapshot? _publishedSnapshot;
    private volatile bool _isPowerSuspended;
    private volatile bool _isStreamActive;

    public NamedPipeIpcServer(
        ILogger<NamedPipeIpcServer> logger,
        UsbIpBackend backend,
        ServiceStateStore stateStore,
        LanHostDiscovery lanDiscovery,
        DriverHealthChecker driverChecker,
        Gamepads.GamepadSlotWorker gamepadWorker,
        RemoteControlClient? controlClient = null,
        ControlCredentialStore? credentials = null)
    {
        _logger = logger;
        _backend = backend;
        _stateStore = stateStore;
        _lanDiscovery = lanDiscovery;
        _driverChecker = driverChecker;
        _gamepadWorker = gamepadWorker;
        _credentials = credentials ?? new ControlCredentialStore(stateStore);
        _controlClient = controlClient ?? new RemoteControlClient(_credentials);

        var loaded = _stateStore.Load();
        lock (_stateLock)
        {
            if (loaded.IsSuccess)
            {
                _favorites.AddRange(loaded.Value!.Favorites);
                if (loaded.Value.Config is not null)
                    _config = loaded.Value.Config;
            }
        }
    }

    public void SetPowerSuspended(bool suspended)
    {
        _isPowerSuspended = suspended;
    }

    public void SetStreamActive(bool active)
    {
        _isStreamActive = active;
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
        lock (_stateLock)
        {
            var (account, _) = ResolveServiceIdentity();
            var snapshot = new ServiceSnapshot(
            Version: _snapshotVersion,
            ServicePid: Environment.ProcessId,
            ServiceAccount: account,
            IsStreamActive: _isStreamActive,
            IsPowerSuspended: _isPowerSuspended,
            AttachedDevices: _attached.Values.OrderBy(d => d.Port).ToList(),
            DiscoveredHosts: _hosts.Values.OrderBy(h => h.ServerIp, StringComparer.OrdinalIgnoreCase).ToList(),
            Favorites: [.. _favorites],
            CapturedAtUtc: DateTimeOffset.UtcNow,
            Config: _config);
            if (_publishedSnapshot is null || !SnapshotContent.Equal(_publishedSnapshot, snapshot))
                _snapshotVersion++;
            return _publishedSnapshot = snapshot with { Version = _snapshotVersion };
        }
    }

    public Task RunAsync(CancellationToken stoppingToken) =>
        OperatingSystem.IsWindows()
            ? RunWindowsNamedPipeAsync(stoppingToken)
            : OperatingSystem.IsLinux()
                ? RunUnixDomainSocketAsync(stoppingToken)
                : throw new PlatformNotSupportedException("EtherBus supports Windows and Linux IPC.");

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
                if (activeClientTasks.Count >= MaxConcurrentClients)
                {
                    await Task.WhenAny(activeClientTasks).WaitAsync(stoppingToken).ConfigureAwait(false);
                    activeClientTasks.RemoveAll(t => t.IsCompleted);
                    continue;
                }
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

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private async Task RunUnixDomainSocketAsync(CancellationToken stoppingToken)
    {
        var endpoint = new UnixIpcEndpoint();
        using var ownership = endpoint.AcquireOwnership();
        await endpoint.RemoveStaleSocketAsync(stoppingToken).ConfigureAwait(false);

        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(endpoint.SocketPath));
        endpoint.SetSocketPermissions();
        listener.Listen(MaxConcurrentClients);

        _logger.LogInformation("Starting Unix Domain Socket IPC server on {SocketPath}", endpoint.SocketPath);
        if (endpoint.ServiceUid == 0 && endpoint.ControlGroup is null)
            _logger.LogWarning("The etherbus group is absent; IPC access is restricted to root.");
        var activeClientTasks = new List<Task>();

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                if (activeClientTasks.Count >= MaxConcurrentClients)
                {
                    await Task.WhenAny(activeClientTasks).WaitAsync(stoppingToken).ConfigureAwait(false);
                    activeClientTasks.RemoveAll(t => t.IsCompleted);
                    continue;
                }
                var clientSocket = await listener.AcceptAsync(stoppingToken).ConfigureAwait(false);
                var authorized = endpoint.Authorize(clientSocket);
                if (!authorized.IsSuccess || !authorized.Value)
                {
                    clientSocket.Dispose();
                    _logger.LogWarning("Rejected Unix IPC peer: {Reason}",
                        authorized.IsSuccess ? "UID/group is not authorized." : authorized.ErrorMessage);
                    continue;
                }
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
            if (File.Exists(endpoint.SocketPath))
                File.Delete(endpoint.SocketPath);
        }
    }

    private async Task HandleStreamClientAsync(Stream stream, Func<bool> isConnected, CancellationToken ct)
    {
        await using (stream.ConfigureAwait(false))
        {
            try
            {
                while (isConnected() && !ct.IsCancellationRequested)
                {
                    using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    readDeadline.CancelAfter(TimeSpan.FromSeconds(15));
                    var readRes = await IpcFraming.ReadFrameAsync<IpcRequest>(stream, readDeadline.Token).ConfigureAwait(false);
                    if (!readRes.IsSuccess)
                    {
                        if (readRes.ErrorCode != "EOF" && !readDeadline.IsCancellationRequested)
                            _logger.LogWarning("Closing IPC client due to framing error {Code}: {Msg}", readRes.ErrorCode, readRes.ErrorMessage);
                        break;
                    }

                    var request = readRes.Value!;
                    var response = await DispatchAsync(request, ct).ConfigureAwait(false);
                    using var writeDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    writeDeadline.CancelAfter(TimeSpan.FromSeconds(5));
                    await IpcFraming.WriteFrameAsync(stream, response, writeDeadline.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or SocketException)
            {
                _logger.LogDebug(ex, "IPC client disconnected.");
            }
        }
    }

    internal async Task<IpcResponse> DispatchAsync(IpcRequest req, CancellationToken ct)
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
                            IsWindowsService: isWinSvc,
                            ConfigurationError: _stateStore.HealthError ?? _gamepadWorker.ConfigurationError);
                        return Ok(req.RequestId, health);
                    }

                case IpcCommands.GetSnapshot:
                    {
                        var livePorts = await _backend.ListAttachedPortsAsync(ct).ConfigureAwait(false);
                        if (!livePorts.IsSuccess)
                            return Fail(req.RequestId, livePorts.ErrorCode, livePorts.ErrorMessage);
                        lock (_stateLock)
                        {
                            var observed = livePorts.Value!.Select(port =>
                                _attached.TryGetValue(port.Port, out var previous) &&
                                previous with { AttachedAtUtc = default } == port with { AttachedAtUtc = default }
                                    ? port with { AttachedAtUtc = previous.AttachedAtUtc } : port).ToArray();
                            _attached.Clear();
                            foreach (var port in observed) _attached[port.Port] = port;
                        }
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
                        var syncedFavs = new List<SavedFavorite>();
                        var policySynced = false;
                        lock (_stateLock)
                        {
                            foreach (var favorite in _favorites)
                            {
                                if (!string.Equals(favorite.ServerIp, hostRes.Value!.ServerIp, StringComparison.OrdinalIgnoreCase))
                                {
                                    syncedFavs.Add(favorite);
                                    continue;
                                }

                                var match = hostRes.Value!.Devices.FirstOrDefault(d =>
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

                            if (policySynced)
                            {
                                var update = _stateStore.Update(state => state with { Favorites = syncedFavs });
                                if (!update.IsSuccess)
                                    return Fail(req.RequestId, update.ErrorCode, update.ErrorMessage);

                                _favorites.Clear();
                                _favorites.AddRange(syncedFavs);
                            }
                        }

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
                                return Fail(req.RequestId, update.ErrorCode, update.ErrorMessage);

                            _favorites.Clear();
                            _favorites.AddRange(updated);
                        }

                        string? policyError = null;
                        if (!string.IsNullOrEmpty(fav.HardwareId))
                        {
                            var synced = await _backend.SetRemotePolicyAsync(fav.ServerIp, fav.HardwareId, fav.Policy, ct).ConfigureAwait(false);
                            if (!synced.IsSuccess) policyError = synced.ErrorMessage;
                        }
                        var response = JsonSerializer.SerializeToNode(fav, IpcFraming.JsonOptions)!;
                        response["remotePolicyError"] = policyError;
                        return Ok(req.RequestId, response);
                    }

                case IpcCommands.InspectControlIdentity:
                    {
                        var payload = Deserialize<QueryHostPayload>(req.PayloadJson);
                        if (payload is null) return Fail(req.RequestId, "BAD_PAYLOAD", "Host is required.");
                        var result = await _controlClient.InspectAsync(payload.ServerIp, ct).ConfigureAwait(false);
                        return result.IsSuccess ? Ok(req.RequestId, result.Value!) : Fail(req.RequestId, result.ErrorCode, result.ErrorMessage);
                    }
                case IpcCommands.PairHost:
                    {
                        var payload = Deserialize<PairHostPayload>(req.PayloadJson);
                        if (payload is null) return Fail(req.RequestId, "BAD_PAYLOAD", "Pairing details are required.");
                        var result = await _controlClient.PairAsync(payload, ct).ConfigureAwait(false);
                        if (result.IsSuccess) await _gamepadWorker.RefreshControlAuthorizationAsync(ct).ConfigureAwait(false);
                        return result.IsSuccess ? Ok(req.RequestId, result.Value!) : Fail(req.RequestId, result.ErrorCode, result.ErrorMessage);
                    }
                case IpcCommands.ForgetHost:
                    {
                        var payload = Deserialize<ForgetHostPayload>(req.PayloadJson);
                        if (payload is null) return Fail(req.RequestId, "BAD_PAYLOAD", "Host is required.");
                        var result = await _controlClient.ForgetAsync(payload, ct).ConfigureAwait(false);
                        if (result.IsSuccess) await _gamepadWorker.RefreshControlAuthorizationAsync(ct).ConfigureAwait(false);
                        return result.IsSuccess ? Ok(req.RequestId, new { forgotten = true }) : Fail(req.RequestId, result.ErrorCode, result.ErrorMessage);
                    }
                case IpcCommands.ListPairedHosts:
                    {
                        var result = _credentials.List();
                        return result.IsSuccess ? Ok(req.RequestId, result.Value!) : Fail(req.RequestId, result.ErrorCode, result.ErrorMessage);
                    }
                case IpcCommands.RemoveFavorite:
                    {
                        var payload = Deserialize<RemoveFavoritePayload>(req.PayloadJson);
                        if (payload is null)
                            return Fail(req.RequestId, "BAD_PAYLOAD", "RemoveFavorite payload is required.");

                        lock (_stateLock)
                        {
                            var updated = _favorites.Where(f =>
                                !string.Equals(f.ServerIp, payload.ServerIp, StringComparison.OrdinalIgnoreCase) ||
                                !((!string.IsNullOrEmpty(payload.HardwareId) && string.Equals(f.HardwareId, payload.HardwareId, StringComparison.OrdinalIgnoreCase)) ||
                                  string.Equals(f.BusId, payload.BusId, StringComparison.OrdinalIgnoreCase)))
                                .ToArray();
                            var update = _stateStore.Update(state => state with { Favorites = updated });
                            if (!update.IsSuccess)
                                return Fail(req.RequestId, update.ErrorCode, update.ErrorMessage);

                            _favorites.Clear();
                            _favorites.AddRange(updated);
                        }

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

                        lock (_stateLock)
                        {
                            var update = _stateStore.Update(state => state with
                            {
                                Favorites = [.. _favorites],
                                Config = next with { GamepadSlots = state.Config?.GamepadSlots ?? _config.GamepadSlots }
                            });
                            if (!update.IsSuccess)
                                return Fail(req.RequestId, update.ErrorCode, update.ErrorMessage);

                            _config = update.Value!.Config!;
                            next = _config;
                        }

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
