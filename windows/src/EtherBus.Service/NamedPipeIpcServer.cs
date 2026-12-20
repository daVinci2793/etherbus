using System.Diagnostics;
using System.Text.Json;
using EtherBus.Core;
using EtherBus.Service.Observability;

namespace EtherBus.Service;

/// <summary>
/// Coordinates IPC command dispatch against service state snapshots, USB/IP backend,
/// remote TLS control, and virtual gamepad slot workers.
/// </summary>
public sealed class NamedPipeIpcServer
{
    private readonly ILogger<NamedPipeIpcServer> _logger;
    private readonly UsbIpBackend _backend;
    private readonly ServiceStateStore _stateStore;
    private readonly ServiceSnapshotStore _snapshotStore;
    private readonly IpcTransportListener _transportListener;
    private readonly LanHostDiscovery _lanDiscovery;
    private readonly DriverHealthChecker _driverChecker;
    private readonly Gamepads.GamepadSlotWorker _gamepadWorker;
    private readonly RemoteControlClient _controlClient;
    private readonly ControlCredentialStore _credentials;
    private readonly Hub.HubHostWorker? _hubWorker;
    private readonly EtherBusTelemetry? _telemetry;
    private readonly LocalMetricsCollector? _metricsCollector;
    private readonly TelemetryRuntimeState _telemetryState;
    private readonly SemaphoreSlim _mutationGate = new(1, 1);
    private readonly DateTimeOffset _startedAtUtc = DateTimeOffset.UtcNow;

    public NamedPipeIpcServer(
        ILogger<NamedPipeIpcServer> logger,
        UsbIpBackend backend,
        ServiceStateStore stateStore,
        LanHostDiscovery lanDiscovery,
        DriverHealthChecker driverChecker,
        Gamepads.GamepadSlotWorker gamepadWorker,
        RemoteControlClient? controlClient = null,
        ControlCredentialStore? credentials = null,
        Hub.HubHostWorker? hubWorker = null,
        EtherBusTelemetry? telemetry = null,
        LocalMetricsCollector? metricsCollector = null,
        TelemetryRuntimeState? telemetryState = null)
    {
        _logger = logger;
        _backend = backend;
        _stateStore = stateStore;
        _snapshotStore = new ServiceSnapshotStore(stateStore);
        _transportListener = new IpcTransportListener(logger);
        _lanDiscovery = lanDiscovery;
        _driverChecker = driverChecker;
        _gamepadWorker = gamepadWorker;
        _credentials = credentials ?? new ControlCredentialStore(stateStore);
        _controlClient = controlClient ?? new RemoteControlClient(_credentials);
        _hubWorker = hubWorker;
        _telemetry = telemetry;
        _metricsCollector = metricsCollector;
        _telemetryState = telemetryState ?? new TelemetryRuntimeState(OtlpExportActive: false);
    }

    public void SetPowerSuspended(bool suspended) => _snapshotStore.SetPowerSuspended(suspended);

    public void SetStreamActive(bool active) => _snapshotStore.SetStreamActive(active);

    public void SyncDiscoveredHost(DiscoveredHost host) => _snapshotStore.SyncHostPolicies(host);

    public ServiceSnapshot BuildSnapshot() =>
        _snapshotStore.BuildSnapshot() with { GamepadSlotStatuses = _gamepadWorker.GetSlotsResponse().Slots };

    public Task RunAsync(CancellationToken stoppingToken) =>
        _transportListener.RunAsync(DispatchAsync, stoppingToken);

    internal Task<IpcResponse> DispatchAsync(IpcRequest req, CancellationToken ct) =>
        DispatchAsync(req, peerIdentity: null, ct);

