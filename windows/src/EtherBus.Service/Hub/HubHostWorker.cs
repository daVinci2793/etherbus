using System.Diagnostics;
using System.Net.Sockets;
using System.Threading.Channels;
using EtherBus.Core;
using EtherBus.Service.Observability;

namespace EtherBus.Service.Hub;

public sealed record HubStatusSnapshot(
    NodeRole Role,
    bool HostActive,
    bool DriverReady,
    string DriverStatus,
    string? ConfigurationError,
    string ServerFingerprint,
    IReadOnlyList<string> BindAddresses,
    int MaxBoundDevices,
    int BoundDeviceCount,
    int ActiveAttachCount,
    IReadOnlyList<PhysicalGamepadSummary>? DetectedGamepads = null,
    GamepadLeasePublicStatus? GamepadLease = null);

/// <summary>
/// Coordinates Linux USB/IP host startup reconciliation (stale `match_busid` cleanup + orphaned
/// kernel session teardown), serialized policy evaluation, monotonic kernel-truth state tracking,
/// `TCP 3240` data-plane handoff, and `TCP 3246` pinned-TLS control plane hosting.
/// </summary>
public sealed class HubHostWorker(
    ILogger<HubHostWorker> logger,
    ILoggerFactory loggerFactory,
    HubConfigurationLoader configLoader,
    IUsbHostExporter exporter,
    HubIdentityStore identityStore,
    TimeProvider? timeProvider = null,
    EtherBusTelemetry? telemetry = null,
    LocalMetricsCollector? metricsCollector = null,
    IGamepadLeaseCoordinator? gamepadLeaseCoordinator = null) : BackgroundService
{
    private readonly ILogger<HubHostWorker> _logger = logger;
    private readonly ILoggerFactory _loggerFactory = loggerFactory;
    private readonly HubConfigurationLoader _configLoader = configLoader;
    private readonly IUsbHostExporter _exporter = exporter;
    private readonly HubIdentityStore _identityStore = identityStore;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly EtherBusTelemetry? _telemetry = telemetry;
    private readonly LocalMetricsCollector? _metricsCollector = metricsCollector;
    private readonly IGamepadLeaseCoordinator? _gamepadLeaseCoordinator = gamepadLeaseCoordinator;
    private readonly SemaphoreSlim _stateLock = new(1, 1);

    private readonly Dictionary<string, KernelExportState> _kernelStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _sessionCorrelationIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HubPolicyEvaluation> _lastEvaluations = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ownedBusIds = new(StringComparer.Ordinal);
    private readonly Channel<bool> _hotplugSignals = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
    private LinuxUsbUeventMonitor? _ueventMonitor;
    private string? _lastCapacitySignature;

    private volatile HubExportedDeviceSummary[] _deviceSummariesSnapshot = [];
    private volatile UsbIpDeviceWireDescriptor[] _availableDescriptorsSnapshot = [];
    private volatile HubConfiguration _config = HubConfiguration.DefaultClient;
    private HubControlPlaneServer? _controlServer;
    private volatile string? _configurationError;
    private volatile bool _hostActive;
    private bool _ownershipLoaded;
    private int _boundDeviceCount;
    private int _activeAttachCount;

    public HubConfiguration CurrentConfiguration => _config;
    public string? ConfigurationError => _configurationError;

    public HubStatusSnapshot GetStatusSnapshot()
    {
        bool driverReady = _exporter.IsHostDriverAvailable(out string? driverStatus);
        var cfg = _config;
        bool active = _hostActive;
        string fingerprint = string.Empty;
        if (active && _identityStore.HealthError is null)
        {
            try
            {
                fingerprint = _identityStore.GetServerFingerprint();
            }
            catch
            {
                fingerprint = string.Empty;
            }
        }

        return new HubStatusSnapshot(
            Role: cfg.Role,
            HostActive: active,
            DriverReady: driverReady,
            DriverStatus: driverStatus,
            ConfigurationError: _configurationError ?? _identityStore.HealthError,
            ServerFingerprint: fingerprint,
            BindAddresses: cfg.BindAddresses ?? [],
            MaxBoundDevices: cfg.MaxBoundDevices,
            BoundDeviceCount: Volatile.Read(ref _boundDeviceCount),
            ActiveAttachCount: Volatile.Read(ref _activeAttachCount),
            DetectedGamepads: _gamepadLeaseCoordinator?.GetDetectedGamepads(),
            GamepadLease: _gamepadLeaseCoordinator?.GetPublicLeaseStatus());
    }

    public IReadOnlyList<HubExportedDeviceSummary> GetDeviceSummaries() => _deviceSummariesSnapshot;

    private RemoteHostMetricsSummary BuildRemoteMetricsSummary()
    {
        var snap = _metricsCollector?.CaptureSnapshot(otlpExportActive: false);
        long receivedGamepad = snap?.Counters
            .Where(c => c.Name == "etherbus.gamepad.packets")
            .Sum(c => c.Value) ?? 0;
        long rumbleHandled = snap?.Counters
            .Where(c => c.Name == "etherbus.gamepad.rumble_packets")
            .Sum(c => c.Value) ?? 0;
        long authRejections = snap?.Counters
            .Where(c => (c.Name == "etherbus.control.tls.requests" &&
                         c.Tags.TryGetValue("direction", out string? dir) && dir == "inbound" &&
                         c.Tags.TryGetValue("outcome", out string? o) && o == "unauthorized") ||
                        (c.Name == "etherbus.gamepad.packets" && c.Tags.TryGetValue("outcome", out string? go) && go == "invalid_hmac"))
            .Sum(c => c.Value) ?? 0;
        long kernelReclaimErrors = snap?.Counters
            .Where(c => c.Name == "etherbus.hub.quarantines")
            .Sum(c => c.Value) ?? 0;
        var senderTelemetry = _gamepadLeaseCoordinator?.GetTelemetryCounts();
        int? detectedGamepads = _gamepadLeaseCoordinator?.GetDetectedGamepads().Count;

        return new RemoteHostMetricsSummary(
            Status: "OK",
            Platform: "linux",
            UptimeSeconds: snap?.UptimeSeconds ?? 0,
            ActiveSessions: Volatile.Read(ref _activeAttachCount),
            ExportedDevices: Volatile.Read(ref _boundDeviceCount),
            GamepadPacketsSent: senderTelemetry?.PacketsSent,
            GamepadPacketsReceived: receivedGamepad,
            RumblePacketsHandled: rumbleHandled + (senderTelemetry?.RumbleFramesApplied ?? 0),
            AuthRejections: authRejections,
            UsbUrbErrors: null,
            KernelReclaimErrors: kernelReclaimErrors,
            DetectedGamepads: detectedGamepads,
            ActiveGamepadStreams: senderTelemetry?.ActiveStreams);
    }

    public Result<(string SixDigitCode, string ServerFingerprint, int TtlSeconds)> CreatePairingCode(int ttlSeconds = HubPairingCode.DefaultTtlSeconds)
    {
        if (!_hostActive || _controlServer is null)
        {
            return Result<(string, string, int)>.Fail("HUB_NOT_ACTIVE", "Host role is not active on this node.");
        }

        return _controlServer.CreatePairingCode(ttlSeconds);
    }

    public IReadOnlyList<HubPairedClientSummary> ListPairedClients() => _identityStore.ListClients();

    public Result<bool> RevokePairedClient(string clientId)
    {
        var revoked = _identityStore.TryRevokeClient(clientId);
        if (!revoked.IsSuccess)
        {
            return revoked;
        }

        _gamepadLeaseCoordinator?.RevokePeer(clientId);
        EtherBusLog.HubPeerRevokedByAdmin(_logger, clientId);
        return Result<bool>.Ok(true);
    }

    public async Task<Result<bool>> ForceDetachDeviceAsync(string busId, CancellationToken ct)
    {
        var validated = DeviceLifecycleEngine.ValidateBusId(busId);
        if (!validated.IsSuccess)
        {
            return Result<bool>.Fail(validated.ErrorCode, validated.ErrorMessage);
        }

        await _stateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_kernelStates.TryGetValue(validated.Value!, out var current))
            {
                return Result<bool>.Fail("DEVICE_NOT_BOUND", $"Device '{validated.Value}' is not managed by the host exporter.");
            }

            var disconnect = _exporter.RequestKernelDisconnect(validated.Value!);
            if (!disconnect.IsSuccess)
            {
                return disconnect;
            }

            _kernelStates[validated.Value!] = HubKernelStateEngine.BeginReclaim(
                current, GetMonotonicMs(), "Administrator requested detach.");
            PublishSnapshotsLocked();
            _hotplugSignals.Writer.TryWrite(true);
            EtherBusLog.HubAdminDetachRequested(_logger, validated.Value!);
            return Result<bool>.Ok(true);
        }
        finally
        {
            _stateLock.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var loaded = _configLoader.Load();
        if (!loaded.IsSuccess)
        {
            string configError = $"{loaded.ErrorCode}: {loaded.ErrorMessage}";
            _configurationError = configError;
            EtherBusLog.HubHostRefusedInvalidConfig(_logger, configError);
            CleanupPersistedOrphansWhenInactive();
            return;
        }

        _config = loaded.Value!;
        if (_config.Role == NodeRole.Client)
        {
            CleanupPersistedOrphansWhenInactive();
            EtherBusLog.HubHostClientRoleInactive(_logger);
            return;
        }

        if (!_exporter.IsHostDriverAvailable(out string? diagnostic))
        {
            _configurationError = diagnostic;
            EtherBusLog.HubHostDriverUnavailable(_logger, _config.Role, diagnostic ?? string.Empty);
            return;
        }

        // Fail closed before starting host listeners if persisted TLS cert or paired peers are corrupted.
        string fingerprint;
        try
        {
            if (_identityStore.HealthError is { } identityHealthError)
            {
                _configurationError = identityHealthError;
                EtherBusLog.HubHostRefusedCorruptIdentity(_logger, identityHealthError);
                CleanupPersistedOrphansWhenInactive();
                return;
            }

            fingerprint = _identityStore.GetServerFingerprint();
        }
        catch (Exception ex)
        {
            _configurationError = ex.Message;
            EtherBusLog.HubHostRefusedCorruptIdentity(_logger, ex.Message);
            CleanupPersistedOrphansWhenInactive();
            return;
        }

        _telemetry?.RegisterHubGaugesProvider(() => (Volatile.Read(ref _boundDeviceCount), Volatile.Read(ref _activeAttachCount)));

        _controlServer = new HubControlPlaneServer(
            _loggerFactory.CreateLogger<HubControlPlaneServer>(),
            _identityStore,
            _config,
            GetDeviceSummaries,
            _timeProvider,
            telemetry: _telemetry,
            getMetricsSummary: BuildRemoteMetricsSummary,
            gamepadLeaseCoordinator: _gamepadLeaseCoordinator);

        if (_gamepadLeaseCoordinator is LinuxEvdevGamepadSenderWorker senderWorker)
        {
            senderWorker.RegisterLeaseChangedCallback(() => _hotplugSignals.Writer.TryWrite(true));
        }

        var dataListener = new LinuxUsbIpHostListener(
            _loggerFactory.CreateLogger<LinuxUsbIpHostListener>(),
            _config,
            ListAvailableWireDescriptors,
            ImportDeviceAsync,
            telemetry: _telemetry);

        _hostActive = true;
        if (_logger.IsEnabled(LogLevel.Information))
        {
            EtherBusLog.HubHostActive(_logger, _config.Role, _config.MaxBoundDevices, fingerprint);
        }

        // Load persisted bus-ID ownership before starting listeners or entering try/finally so an
        // early listener exit can never overwrite persisted ownership with an empty set in ShutdownCleanup.
        await EnsureOwnershipLoadedAsync(stoppingToken).ConfigureAwait(false);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        _ueventMonitor = new LinuxUsbUeventMonitor(_loggerFactory.CreateLogger<LinuxUsbUeventMonitor>(), _telemetry);
        var ueventTask = _ueventMonitor.RunAsync(
            () => _hotplugSignals.Writer.TryWrite(true),
            linkedCts.Token,
            onPhysicalInputChange: () => _gamepadLeaseCoordinator?.NotifyTopologyChanged());
        var controlTask = _controlServer.RunAsync(linkedCts.Token);
        var dataTask = dataListener.RunAsync(linkedCts.Token);
        // Schedule reconciliation on the thread pool so listeners start immediately even if a wedged
        // USB storage device blocks inside kernel driver/unbind during startup.
        var reconcileTask = Task.Run(() => RunReconcileLoopAsync(linkedCts.Token), CancellationToken.None);

        try
        {
            var finished = await Task.WhenAny(controlTask, dataTask, reconcileTask).ConfigureAwait(false);
            if (!stoppingToken.IsCancellationRequested)
            {
                string earlyExitError = finished.IsFaulted
                    ? $"Hub listener terminated unexpectedly: {finished.Exception?.GetBaseException().Message}"
                    : "Hub listener exited unexpectedly.";
                _configurationError = earlyExitError;
                EtherBusLog.HubHostListenerExitedEarly(_logger, earlyExitError);
            }
            await linkedCts.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(controlTask, dataTask, reconcileTask, ueventTask).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex) { EtherBusLog.HubHostTaskError(_logger, ex); }
        }
        finally
        {
            _hostActive = false;
            ShutdownCleanup();
        }
    }

    private void CleanupPersistedOrphansWhenInactive()
    {
        var persisted = _identityStore.LoadOwnedBusIds();
        if (persisted.Count == 0 || !_exporter.IsHostDriverAvailable(out _))
        {
            return;
        }

        EtherBusLog.HubInactiveOrphansFound(_logger, persisted.Count);
        foreach (string? busId in persisted.ToArray())
        {
            _exporter.RequestKernelDisconnect(busId);
            if (_exporter.UnbindDevice(busId).IsSuccess)
            {
                persisted.Remove(busId);
            }
        }
        _identityStore.SaveOwnedBusIds(persisted);
    }

    private void ShutdownCleanup()
    {
        _stateLock.Wait();
        try
        {
            if (!_ownershipLoaded)
            {
                _kernelStates.Clear();
                PublishSnapshotsLocked();
                return;
            }

            foreach (string? busId in _ownedBusIds.ToArray())
            {
                _exporter.RequestKernelDisconnect(busId);
                var unbound = _exporter.UnbindDevice(busId);
                if (unbound.IsSuccess)
                {
                    _ownedBusIds.Remove(busId);
                }
            }
            _kernelStates.Clear();
            _identityStore.SaveOwnedBusIds(_ownedBusIds);
            PublishSnapshotsLocked();
        }
        finally
        {
            _stateLock.Release();
        }
    }

    private async Task EnsureOwnershipLoadedAsync(CancellationToken ct)
    {
        await _stateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_ownershipLoaded)
            {
                foreach (string owned in _identityStore.LoadOwnedBusIds())
                {
                    _ownedBusIds.Add(owned);
                }
                _ownershipLoaded = true;
            }
        }
        finally
        {
            _stateLock.Release();
        }
    }

    internal async Task ReconcileStartupAsync(CancellationToken ct)
    {
        await EnsureOwnershipLoadedAsync(ct).ConfigureAwait(false);

        // Single-pass startup reconciliation: adopts persisted EtherBus-owned bus IDs,
        // tears down orphaned Used kernel sessions, and binds newly allowed devices outside _stateLock.
        await ReconcilePassAsync("startup", ct).ConfigureAwait(false);
    }

    private async Task RunReconcileLoopAsync(CancellationToken ct)
    {
        try
        {
            await ReconcileStartupAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            EtherBusLog.HubReconcileError(_logger, ex);
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                bool hasReclaiming = _deviceSummariesSnapshot.Any(d =>
                    string.Equals(d.KernelStatus, nameof(KernelDeviceStatus.Reclaiming), StringComparison.Ordinal));
                bool hasActive = _deviceSummariesSnapshot.Any(d =>
                    string.Equals(d.KernelStatus, nameof(KernelDeviceStatus.Active), StringComparison.Ordinal) ||
                    string.Equals(d.KernelStatus, nameof(KernelDeviceStatus.Attaching), StringComparison.Ordinal));
                var interval = HubSocketTuning.ComputeReconcileInterval(
                    hasReclaiming,
                    hasActive,
                    _ueventMonitor?.IsActive == true);

                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                waitCts.CancelAfter(interval);
                bool triggeredByUevent = false;
                try
                {
                    await _hotplugSignals.Reader.ReadAsync(waitCts.Token).ConfigureAwait(false);
                    triggeredByUevent = true;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // Adaptive periodic fallback tick elapsed cleanly.
                }

                if (triggeredByUevent)
                {
                    // Brief debounce coalesces rapid USB plug/interface bursts before reading sysfs.
                    await Task.Delay(TimeSpan.FromMilliseconds(50), ct).ConfigureAwait(false);
                    while (_hotplugSignals.Reader.TryRead(out _)) { }
                }

                await ReconcilePassAsync(triggeredByUevent ? "netlink" : "periodic", ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                EtherBusLog.HubReconcileError(_logger, ex);
            }
        }
    }

    private async Task ReconcilePassAsync(string trigger, CancellationToken ct)
    {
        long startedAt = Stopwatch.GetTimestamp();
        // Record metrics on every tick; emit Tempo spans only for event-driven/startup passes so idle periodic polls never flood traces.
        using var span = !string.Equals(trigger, "periodic", StringComparison.Ordinal)
            ? _telemetry?.StartHubReconcile(trigger)
            : null;

        List<PhysicalUsbDevice> devicesToBind;
        await _stateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            devicesToBind = PrepareReconcileLocked();
        }
        finally
        {
            _stateLock.Release();
        }

        // Execute potentially blocking kernel BindDevice() calls outside _stateLock so sibling imports,
        // admin detaches, and snapshots stay responsive even if one USB storage drive stalls during unbind.
        var rules = _config.AllowlistRules ?? [];
        foreach (var expected in devicesToBind)
        {
            ct.ThrowIfCancellationRequested();
            string busId = expected.BusId;

            // Pre-bind revalidation: reject hot-swapped, vanished, or newly gamepad-leased devices before unbinding Linux's driver.
            var preLive = _exporter.EnumeratePhysicalDevice(busId);
            var preEval = preLive is not null ? HubPolicyEngine.Evaluate(preLive, rules) : null;
            bool leasedBeforeBind = preLive is not null &&
                (_gamepadLeaseCoordinator?.IsUsbDeviceClaimedByGamepadLease(preLive.HardwareId, preLive.SerialNumber) ?? false);
            if (preLive is null ||
                !SamePhysicalIdentity(preLive, expected) ||
                preEval is null ||
                !preEval.IsAllowed ||
                leasedBeforeBind)
            {
                await _stateLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    if (!_exporter.ReadKernelMatchBusIds().Contains(busId, StringComparer.Ordinal))
                    {
                        _ownedBusIds.Remove(busId);
                    }
                    if (preEval is not null)
                    {
                        _lastEvaluations[busId] = preEval;
                    }
                    else
                    {
                        _lastEvaluations.Remove(busId);
                    }
                    _identityStore.SaveOwnedBusIds(_ownedBusIds);
                    PublishSnapshotsLocked();
                }
                finally
                {
                    _stateLock.Release();
                }
                continue;
            }

            var bound = _exporter.BindDevice(busId);

            // Post-bind revalidation: if the device hot-swapped during kernel unbind/bind, unbind immediately
            // outside _stateLock so a denied replacement is never published in _availableDescriptorsSnapshot.
            PhysicalUsbDevice? postLive = null;
            HubPolicyEvaluation? postEval = null;
            bool swappedAfterBind = false;
            if (bound.IsSuccess)
            {
                postLive = _exporter.EnumeratePhysicalDevice(busId);
                postEval = postLive is not null ? HubPolicyEngine.Evaluate(postLive, rules) : null;
                bool leasedAfterBind = postLive is not null &&
                    (_gamepadLeaseCoordinator?.IsUsbDeviceClaimedByGamepadLease(postLive.HardwareId, postLive.SerialNumber) ?? false);
                if (postLive is null ||
                    !SamePhysicalIdentity(postLive, expected) ||
                    postEval is null ||
                    !postEval.IsAllowed ||
                    leasedAfterBind)
                {
                    swappedAfterBind = true;
                    _exporter.RequestKernelDisconnect(busId);
                    _exporter.UnbindDevice(busId);
                }
            }

            await _stateLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (!bound.IsSuccess)
                {
                    // Never adopt an externally registered bus ID when LinuxUsbIpHostExporter refused takeover.
                    if (string.Equals(bound.ErrorCode, "EXTERNAL_DEVICE_BOUND", StringComparison.Ordinal) ||
                        !_exporter.ReadKernelMatchBusIds().Contains(busId, StringComparer.Ordinal))
                    {
                        _ownedBusIds.Remove(busId);
                    }
                    _identityStore.SaveOwnedBusIds(_ownedBusIds);
                    continue;
                }

                if (swappedAfterBind)
                {
                    if (!_exporter.ReadKernelMatchBusIds().Contains(busId, StringComparer.Ordinal))
                    {
                        _ownedBusIds.Remove(busId);
                    }
                    if (postEval is not null)
                    {
                        _lastEvaluations[busId] = postEval;
                    }
                    else
                    {
                        _lastEvaluations.Remove(busId);
                    }
                    _identityStore.SaveOwnedBusIds(_ownedBusIds);
                    PublishSnapshotsLocked();
                    continue;
                }

                var statusRes = _exporter.ReadKernelDeviceStatus(busId);
                var kStatus = statusRes.IsSuccess ? statusRes.Value : LinuxUsbIpKernelStatus.Available;
                var initialState = HubKernelStateEngine.ReconcileStartup(busId, kStatus, GetMonotonicMs());
                _kernelStates[busId] = initialState;
                if (initialState.Status == KernelDeviceStatus.Reclaiming)
                {
                    EtherBusLog.HubStartupOrphanDetected(_logger, busId);
                    _exporter.RequestKernelDisconnect(busId);
                }
                else if (initialState.Status == KernelDeviceStatus.Error)
                {
                    _telemetry?.RecordHubQuarantine("startup_error");
                }
                PublishSnapshotsLocked();
            }
            finally
            {
                _stateLock.Release();
            }
        }

        double reconcileMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
        span?.SetTag("etherbus.bound_count", Volatile.Read(ref _boundDeviceCount));
        _telemetry?.RecordHubReconcileDuration(trigger, reconcileMs);
    }

    private static bool SamePhysicalIdentity(PhysicalUsbDevice a, PhysicalUsbDevice b) =>
        string.Equals(a.VendorId, b.VendorId, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.ProductId, b.ProductId, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.SerialNumber, b.SerialNumber, StringComparison.Ordinal) &&
        string.Equals(a.CanonicalSysfsPath, b.CanonicalSysfsPath, StringComparison.Ordinal) &&
        a.DeviceClass == b.DeviceClass &&
        a.InterfaceClasses.SequenceEqual(b.InterfaceClasses);

    private List<PhysicalUsbDevice> PrepareReconcileLocked()
    {
        var devices = _exporter.EnumeratePhysicalDevices();
        var evaluations = HubPolicyEngine.EvaluateBatch(devices, _config.AllowlistRules ?? []);

        _lastEvaluations.Clear();
        var currentlyAllowed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var eval in evaluations)
        {
            _lastEvaluations[eval.Device.BusId] = eval;
            string policyTag = eval.Outcome switch
            {
                HubPolicyOutcome.Allowed => "allowed",
                HubPolicyOutcome.DeniedMassStorage => "denied_mass_storage",
                HubPolicyOutcome.ExcludedInvariant => "excluded_invariant",
                _ => "denied_default"
            };
            _telemetry?.RecordHubPolicyEvaluation(policyTag);
            if (eval.IsAllowed)
            {
                // Mutual exclusion with Linux evdev gamepad sender: yield non-busy USB gamepads back to native
                // Linux input drivers when leased for gamepad streaming, without disrupting Active/Attaching raw USB sessions.
                bool claimedForGamepad = _gamepadLeaseCoordinator?.IsUsbDeviceClaimedByGamepadLease(
                    eval.Device.HardwareId, eval.Device.SerialNumber) ?? false;
                bool rawUsbBusy = _kernelStates.TryGetValue(eval.Device.BusId, out var existingState) &&
                    existingState.Status is KernelDeviceStatus.Active or KernelDeviceStatus.Attaching;

                if (!claimedForGamepad || rawUsbBusy)
                {
                    currentlyAllowed.Add(eval.Device.BusId);
                }
            }
        }

        // Clean up stale match_busid registrations for EtherBus-owned bus IDs that unplugged or became denied.
        var kernelMatches = _exporter.ReadKernelMatchBusIds();
        var cleanup = HubKernelStateEngine.PlanMatchBusIdCleanup(kernelMatches, _ownedBusIds, currentlyAllowed);
        foreach (string staleBusId in cleanup.BusIdsToRemove)
        {
            _exporter.RequestKernelDisconnect(staleBusId);
            var unbound = _exporter.UnbindDevice(staleBusId);
            _kernelStates.Remove(staleBusId);
            if (unbound.IsSuccess)
            {
                _ownedBusIds.Remove(staleBusId);
            }
            else if (unbound.ErrorCode != "MATCH_BUSID_STILL_PRESENT")
            {
                EtherBusLog.HubCleanupRetainingOwnership(_logger, staleBusId, unbound.ErrorMessage);
            }
        }

        // Bind newly allowed devices (or adopt already-bound EtherBus-owned devices after a daemon crash)
        // while enforcing mainline Linux MAX_BUSID <= 16.
        var currentMatches = new HashSet<string>(_exporter.ReadKernelMatchBusIds(), StringComparer.Ordinal);

        // Prune retained ownership entries that are no longer present in kernel match_busid, active kernel
        // states, or currently allowed devices so a future external registration at that port is never adopted.
        if (_exporter.IsHostDriverAvailable(out _))
        {
            foreach (string? ownedBusId in _ownedBusIds.ToArray())
            {
                if (!currentMatches.Contains(ownedBusId) &&
                    !_kernelStates.ContainsKey(ownedBusId) &&
                    !currentlyAllowed.Contains(ownedBusId))
                {
                    _ownedBusIds.Remove(ownedBusId);
                }
            }
        }

        // Prioritize non-storage peripherals ahead of Mass Storage devices so a slow SCSI unbind
        // on a storage drive never delays serial/HID/gamepad binding.
        var devicesToBind = new List<PhysicalUsbDevice>();
        bool capacityHit = false;
        foreach (string busId in currentlyAllowed
            .OrderBy(id => _lastEvaluations.TryGetValue(id, out var ev) && ev.Device.HasMassStorageClass ? 1 : 0)
            .ThenBy(id => id, StringComparer.Ordinal))
        {
            if (_kernelStates.ContainsKey(busId))
            {
                continue;
            }

            // Never silently take over a bus ID already registered externally in match_busid.
            if (currentMatches.Contains(busId) && !_ownedBusIds.Contains(busId))
            {
                EtherBusLog.HubSkippingExternalBusId(_logger, busId);
                continue;
            }

            // If EtherBus already owned busId before a crash/restart and the kernel still has it bound,
            // adopt it directly into _kernelStates so startup orphan reconciliation can tear down Used sessions.
            if (_ownedBusIds.Contains(busId))
            {
                var existingStatus = _exporter.ReadKernelDeviceStatus(busId);
                if (existingStatus.IsSuccess)
                {
                    var adopted = HubKernelStateEngine.ReconcileStartup(busId, existingStatus.Value, GetMonotonicMs());
                    _kernelStates[busId] = adopted;
                    if (adopted.Status == KernelDeviceStatus.Reclaiming)
                    {
                        EtherBusLog.HubAdoptedOrphanSession(_logger, busId);
                        _exporter.RequestKernelDisconnect(busId);
                    }
                    else if (adopted.Status == KernelDeviceStatus.Available)
                    {
                        _exporter.EnsureDeviceConfigured(busId);
                    }
                    else if (adopted.Status == KernelDeviceStatus.Error)
                    {
                        _telemetry?.RecordHubQuarantine("startup_error");
                    }
                    continue;
                }
            }

            if (!currentMatches.Contains(busId) &&
                !HubKernelStateEngine.CanBindAnotherDevice(currentMatches, _config.MaxBoundDevices))
            {
                capacityHit = true;
                var capacity = HubKernelStateEngine.ClassifyCapacity(
                    _exporter.TryReadKernelMatchBusIds(out var tableNow) ? tableNow : null,
                    _ownedBusIds,
                    _lastEvaluations.Keys.ToHashSet(StringComparer.Ordinal),
                    _config.MaxBoundDevices);
                if (_lastCapacitySignature != capacity.Signature)
                {
                    _lastCapacitySignature = capacity.Signature;
                    EtherBusLog.HubMaxBoundDevicesReached(_logger, busId, _config.MaxBoundDevices, capacity.Describe());
                }
                continue;
            }

            // Write-ahead ownership persistence so a crash mid-bind still knows EtherBus owns busId on restart.
            _ownedBusIds.Add(busId);
            currentMatches.Add(busId);
            devicesToBind.Add(_lastEvaluations[busId].Device);
        }

        if (!capacityHit)
        {
            _lastCapacitySignature = null;
        }

        // Reconcile active/reclaiming devices against live kernel usbip_status.
        long nowMs = GetMonotonicMs();
        foreach (var (busId, state) in _kernelStates.ToArray())
        {
            var observed = _exporter.ReadKernelDeviceStatus(busId);
            if (!observed.IsSuccess)
            {
                _exporter.RemoveMatchBusId(busId);
                if (!_exporter.ReadKernelMatchBusIds().Contains(busId, StringComparer.Ordinal))
                {
                    _ownedBusIds.Remove(busId);
                }

                _kernelStates.Remove(busId);
                continue;
            }

            var next = HubKernelStateEngine.ReconcileKernelStatus(
                state, observed.Value, nowMs, _config.ReclaimTimeoutSeconds);
            if (next != state)
            {
                if (state.Status == KernelDeviceStatus.Active && next.Status != KernelDeviceStatus.Active)
                {
                    double sessionMs = Math.Max(0.0, nowMs - state.StateEnteredMonotonicMs);
                    string sessionOutcome = next.Status == KernelDeviceStatus.Available ? "released" : "kernel_error";
                    _telemetry?.RecordHubSessionDuration(sessionOutcome, sessionMs);
                }

                if (state.Status == KernelDeviceStatus.Reclaiming)
                {
                    double reclaimMs = Math.Max(0.0, nowMs - state.StateEnteredMonotonicMs);
                    string reclaimOutcome = next.Status == KernelDeviceStatus.Available
                        ? "available"
                        : observed.Value == LinuxUsbIpKernelStatus.Error
                            ? "kernel_error"
                            : "timeout_quarantined";
                    string sessionCorrId = _sessionCorrelationIds.Remove(busId, out string? trackedCorrId)
                        ? trackedCorrId
                        : CorrelationIdPolicy.GenerateInternal();
                    _telemetry?.RecordHubReclaim(reclaimOutcome, reclaimMs);
                    EtherBusEventSource.Log.HubReclaimCompleted(sessionCorrId, reclaimOutcome, reclaimMs);
                }
                else if (next.Status == KernelDeviceStatus.Available)
                {
                    _sessionCorrelationIds.Remove(busId);
                }

                if (state.Status != KernelDeviceStatus.Error && next.Status == KernelDeviceStatus.Error)
                {
                    string qReason = observed.Value == LinuxUsbIpKernelStatus.Error
                        ? "kernel_error"
                        : "reclaim_timeout";
                    _telemetry?.RecordHubQuarantine(qReason);
                }

                EtherBusLog.HubKernelStateChanged(_logger, busId, state.Status, next.Status, next.LastError ?? "ok");
                _kernelStates[busId] = next;
            }

            if (next.Status == KernelDeviceStatus.Available)
            {
                _exporter.EnsureDeviceConfigured(busId);
            }
        }

        _identityStore.SaveOwnedBusIds(_ownedBusIds);
        PublishSnapshotsLocked();
        return devicesToBind;
    }

    private void PublishSnapshotsLocked()
    {
        Volatile.Write(ref _boundDeviceCount, _kernelStates.Count);
        Volatile.Write(ref _activeAttachCount, _kernelStates.Values.Count(s => s.Status == KernelDeviceStatus.Active));

        _deviceSummariesSnapshot = [.. _lastEvaluations.Values
            .OrderBy(e => e.Device.BusId, StringComparer.Ordinal)
            .Select(e =>
            {
                _kernelStates.TryGetValue(e.Device.BusId, out var kState);
                return new HubExportedDeviceSummary(
                    BusId: e.Device.BusId,
                    VendorId: e.Device.VendorId,
                    ProductId: e.Device.ProductId,
                    Description: e.MatchedRule?.Label ?? e.Device.Description,
                    KernelStatus: kState?.Status.ToString() ?? "Unbound",
                    ActiveRemoteIp: kState?.ActiveRemoteIp,
                    PolicyOutcome: e.Outcome.ToString(),
                    RuleId: e.MatchedRule?.Id,
                    ControllerPath: e.Device.ControllerPath,
                    PortChain: e.Device.PortChain);
            })];

        var descriptors = new List<UsbIpDeviceWireDescriptor>();
        foreach (var (busId, state) in _kernelStates)
        {
            if (state.Status != KernelDeviceStatus.Available)
            {
                continue;
            }

            var desc = _exporter.ReadWireDescriptor(busId);
            if (desc.IsSuccess)
            {
                descriptors.Add(desc.Value!);
            }
        }
        _availableDescriptorsSnapshot = [.. descriptors];
    }

    private UsbIpDeviceWireDescriptor[] ListAvailableWireDescriptors() => _availableDescriptorsSnapshot;

    internal async Task<UsbIpImportOutcome> ImportDeviceAsync(
        string busId, string remoteIp, Socket acceptedSocket, CancellationToken ct)
    {
        var validated = DeviceLifecycleEngine.ValidateBusId(busId);
        if (!validated.IsSuccess)
        {
            return new UsbIpImportOutcome(
                Result<UsbIpDeviceWireDescriptor>.Fail(validated.ErrorCode, validated.ErrorMessage));
        }

        busId = validated.Value!;
        KernelExportState attachingState;
        UsbIpDeviceWireDescriptor descriptor;
        PhysicalUsbDevice validatedDevice;

        // Phase 1: Validate live policy, claim Attaching state, and snapshot the wire descriptor under _stateLock.
        await _stateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_kernelStates.TryGetValue(busId, out var current))
            {
                return new UsbIpImportOutcome(
                    Result<UsbIpDeviceWireDescriptor>.Fail("DEVICE_NOT_EXPORTED", $"Device '{busId}' is not exported."));
            }

            // Revalidate live physical USB device identity + policy immediately before import to close device-swap races.
            var liveDevice = _exporter.EnumeratePhysicalDevice(busId);
            if (liveDevice is null)
            {
                return new UsbIpImportOutcome(
                    Result<UsbIpDeviceWireDescriptor>.Fail("DEVICE_GONE", $"Device '{busId}' is no longer present."));
            }

            var liveEval = HubPolicyEngine.Evaluate(liveDevice, _config.AllowlistRules ?? []);
            if (!liveEval.IsAllowed)
            {
                EtherBusLog.HubBlockedSwappedDeviceImport(_logger, busId, liveEval.Outcome, liveEval.Reason);
                _exporter.RequestKernelDisconnect(busId);
                if (_exporter.UnbindDevice(busId).IsSuccess)
                {
                    _ownedBusIds.Remove(busId);
                }

                _kernelStates.Remove(busId);
                PublishSnapshotsLocked();
                return new UsbIpImportOutcome(
                    Result<UsbIpDeviceWireDescriptor>.Fail("DEVICE_POLICY_DENIED", liveEval.Reason));
            }

            if (_gamepadLeaseCoordinator?.IsUsbDeviceClaimedByGamepadLease(liveDevice.HardwareId, liveDevice.SerialNumber) ?? false)
            {
                return new UsbIpImportOutcome(
                    Result<UsbIpDeviceWireDescriptor>.Fail(
                        "DEVICE_LEASED_FOR_GAMEPAD",
                        $"Device '{busId}' is currently leased for gamepad streaming."));
            }

            var kernelNow = _exporter.ReadKernelDeviceStatus(busId);
            if (!kernelNow.IsSuccess || kernelNow.Value != LinuxUsbIpKernelStatus.Available)
            {
                return new UsbIpImportOutcome(
                    Result<UsbIpDeviceWireDescriptor>.Fail("KERNEL_NOT_AVAILABLE", $"Kernel usbip_status for '{busId}' is not Available."));
            }

            var attaching = HubKernelStateEngine.BeginAttach(current, remoteIp, GetMonotonicMs());
            if (!attaching.IsSuccess)
            {
                return new UsbIpImportOutcome(
                    Result<UsbIpDeviceWireDescriptor>.Fail(attaching.ErrorCode, attaching.ErrorMessage));
            }

            var desc = _exporter.ReadWireDescriptor(busId);
            if (!desc.IsSuccess)
            {
                return new UsbIpImportOutcome(desc);
            }

            attachingState = attaching.Value!;
            descriptor = desc.Value!;
            validatedDevice = liveDevice;
            _kernelStates[busId] = attachingState;
            PublishSnapshotsLocked();
        }
        finally
        {
            _stateLock.Release();
        }

        // Phase 2: Send OP_REP_IMPORT outside _stateLock so slow/stalled clients never block reconciliation or sibling imports.
        byte[] replyBytes = LinuxUsbIpHostListener.BuildImportReplySuccess(descriptor);
        try
        {
            await LinuxUsbIpHostListener.SendAllAsync(acceptedSocket, replyBytes, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Kernel never received usbip_sockfd; return to Available if kernel agrees, else Reclaiming.
            await _stateLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (_kernelStates.TryGetValue(busId, out var currentAfterFail) && currentAfterFail == attachingState)
                {
                    var kernelAfterFail = _exporter.ReadKernelDeviceStatus(busId);
                    if (kernelAfterFail.IsSuccess && kernelAfterFail.Value == LinuxUsbIpKernelStatus.Available)
                    {
                        _kernelStates[busId] = new KernelExportState(busId, KernelDeviceStatus.Available, null, GetMonotonicMs());
                    }
                    else
                    {
                        _kernelStates[busId] = HubKernelStateEngine.BeginReclaim(attachingState, GetMonotonicMs(), ex.Message);
                        _exporter.RequestKernelDisconnect(busId);
                    }
                    PublishSnapshotsLocked();
                    _hotplugSignals.Writer.TryWrite(true);
                }
            }
            finally
            {
                _stateLock.Release();
            }

            if (ex is OperationCanceledException)
            {
                throw;
            }

            return new UsbIpImportOutcome(
                Result<UsbIpDeviceWireDescriptor>.Fail("IMPORT_IO_ERROR", ex.Message),
                ReplyAlreadySent: true);
        }

        // Phase 3: Re-acquire _stateLock, check deadline/cancellation, re-verify live device identity/generation/policy
        // to close TOCTOU device-swap races (including serial-less identical devices via BusNum/DevNum),
        // and hand off the socket fd to mainline kernel usbip-host with exception-safe rollback.
        await _stateLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        bool handoffAttempted = false;
        try
        {
            if (!_kernelStates.TryGetValue(busId, out var currentAfterSend) || currentAfterSend != attachingState)
            {
                return new UsbIpImportOutcome(
                    Result<UsbIpDeviceWireDescriptor>.Fail("DEVICE_STATE_CHANGED", $"Device '{busId}' state changed during import handshake."),
                    ReplyAlreadySent: true);
            }

            if (ct.IsCancellationRequested)
            {
                RollbackAttachingLocked(busId, attachingState, handoffAttempted: false, "Import handshake timed out or cancelled before kernel handoff.");
                ct.ThrowIfCancellationRequested();
            }

            var liveAfterSend = _exporter.EnumeratePhysicalDevice(busId);
            if (liveAfterSend is null)
            {
                _kernelStates.Remove(busId);
                PublishSnapshotsLocked();
                _hotplugSignals.Writer.TryWrite(true);
                return new UsbIpImportOutcome(
                    Result<UsbIpDeviceWireDescriptor>.Fail("DEVICE_GONE", $"Device '{busId}' disappeared during import handshake."),
                    ReplyAlreadySent: true);
            }

            var postDesc = _exporter.ReadWireDescriptor(busId);
            bool generationUnchanged = postDesc.IsSuccess &&
                descriptor.BusNum > 0 &&
                descriptor.DevNum > 0 &&
                postDesc.Value!.BusNum == descriptor.BusNum &&
                postDesc.Value!.DevNum == descriptor.DevNum;
            bool identityUnchanged = generationUnchanged &&
                string.Equals(liveAfterSend.VendorId, validatedDevice.VendorId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(liveAfterSend.ProductId, validatedDevice.ProductId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(liveAfterSend.SerialNumber, validatedDevice.SerialNumber, StringComparison.Ordinal) &&
                string.Equals(liveAfterSend.CanonicalSysfsPath, validatedDevice.CanonicalSysfsPath, StringComparison.Ordinal) &&
                liveAfterSend.DeviceClass == validatedDevice.DeviceClass &&
                liveAfterSend.InterfaceClasses.SequenceEqual(validatedDevice.InterfaceClasses);
            var postSendEval = HubPolicyEngine.Evaluate(liveAfterSend, _config.AllowlistRules ?? []);
            if (!identityUnchanged || !postSendEval.IsAllowed)
            {
                EtherBusLog.HubBlockedSwappedDeviceImport(_logger, busId, postSendEval.Outcome,
                    identityUnchanged ? postSendEval.Reason : "Physical USB device or kernel devnum changed during import handshake.");
                _exporter.RequestKernelDisconnect(busId);
                if (_exporter.UnbindDevice(busId).IsSuccess)
                {
                    _ownedBusIds.Remove(busId);
                }

                _kernelStates.Remove(busId);
                PublishSnapshotsLocked();
                _hotplugSignals.Writer.TryWrite(true);
                return new UsbIpImportOutcome(
                    Result<UsbIpDeviceWireDescriptor>.Fail("DEVICE_POLICY_DENIED", "Physical USB device changed or became denied during import handshake."),
                    ReplyAlreadySent: true);
            }

            var kernelBeforeHandoff = _exporter.ReadKernelDeviceStatus(busId);
            if (!kernelBeforeHandoff.IsSuccess || kernelBeforeHandoff.Value != LinuxUsbIpKernelStatus.Available)
            {
                RollbackAttachingLocked(busId, attachingState, handoffAttempted: true, "Kernel usbip_status left Available before handoff.");
                return new UsbIpImportOutcome(
                    Result<UsbIpDeviceWireDescriptor>.Fail("KERNEL_NOT_AVAILABLE", $"Kernel usbip_status for '{busId}' is no longer Available."),
                    ReplyAlreadySent: true);
            }

            if (ct.IsCancellationRequested)
            {
                RollbackAttachingLocked(busId, attachingState, handoffAttempted: false, "Import handshake timed out or cancelled before kernel handoff.");
                ct.ThrowIfCancellationRequested();
            }

            handoffAttempted = true;
            var handoff = _exporter.HandoffSocketToKernel(busId, acceptedSocket);
            if (!handoff.IsSuccess)
            {
                RollbackAttachingLocked(busId, attachingState, handoffAttempted: true, handoff.ErrorMessage);
                return new UsbIpImportOutcome(
                    Result<UsbIpDeviceWireDescriptor>.Fail(handoff.ErrorCode, handoff.ErrorMessage),
                    ReplyAlreadySent: true);
            }

            var active = HubKernelStateEngine.CompleteAttach(attachingState, GetMonotonicMs());
            _kernelStates[busId] = active.Value!;
            string? corrId = Activity.Current?.GetTagItem("etherbus.correlation_id") as string;
            if (!string.IsNullOrEmpty(corrId))
            {
                _sessionCorrelationIds[busId] = corrId;
            }
            PublishSnapshotsLocked();
            _hotplugSignals.Writer.TryWrite(true);
            return new UsbIpImportOutcome(Result<UsbIpDeviceWireDescriptor>.Ok(descriptor), ReplyAlreadySent: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            RollbackAttachingLocked(busId, attachingState, handoffAttempted, ex.Message);
            return new UsbIpImportOutcome(
                Result<UsbIpDeviceWireDescriptor>.Fail("IMPORT_HANDOFF_EXCEPTION", ex.Message),
                ReplyAlreadySent: true);
        }
        finally
        {
            _stateLock.Release();
        }
    }

    private void RollbackAttachingLocked(string busId, KernelExportState attachingState, bool handoffAttempted, string reason)
    {
        if (!_kernelStates.TryGetValue(busId, out var current) || current != attachingState)
        {
            return;
        }

        if (!handoffAttempted)
        {
            var kernelStatus = _exporter.ReadKernelDeviceStatus(busId);
            if (kernelStatus.IsSuccess && kernelStatus.Value == LinuxUsbIpKernelStatus.Available)
            {
                _kernelStates[busId] = new KernelExportState(busId, KernelDeviceStatus.Available, null, GetMonotonicMs());
                PublishSnapshotsLocked();
                _hotplugSignals.Writer.TryWrite(true);
                return;
            }
        }

        _kernelStates[busId] = HubKernelStateEngine.BeginReclaim(attachingState, GetMonotonicMs(), reason);
        _exporter.RequestKernelDisconnect(busId);
        PublishSnapshotsLocked();
        _hotplugSignals.Writer.TryWrite(true);
    }

    private long GetMonotonicMs() =>
        (long)(_timeProvider.GetTimestamp() * 1000.0 / _timeProvider.TimestampFrequency);
}