    internal async Task<IpcResponse> DispatchAsync(IpcRequest req, IpcPeerIdentity? peerIdentity, CancellationToken ct)
    {
        long startedAt = Stopwatch.GetTimestamp();
        string correlationId = CorrelationIdPolicy.Resolve(req.RequestId);
        string commandTag = CorrelationIdPolicy.NormalizeIpcCommandTag(req.Command);
        using var span = _telemetry?.StartIpcDispatch(commandTag, correlationId);
        using var scope = _logger.BeginScope(new Dictionary<string, object>
        {
            ["CorrelationId"] = correlationId,
            ["IpcCommand"] = commandTag
        });

        IpcResponse response;
        try
        {
            response = await DispatchCoreAsync(req, peerIdentity, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            double cancelledMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
            span?.SetTag("etherbus.outcome", "timeout");
            span?.SetStatus(ActivityStatusCode.Error, "COMMAND_TIMEOUT");
            _telemetry?.RecordIpcRequest(commandTag, "timeout", cancelledMs);
            EtherBusEventSource.Log.IpcCommandCompleted(correlationId, commandTag, false, cancelledMs);
            throw;
        }

        double elapsedMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
        string outcome = response.Ok
            ? "ok"
            : response.ErrorCode switch
            {
                "PROTOCOL_MISMATCH" => "protocol_mismatch",
                "IPC_CREDENTIALS_UNAVAILABLE" or "IPC_ADMIN_REQUIRED" => "auth_denied",
                _ => "error"
            };

        span?.SetTag("etherbus.outcome", outcome);
        if (!response.Ok)
        {
            span?.SetStatus(ActivityStatusCode.Error, response.ErrorCode);
        }

        _telemetry?.RecordIpcRequest(commandTag, outcome, elapsedMs);
        EtherBusEventSource.Log.IpcCommandCompleted(correlationId, commandTag, response.Ok, elapsedMs);
        if (string.Equals(outcome, "auth_denied", StringComparison.Ordinal))
        {
            EtherBusEventSource.Log.SecurityRejection("ipc", response.ErrorCode ?? "auth_denied");
        }

        return response;
    }

    private async Task<IpcResponse> DispatchCoreAsync(IpcRequest req, IpcPeerIdentity? peerIdentity, CancellationToken ct)
    {
        if (req.ProtocolVersion != IpcConstants.ProtocolVersion)
        {
            return new IpcResponse(req.RequestId, false, "PROTOCOL_MISMATCH",
                $"Unsupported protocol version {req.ProtocolVersion}; expected {IpcConstants.ProtocolVersion}.");
        }

        if (IpcPeerIdentity.RequiresAdmin(req.Command))
        {
            if (peerIdentity is null)
            {
                return Fail(req.RequestId, "IPC_CREDENTIALS_UNAVAILABLE", "Peer credentials are required for administrative commands.");
            }

            var auth = peerIdentity.AuthorizeCommand(req.Command);
            if (!auth.IsSuccess)
            {
                return Fail(req.RequestId, auth.ErrorCode, auth.ErrorMessage);
            }
        }

        try
        {
            switch (req.Command)
            {
                case IpcCommands.GetMetrics:
                    {
                        var snapshot = _metricsCollector is not null
                            ? _metricsCollector.CaptureSnapshot(otlpExportActive: _telemetryState.OtlpExportActive)
                            : new LocalMetricsSnapshot(DateTimeOffset.UtcNow, 0, _telemetryState.OtlpExportActive, false, [], [], []);
                        return Ok(req.RequestId, snapshot);
                    }

                case IpcCommands.QueryRemoteMetrics:
                    {
                        var payload = Deserialize<QueryHostPayload>(req.PayloadJson);
                        if (payload is null)
                        {
                            return Fail(req.RequestId, "BAD_PAYLOAD", "QueryRemoteMetrics payload is required.");
                        }

                        var metricsRes = await _controlClient.QueryMetricsAsync(payload.ServerIp, ct).ConfigureAwait(false);
                        return metricsRes.IsSuccess
                            ? Ok(req.RequestId, metricsRes.Value!)
                            : Fail(req.RequestId, metricsRes.ErrorCode, metricsRes.ErrorMessage);
                    }

                case IpcCommands.GetHealth:
                    {
                        var (account, isElevated) = ServiceSnapshotStore.ResolveServiceIdentity();
                        bool isWinSvc = OperatingSystem.IsWindows() &&
                            Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService();
                        string asmVer = System.Reflection.CustomAttributeExtensions
                            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(NamedPipeIpcServer).Assembly)
                            ?.InformationalVersion?.Split('+')[0] ?? "0.0.0";
                        var health = new ServiceHealth(
                            Pid: Environment.ProcessId,
                            ServiceAccount: account,
                            Version: asmVer,
                            IsElevated: isElevated,
                            AttachedPortCount: _snapshotStore.AttachedPortCount,
                            StartedAtUtc: _startedAtUtc,
                            IsWindowsService: isWinSvc,
                            ConfigurationError: _stateStore.HealthError ?? _gamepadWorker.ConfigurationError ?? _hubWorker?.ConfigurationError);
                        return Ok(req.RequestId, health);
                    }

                case IpcCommands.GetSnapshot:
                    {
                        var livePorts = await _backend.ListAttachedPortsAsync(ct).ConfigureAwait(false);
                        if (livePorts.IsSuccess)
                        {
                            _snapshotStore.UpdateAttachedPorts(livePorts.Value!);
                        }
                        else
                        {
                            string message = string.IsNullOrWhiteSpace(livePorts.ErrorMessage)
                                ? livePorts.ErrorCode
                                : livePorts.ErrorMessage;
                            _snapshotStore.RecordPortEnumerationFailure(message);
                        }
                        return Ok(req.RequestId, BuildSnapshot());
                    }

                case IpcCommands.QueryHost:
                    {
                        var payload = Deserialize<QueryHostPayload>(req.PayloadJson);
                        if (payload is null)
                        {
                            return Fail(req.RequestId, "BAD_PAYLOAD", "QueryHost payload is required.");
                        }

                        var hostRes = await _backend.QueryHostAsync(payload.ServerIp, ct).ConfigureAwait(false);
                        if (!hostRes.IsSuccess)
                        {
                            var validatedHost = DeviceLifecycleEngine.ValidateHostAddress(payload.ServerIp);
                            if (validatedHost.IsSuccess)
                            {
                                _snapshotStore.RemoveDiscoveredHost(validatedHost.Value!);
                            }

                            return Fail(req.RequestId, hostRes.ErrorCode, hostRes.ErrorMessage);
                        }

                        var synced = _snapshotStore.SyncHostPolicies(hostRes.Value!);
                        if (!synced.IsSuccess)
                        {
                            return Fail(req.RequestId, synced.ErrorCode, synced.ErrorMessage);
                        }

                        return Ok(req.RequestId, hostRes.Value!);
                    }

                case IpcCommands.RemoveHost:
                    {
                        var payload = Deserialize<QueryHostPayload>(req.PayloadJson);
                        if (payload is null)
                        {
                            return Fail(req.RequestId, "BAD_PAYLOAD", "RemoveHost payload is required.");
                        }

                        var validatedHost = DeviceLifecycleEngine.ValidateHostAddress(payload.ServerIp);
                        if (!validatedHost.IsSuccess)
                        {
                            return Fail(req.RequestId, validatedHost.ErrorCode, validatedHost.ErrorMessage);
                        }

                        bool removed = _snapshotStore.RemoveDiscoveredHost(validatedHost.Value!);
                        return Ok(req.RequestId, new { removed });
                    }

                case IpcCommands.AttachDevice:
                    {
                        var payload = Deserialize<AttachDevicePayload>(req.PayloadJson);
                        if (payload is null)
                        {
                            return Fail(req.RequestId, "BAD_PAYLOAD", "AttachDevice payload is required.");
                        }

                        var attachRes = await _backend.AttachDeviceAsync(payload.ServerIp, payload.BusId, ct).ConfigureAwait(false);
                        if (!attachRes.IsSuccess)
                        {
                            return Fail(req.RequestId, attachRes.ErrorCode, attachRes.ErrorMessage);
                        }

                        return Ok(req.RequestId, new { output = attachRes.Value });
                    }

                case IpcCommands.DetachPort:
                    {
                        var payload = Deserialize<DetachPortPayload>(req.PayloadJson);
                        if (payload is null)
                        {
                            return Fail(req.RequestId, "BAD_PAYLOAD", "DetachPort payload is required.");
                        }

                        var detachRes = await _backend.DetachPortAsync(payload.Port, ct).ConfigureAwait(false);
                        if (!detachRes.IsSuccess)
                        {
                            return Fail(req.RequestId, detachRes.ErrorCode, detachRes.ErrorMessage);
                        }

                        _snapshotStore.RemoveAttachedPort(payload.Port);
                        return Ok(req.RequestId, new { detachedPort = payload.Port });
                    }

                case IpcCommands.DetachAll:
                    {
                        var livePorts = await _backend.ListAttachedPortsAsync(ct).ConfigureAwait(false);
                        if (!livePorts.IsSuccess)
                        {
                            _snapshotStore.RecordPortEnumerationFailure(livePorts.ErrorMessage);
                            return Fail(req.RequestId, livePorts.ErrorCode, livePorts.ErrorMessage);
                        }

                        _snapshotStore.UpdateAttachedPorts(livePorts.Value!);
                        int detachedCount = 0;
                        var failedPorts = new List<string>();
                        foreach (var attached in livePorts.Value!)
                        {
                            var detachRes = await _backend.DetachPortAsync(attached.Port, ct).ConfigureAwait(false);
                            if (!detachRes.IsSuccess)
                            {
                                failedPorts.Add($"port {attached.Port} ({detachRes.ErrorMessage})");
                                continue;
                            }

                            _snapshotStore.RemoveAttachedPort(attached.Port);
                            detachedCount++;
                        }

                        if (failedPorts.Count > 0)
                        {
                            return Fail(
                                req.RequestId,
                                "DETACH_PARTIAL_FAILURE",
                                $"Detached {detachedCount} of {livePorts.Value!.Count} port(s); failed: {string.Join(", ", failedPorts)}.");
                        }

                        return Ok(req.RequestId, new { detachedCount });
                    }

                case IpcCommands.SaveFavorite:
                    {
                        var fav = Deserialize<SavedFavorite>(req.PayloadJson);
                        if (fav is null)
                        {
                            return Fail(req.RequestId, "BAD_PAYLOAD", "SavedFavorite payload is required.");
                        }

                        var hostRes = DeviceLifecycleEngine.ValidateHostAddress(fav.ServerIp);
                        if (!hostRes.IsSuccess)
                        {
                            return Fail(req.RequestId, hostRes.ErrorCode, hostRes.ErrorMessage);
                        }

                        var busRes = DeviceLifecycleEngine.ValidateBusId(fav.BusId);
                        if (!busRes.IsSuccess)
                        {
                            return Fail(req.RequestId, busRes.ErrorCode, busRes.ErrorMessage);
                        }

                        var hwRes = DeviceLifecycleEngine.ValidateHardwareId(fav.HardwareId);
                        if (!hwRes.IsSuccess)
                        {
                            return Fail(req.RequestId, hwRes.ErrorCode, hwRes.ErrorMessage);
                        }

                        var normalized = fav with
                        {
                            ServerIp = hostRes.Value!,
                            BusId = busRes.Value!,
                            HardwareId = hwRes.Value!
                        };
                        Result<SavedFavorite> savedFav;
                        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            savedFav = _snapshotStore.SaveFavorite(normalized);
                        }
                        finally
                        {
                            _mutationGate.Release();
                        }

                        if (!savedFav.IsSuccess)
                        {
                            return Fail(req.RequestId, savedFav.ErrorCode, savedFav.ErrorMessage);
                        }

                        string? policyError = null;
                        var synced = await _backend.SetRemotePolicyAsync(normalized.ServerIp, normalized.HardwareId, normalized.Policy, ct).ConfigureAwait(false);
                        if (!synced.IsSuccess)
                        {
                            policyError = synced.ErrorMessage;
                        }

                        var response = JsonSerializer.SerializeToNode(normalized, IpcFraming.JsonOptions)!;
                        response["remotePolicyError"] = policyError;
                        return Ok(req.RequestId, response);
                    }

                case IpcCommands.InspectControlIdentity:
                    {
                        var payload = Deserialize<QueryHostPayload>(req.PayloadJson);
                        if (payload is null)
                        {
                            return Fail(req.RequestId, "BAD_PAYLOAD", "Host is required.");
                        }

                        var result = await _controlClient.InspectAsync(payload.ServerIp, ct).ConfigureAwait(false);
                        return result.IsSuccess ? Ok(req.RequestId, result.Value!) : Fail(req.RequestId, result.ErrorCode, result.ErrorMessage);
                    }

                case IpcCommands.PairHost:
                    {
                        var payload = Deserialize<PairHostPayload>(req.PayloadJson);
                        if (payload is null)
                        {
                            return Fail(req.RequestId, "BAD_PAYLOAD", "Pairing details are required.");
                        }

                        Result<PairedHost> result;
                        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            result = await _controlClient.PairAsync(payload, ct).ConfigureAwait(false);
                            if (result.IsSuccess)
                            {
                                await _gamepadWorker.RefreshControlAuthorizationAsync(ct).ConfigureAwait(false);
                            }
                        }
                        finally
                        {
                            _mutationGate.Release();
                        }

                        return result.IsSuccess ? Ok(req.RequestId, result.Value!) : Fail(req.RequestId, result.ErrorCode, result.ErrorMessage);
                    }

                case IpcCommands.ForgetHost:
                    {
                        var payload = Deserialize<ForgetHostPayload>(req.PayloadJson);
                        if (payload is null)
                        {
                            return Fail(req.RequestId, "BAD_PAYLOAD", "Host is required.");
                        }

                        Result<bool> result;
                        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            string? forgottenFp = HostNicknamePolicy.IsValidFingerprint(payload.Host)
                                ? payload.Host.Trim().ToLowerInvariant()
                                : _credentials.FindByHost(payload.Host).Value?.Fingerprint;
                            result = await _controlClient.ForgetAsync(payload, ct).ConfigureAwait(false);
                            if (result.IsSuccess)
                            {
                                _snapshotStore.RemoveHostNickname(forgottenFp);
                                await _gamepadWorker.RefreshControlAuthorizationAsync(ct).ConfigureAwait(false);
                            }
                        }
                        finally
                        {
                            _mutationGate.Release();
                        }

                        return result.IsSuccess ? Ok(req.RequestId, new { forgotten = true }) : Fail(req.RequestId, result.ErrorCode, result.ErrorMessage);
                    }

                case IpcCommands.SetHostNickname:
                    {
                        var payload = Deserialize<SetHostNicknamePayload>(req.PayloadJson);
                        if (payload is null)
                        {
                            return Fail(req.RequestId, "BAD_PAYLOAD", "SetHostNickname payload is required.");
                        }

                        var fpRes = HostNicknamePolicy.NormalizeFingerprint(payload.Fingerprint);
                        if (!fpRes.IsSuccess)
                        {
                            return Fail(req.RequestId, fpRes.ErrorCode, fpRes.ErrorMessage);
                        }

                        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            var credRes = _credentials.FindByFingerprint(fpRes.Value!);
                            if (!credRes.IsSuccess)
                            {
                                return Fail(req.RequestId, credRes.ErrorCode, credRes.ErrorMessage);
                            }

                            if (credRes.Value is null)
                            {
                                return Fail(req.RequestId, "NOT_PAIRED", "Nicknames can only be assigned to a paired host.");
                            }

                            var updated = _snapshotStore.SetHostNickname(fpRes.Value!, payload.Nickname);
                            return updated.IsSuccess
                                ? Ok(req.RequestId, updated.Value!)
                                : Fail(req.RequestId, updated.ErrorCode, updated.ErrorMessage);
                        }
                        finally
                        {
                            _mutationGate.Release();
                        }
                    }

                case IpcCommands.MigrateHostAddress:
                    {
                        var payload = Deserialize<MigrateHostAddressPayload>(req.PayloadJson);
                        if (payload is null)
                        {
                            return Fail(req.RequestId, "BAD_PAYLOAD", "MigrateHostAddress payload is required.");
                        }

                        var fpRes = HostNicknamePolicy.NormalizeFingerprint(payload.Fingerprint);
                        if (!fpRes.IsSuccess)
                        {
                            return Fail(req.RequestId, fpRes.ErrorCode, fpRes.ErrorMessage);
                        }

                        var oldRes = HostNicknamePolicy.CanonicalizeHostAddress(payload.OldHost);
                        if (!oldRes.IsSuccess)
                        {
                            return Fail(req.RequestId, oldRes.ErrorCode, oldRes.ErrorMessage);
                        }

                        var newRes = HostNicknamePolicy.CanonicalizeHostAddress(payload.NewHost);
                        if (!newRes.IsSuccess)
                        {
                            return Fail(req.RequestId, newRes.ErrorCode, newRes.ErrorMessage);
                        }

                        string fp = fpRes.Value!;
                        string oldHost = oldRes.Value!;
                        string newHost = newRes.Value!;
                        if (string.Equals(oldHost, newHost, StringComparison.OrdinalIgnoreCase))
                        {
                            return Fail(req.RequestId, "MIGRATION_NOOP", "New host address must differ from the current host address.");
                        }

                        var credLookup = _credentials.FindByFingerprint(fp);
                        if (!credLookup.IsSuccess)
                        {
                            return Fail(req.RequestId, credLookup.ErrorCode, credLookup.ErrorMessage);
                        }

                        var cred = credLookup.Value;
                        if (cred is null)
                        {
                            return Fail(req.RequestId, "NOT_PAIRED", "Selected host is not paired.");
                        }

                        bool ownsOld = cred.Hosts.Any(h =>
                            string.Equals(
                                HostNicknamePolicy.CanonicalizeHostAddress(h) is { IsSuccess: true } ch ? ch.Value! : h.Trim(),
                                oldHost,
                                StringComparison.OrdinalIgnoreCase));
                        if (!ownsOld)
                        {
                            return Fail(req.RequestId, "HOST_NOT_OWNED", $"Host '{oldHost}' is not registered under the selected paired peer.");
                        }

                        var destOwner = _credentials.FindByHost(newHost);
                        if (!destOwner.IsSuccess)
                        {
                            return Fail(req.RequestId, destOwner.ErrorCode, destOwner.ErrorMessage);
                        }

                        if (destOwner.Value is not null &&
                            !string.Equals(destOwner.Value.Fingerprint, fp, StringComparison.OrdinalIgnoreCase))
                        {
                            return Fail(req.RequestId, "HOST_CONFLICT", $"Host '{newHost}' is already paired with a different device fingerprint.");
                        }

                        // Side-effect-free cryptographic preflight outside _mutationGate:
                        // proves newHost presents the exact pinned TLS fingerprint AND accepts our token.
                        var verified = await _controlClient.VerifyMigrationTargetAsync(newHost, fp, cred.Token, ct).ConfigureAwait(false);
                        if (!verified.IsSuccess)
                        {
                            return Fail(req.RequestId, verified.ErrorCode, verified.ErrorMessage);
                        }

                        MigrateHostAddressResult migrationResult;
                        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            // Phase 1 (crash-safe): register newHost as primary while retaining oldHost
                            // until state.json and runtime slots are committed, so a crash mid-flight
                            // leaves both addresses authorized rather than stranding existing bindings.
                            bool phase1KeepOld = true;
                            if (!payload.KeepOldAlias && cred.Hosts.Length >= 16)
                            {
                                // At the 16-alias cap when replacing oldHost, swap directly in Phase 1.
                                phase1KeepOld = false;
                            }

                            var credMigrated = _credentials.MigrateHost(fp, cred.Token, oldHost, newHost, keepOldAlias: phase1KeepOld);
                            if (!credMigrated.IsSuccess)
                            {
                                return Fail(req.RequestId, credMigrated.ErrorCode, credMigrated.ErrorMessage);
                            }

                            var (updatedHost, previousHosts) = credMigrated.Value;

                            // Phase 2: commit Favorites, DefaultHostIp, and GamepadSlots atomically in state.json.
                            var stateMigrated = _snapshotStore.MigrateHostState(oldHost, newHost);
                            if (!stateMigrated.IsSuccess)
                            {
                                var rbCred = _credentials.RestoreHosts(fp, cred.Token, previousHosts);
                                string rbNote = rbCred.IsSuccess ? string.Empty : $" (Credential rollback also failed: {rbCred.ErrorMessage})";
                                return Fail(req.RequestId, stateMigrated.ErrorCode, $"{stateMigrated.ErrorMessage}{rbNote}");
                            }

                            var summary = stateMigrated.Value!;

                            // Phase 3: reconcile live GamepadSlotWorker against committed state using
                            // CancellationToken.None so an IPC caller timeout cannot split runtime from disk.
                            if (summary.UpdatedGamepadSlots > 0)
                            {
                                var reconf = await _gamepadWorker.ConfigureSlotsAsync(summary.UpdatedSlots, CancellationToken.None).ConfigureAwait(false);
                                if (!reconf.IsSuccess)
                                {
                                    var rbState = _snapshotStore.RestoreAfterMigrationFailure(summary.PreviousFavorites, summary.PreviousConfig);
                                    var rbCred = _credentials.RestoreHosts(fp, cred.Token, previousHosts);
                                    string rbWarn = (!rbState.IsSuccess || !rbCred.IsSuccess)
                                        ? " Rollback encountered disk errors; inspect settings and paired hosts."
                                        : string.Empty;
                                    return Fail(req.RequestId, reconf.ErrorCode, $"Migration rolled back: {reconf.ErrorMessage}{rbWarn}");
                                }

                                _snapshotStore.SetCommittedGamepadSlots([.. reconf.Value!.Slots.Select(s => s.Config)]);
                            }
                            else
                            {
                                await _gamepadWorker.RefreshControlAuthorizationAsync(CancellationToken.None).ConfigureAwait(false);
                            }

                            // Phase 4: now that state.json and runtime slots are on newHost, drop oldHost
                            // unless the caller explicitly asked to keep it as an alternate alias.
                            if (!payload.KeepOldAlias && phase1KeepOld)
                            {
                                var pruned = _credentials.RemoveHostAlias(fp, cred.Token, oldHost);
                                if (pruned.IsSuccess)
                                {
                                    updatedHost = pruned.Value!;
                                }
                            }

                            migrationResult = new MigrateHostAddressResult(
                                UpdatedHost: updatedHost,
                                UpdatedFavorites: summary.UpdatedFavorites,
                                UpdatedGamepadSlots: summary.UpdatedGamepadSlots,
                                UpdatedDefaultHost: summary.UpdatedDefaultHost,
                                ActiveAttachmentsOnOldHost: summary.ActiveAttachmentsOnOldHost);
                        }
                        finally
                        {
                            _mutationGate.Release();
                        }

                        // Best-effort discovery refresh on the new address outside the mutation gate.
                        try
                        {
                            using var queryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            queryCts.CancelAfter(TimeSpan.FromSeconds(2.5));
                            var hostRes = await _backend.QueryHostAsync(newHost, queryCts.Token).ConfigureAwait(false);
                            if (hostRes.IsSuccess)
                            {
                                _snapshotStore.SyncHostPolicies(hostRes.Value!);
                            }
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            // Best-effort refresh timed out; migration is already committed.
                        }

                        return Ok(req.RequestId, migrationResult);
                    }

                case IpcCommands.ListPairedHosts:
                    {
                        var result = _credentials.List();
                        return result.IsSuccess ? Ok(req.RequestId, result.Value!) : Fail(req.RequestId, result.ErrorCode, result.ErrorMessage);
                    }

                case IpcCommands.VerifyPairedHosts:
                    {
                        var result = await _controlClient.VerifyPairedHostsAsync(ct).ConfigureAwait(false);
                        return result.IsSuccess ? Ok(req.RequestId, result.Value!) : Fail(req.RequestId, result.ErrorCode, result.ErrorMessage);
                    }

                case IpcCommands.RemoveFavorite:
                    {
                        var payload = Deserialize<RemoveFavoritePayload>(req.PayloadJson);
                        if (payload is null)
                        {
                            return Fail(req.RequestId, "BAD_PAYLOAD", "RemoveFavorite payload is required.");
                        }

                        Result<bool> removed;
                        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            removed = _snapshotStore.RemoveFavorite(payload);
                        }
                        finally
                        {
                            _mutationGate.Release();
                        }

                        if (!removed.IsSuccess)
                        {
                            return Fail(req.RequestId, removed.ErrorCode, removed.ErrorMessage);
                        }

                        return Ok(req.RequestId, new { removed = true });
                    }

                case IpcCommands.GetConfig:
                    return Ok(req.RequestId, _snapshotStore.GetConfig());

                case IpcCommands.UpdateConfig:
                    {
                        var next = Deserialize<ServiceConfig>(req.PayloadJson);
                        if (next is null)
                        {
                            return Fail(req.RequestId, "BAD_PAYLOAD", "ServiceConfig payload is required.");
                        }

                        if (!string.IsNullOrWhiteSpace(next.DefaultHostIp))
                        {
                            var hostCheck = DeviceLifecycleEngine.ValidateHostAddress(next.DefaultHostIp);
                            if (!hostCheck.IsSuccess)
                            {
                                return Fail(req.RequestId, hostCheck.ErrorCode, hostCheck.ErrorMessage);
                            }
                        }

                        if (next.SunshinePort is < 1024 or > 65535)
                        {
                            return Fail(req.RequestId, "INVALID_PORT", "Sunshine port must be between 1024 and 65535.");
                        }

                        Result<ServiceConfig> updated;
                        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            updated = _snapshotStore.UpdateConfig(next);
                        }
                        finally
                        {
                            _mutationGate.Release();
                        }

                        if (!updated.IsSuccess)
                        {
                            return Fail(req.RequestId, updated.ErrorCode, updated.ErrorMessage);
                        }

                        return Ok(req.RequestId, updated.Value!);
                    }

                case IpcCommands.ScanLan:
                    {
                        var scanRes = await _lanDiscovery.ScanAsync(ct).ConfigureAwait(false);
                        var discovered = new System.Collections.Concurrent.ConcurrentBag<DiscoveredHost>();
                        using var gate = new SemaphoreSlim(8, 8);
                        await Task.WhenAll(scanRes.DiscoveredHosts.Select(async ip =>
                        {
                            await gate.WaitAsync(ct).ConfigureAwait(false);
                            try
                            {
                                using var hostCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                hostCts.CancelAfter(TimeSpan.FromSeconds(3));
                                var hostRes = await _backend.QueryHostAsync(ip, hostCts.Token).ConfigureAwait(false);
                                if (hostRes.IsSuccess)
                                {
                                    discovered.Add(hostRes.Value!);
                                }
                            }
                            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                            {
                                // Slow host timed out; preserve partial discovery results.
                            }
                            finally
                            {
                                gate.Release();
                            }
                        })).ConfigureAwait(false);
                        _snapshotStore.ReplaceDiscoveredHosts(discovered);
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
                        {
                            return Fail(req.RequestId, "BAD_PAYLOAD", "ConfigureGamepadSlots payload is required.");
                        }

                        Result<GamepadSlotsResponse> res;
                        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            res = await _gamepadWorker.ConfigureSlotsAsync(payload.Slots, ct, GamepadMountOptions.ForPeer(peerIdentity)).ConfigureAwait(false);
                            if (res.IsSuccess)
                            {
                                var committedSlots = res.Value!.Slots.Select(s => s.Config).ToArray();
                                _snapshotStore.SetCommittedGamepadSlots(committedSlots);
                            }
                        }
                        finally
                        {
                            _mutationGate.Release();
                        }

                        if (!res.IsSuccess)
                        {
                            return Fail(req.RequestId, res.ErrorCode, res.ErrorMessage);
                        }

                        return Ok(req.RequestId, res.Value!);
                    }

                case IpcCommands.NeutralizeSlot:
                    {
                        var payload = Deserialize<NeutralizeSlotPayload>(req.PayloadJson);
                        if (payload is null)
                        {
                            return Fail(req.RequestId, "BAD_PAYLOAD", "NeutralizeSlot payload is required.");
                        }

                        var res = await _gamepadWorker.NeutralizeSlotAsync(payload.SlotIndex, ct).ConfigureAwait(false);
                        return res.IsSuccess ? Ok(req.RequestId, new { ok = true }) : Fail(req.RequestId, res.ErrorCode, res.ErrorMessage);
                    }

                case IpcCommands.GetGamepadLiveStates:
                    return Ok(req.RequestId, _gamepadWorker.GetLiveStatesResponse());

                case IpcCommands.TestGamepadRumble:
                    {
                        var payload = Deserialize<TestGamepadRumblePayload>(req.PayloadJson);
                        if (payload is null)
                        {
                            return Fail(req.RequestId, "BAD_PAYLOAD", "TestGamepadRumble payload is required.");
                        }

                        var res = _gamepadWorker.TriggerTestRumble(payload.SlotIndex, payload.LargeMotor, payload.SmallMotor, payload.DurationMs);
                        return res.IsSuccess ? Ok(req.RequestId, new { ok = true }) : Fail(req.RequestId, res.ErrorCode, res.ErrorMessage);
                    }

                case IpcCommands.GetHubStatus:
                    {
                        if (_hubWorker is null)
                        {
                            return Fail(req.RequestId, "HUB_UNAVAILABLE", "Hub host worker is not registered.");
                        }

                        return Ok(req.RequestId, _hubWorker.GetStatusSnapshot());
                    }

                case IpcCommands.ListHubDevices:
                    {
                        if (_hubWorker is null)
                        {
                            return Fail(req.RequestId, "HUB_UNAVAILABLE", "Hub host worker is not registered.");
                        }

                        return Ok(req.RequestId, _hubWorker.GetDeviceSummaries());
                    }

                case IpcCommands.ListHubPeers:
                    {
                        if (_hubWorker is null)
                        {
                            return Fail(req.RequestId, "HUB_UNAVAILABLE", "Hub host worker is not registered.");
                        }

                        return Ok(req.RequestId, _hubWorker.ListPairedClients());
                    }

                case IpcCommands.ValidateHubConfig:
                    {
                        var payload = Deserialize<ValidateHubConfigPayload>(req.PayloadJson);
                        if (!string.IsNullOrWhiteSpace(payload?.FilePath) && peerIdentity is not { IsAdmin: true })
                        {
                            return Fail(req.RequestId, "IPC_ADMIN_REQUIRED", "Validating a custom configuration path requires root/administrator privileges.");
                        }

                        string path = string.IsNullOrWhiteSpace(payload?.FilePath)
                            ? Hub.HubConfigurationLoader.ResolveDefaultPath()
                            : payload.FilePath;
                        var validated = Hub.HubConfigurationLoader.LoadFromFile(path, _logger);
                        return validated.IsSuccess
                            ? Ok(req.RequestId, new { valid = true, path, role = validated.Value!.Role.ToString(), rules = validated.Value.AllowlistRules?.Count ?? 0 })
                            : Fail(req.RequestId, validated.ErrorCode, validated.ErrorMessage);
                    }

                case IpcCommands.CreateHubPairingCode:
                    {
                        if (_hubWorker is null)
                        {
                            return Fail(req.RequestId, "HUB_UNAVAILABLE", "Hub host worker is not registered.");
                        }

                        var payload = Deserialize<CreateHubPairingCodePayload>(req.PayloadJson);
                        int ttl = payload?.TtlSeconds ?? HubPairingCode.DefaultTtlSeconds;
                        var created = _hubWorker.CreatePairingCode(ttl);
                        return created.IsSuccess
                            ? Ok(req.RequestId, new
                            {
                                code = created.Value.SixDigitCode,
                                serverFingerprint = created.Value.ServerFingerprint,
                                ttlSeconds = created.Value.TtlSeconds
                            })
                            : Fail(req.RequestId, created.ErrorCode, created.ErrorMessage);
                    }

                case IpcCommands.RevokeHubPeer:
                    {
                        if (_hubWorker is null)
                        {
                            return Fail(req.RequestId, "HUB_UNAVAILABLE", "Hub host worker is not registered.");
                        }

                        var payload = Deserialize<RevokeHubPeerPayload>(req.PayloadJson);
                        if (payload is null || string.IsNullOrWhiteSpace(payload.ClientId))
                        {
                            return Fail(req.RequestId, "BAD_PAYLOAD", "ClientId is required.");
                        }

                        var revoked = _hubWorker.RevokePairedClient(payload.ClientId);
                        return revoked.IsSuccess
                            ? Ok(req.RequestId, new { revoked = true, note = "Revokes TCP 3246 control-plane access only; raw TCP 3240 access is controlled by LAN/WireGuard firewall rules." })
                            : Fail(req.RequestId, revoked.ErrorCode, revoked.ErrorMessage);
                    }

                case IpcCommands.ForceDetachHubDevice:
                    {
                        if (_hubWorker is null)
                        {
                            return Fail(req.RequestId, "HUB_UNAVAILABLE", "Hub host worker is not registered.");
                        }

                        var payload = Deserialize<ForceDetachHubDevicePayload>(req.PayloadJson);
                        if (payload is null || string.IsNullOrWhiteSpace(payload.BusId))
                        {
                            return Fail(req.RequestId, "BAD_PAYLOAD", "BusId is required.");
                        }

                        var detached = await _hubWorker.ForceDetachDeviceAsync(payload.BusId, ct).ConfigureAwait(false);
                        return detached.IsSuccess
                            ? Ok(req.RequestId, new { detaching = true, busId = payload.BusId })
                            : Fail(req.RequestId, detached.ErrorCode, detached.ErrorMessage);
                    }

                default:
                    return Fail(req.RequestId, "UNKNOWN_COMMAND", $"Unknown command '{req.Command}'.");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (JsonException)
        {
            return Fail(req.RequestId, "BAD_PAYLOAD", "The command payload is not valid JSON for this command.");
        }
        catch (Exception ex)
        {
            EtherBusLog.IpcDispatchUnhandledError(_logger, ex, req.Command);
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
