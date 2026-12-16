using System.Net.Sockets;
using System.Threading.Channels;
using EtherBus.Core;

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
    int ActiveAttachCount);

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
    TimeProvider? timeProvider = null) : BackgroundService
{
    private readonly ILogger<HubHostWorker> _logger = logger;
    private readonly ILoggerFactory _loggerFactory = loggerFactory;
    private readonly HubConfigurationLoader _configLoader = configLoader;
    private readonly IUsbHostExporter _exporter = exporter;
    private readonly HubIdentityStore _identityStore = identityStore;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly SemaphoreSlim _stateLock = new(1, 1);

    private readonly Dictionary<string, KernelExportState> _kernelStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HubPolicyEvaluation> _lastEvaluations = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ownedBusIds = new(StringComparer.Ordinal);
    private readonly Channel<bool> _hotplugSignals = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
    private LinuxUsbUeventMonitor? _ueventMonitor;

    private volatile HubExportedDeviceSummary[] _deviceSummariesSnapshot = [];
    private volatile UsbIpDeviceWireDescriptor[] _availableDescriptorsSnapshot = [];
    private volatile HubConfiguration _config = HubConfiguration.DefaultClient;
    private HubControlPlaneServer? _controlServer;
    private volatile string? _configurationError;
    private volatile bool _hostActive;
    private int _boundDeviceCount;
    private int _activeAttachCount;

    public HubConfiguration CurrentConfiguration => _config;
    public string? ConfigurationError => _configurationError;

    public HubStatusSnapshot GetStatusSnapshot()
    {
        bool driverReady = _exporter.IsHostDriverAvailable(out string? driverStatus);
        var cfg = _config;
        bool active = _hostActive;
        return new HubStatusSnapshot(
            Role: cfg.Role,
            HostActive: active,
            DriverReady: driverReady,
            DriverStatus: driverStatus,
            ConfigurationError: _configurationError,
            ServerFingerprint: active ? _identityStore.GetServerFingerprint() : string.Empty,
            BindAddresses: cfg.BindAddresses ?? [],
            MaxBoundDevices: cfg.MaxBoundDevices,
            BoundDeviceCount: Volatile.Read(ref _boundDeviceCount),
            ActiveAttachCount: Volatile.Read(ref _activeAttachCount));
    }

    public IReadOnlyList<HubExportedDeviceSummary> GetDeviceSummaries() => _deviceSummariesSnapshot;

    public Result<(string SixDigitCode, string ServerFingerprint, int TtlSeconds)> CreatePairingCode(int ttlSeconds = HubPairingCode.DefaultTtlSeconds)
    {
        if (!_hostActive || _controlServer is null)
        {
            return Result<(string, string, int)>.Fail("HUB_NOT_ACTIVE", "Host role is not active on this node.");
        }

        return _controlServer.CreatePairingCode(ttlSeconds);
    }

    public IReadOnlyList<HubPairedClientSummary> ListPairedClients() => _identityStore.ListClients();

    public Result<bool> RevokePairedClient(string clientId) =>
        _identityStore.RevokeClient(clientId)
            ? Result<bool>.Ok(true)
            : Result<bool>.Fail("PEER_NOT_FOUND", $"Paired client '{clientId}' was not found.");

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
            _logger.LogInformation("Administrator initiated kernel detach for {BusId}; entering Reclaiming state.", validated.Value);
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
            _configurationError = $"{loaded.ErrorCode}: {loaded.ErrorMessage}";
            _logger.LogError("Hub host role refused to start due to invalid configuration: {Error}", _configurationError);
            CleanupPersistedOrphansWhenInactive();
            return;
        }

        _config = loaded.Value!;
        if (_config.Role == NodeRole.Client)
        {
            CleanupPersistedOrphansWhenInactive();
            _logger.LogInformation("EtherBus node role is Client; host exporter is inactive.");
            return;
        }

        if (!_exporter.IsHostDriverAvailable(out string? diagnostic))
        {
            _configurationError = diagnostic;
            _logger.LogError("EtherBus node role is {Role}, but Linux host driver is unavailable: {Diagnostic}", _config.Role, diagnostic);
            return;
        }

        await ReconcileStartupAsync(stoppingToken).ConfigureAwait(false);

        _controlServer = new HubControlPlaneServer(
            _loggerFactory.CreateLogger<HubControlPlaneServer>(),
            _identityStore,
            _config,
            GetDeviceSummaries,
            _timeProvider);

        var dataListener = new LinuxUsbIpHostListener(
            _loggerFactory.CreateLogger<LinuxUsbIpHostListener>(),
            _config,
            ListAvailableWireDescriptors,
            ImportDeviceAsync);

        _hostActive = true;
        _logger.LogInformation("EtherBus Linux USB/IP Host active (Role={Role}, MaxBoundDevices={Max}, Cert={Fingerprint}).",
            _config.Role, _config.MaxBoundDevices, _identityStore.GetServerFingerprint());

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        _ueventMonitor = new LinuxUsbUeventMonitor(_loggerFactory.CreateLogger<LinuxUsbUeventMonitor>());
        var ueventTask = _ueventMonitor.RunAsync(() => _hotplugSignals.Writer.TryWrite(true), linkedCts.Token);
        var controlTask = _controlServer.RunAsync(linkedCts.Token);
        var dataTask = dataListener.RunAsync(linkedCts.Token);
        var reconcileTask = RunReconcileLoopAsync(linkedCts.Token);

        try
        {
            var finished = await Task.WhenAny(controlTask, dataTask, reconcileTask).ConfigureAwait(false);
            if (!stoppingToken.IsCancellationRequested)
            {
                _configurationError = finished.IsFaulted
                    ? $"Hub listener terminated unexpectedly: {finished.Exception?.GetBaseException().Message}"
                    : "Hub listener exited unexpectedly.";
                _logger.LogError("Hub host listener exited early; cancelling sibling tasks. {Error}", _configurationError);
            }
            await linkedCts.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(controlTask, dataTask, reconcileTask, ueventTask).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex) { _logger.LogError(ex, "Hub host task terminated with error."); }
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

        _logger.LogWarning("Found {Count} persisted EtherBus-owned bus ID(s) while host role is inactive; releasing them cleanly.", persisted.Count);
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

    internal async Task ReconcileStartupAsync(CancellationToken ct)
    {
        await _stateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (string owned in _identityStore.LoadOwnedBusIds())
            {
                _ownedBusIds.Add(owned);
            }

            ReconcileLocked();

            // Tear down any orphaned EtherBus-owned kernel sessions left over from a prior crash/restart.
            foreach (var (busId, _) in _kernelStates.ToArray())
            {
                var kernelStatus = _exporter.ReadKernelDeviceStatus(busId);
                if (!kernelStatus.IsSuccess)
                {
                    continue;
                }

                var reconciled = HubKernelStateEngine.ReconcileStartup(busId, kernelStatus.Value, GetMonotonicMs());
                _kernelStates[busId] = reconciled;
                if (reconciled.Status == KernelDeviceStatus.Reclaiming)
                {
                    _logger.LogWarning("Detected orphaned kernel session on {BusId} at startup; writing -1 to usbip_sockfd.", busId);
                    _exporter.RequestKernelDisconnect(busId);
                }
            }
        }
        finally
        {
            _stateLock.Release();
        }
    }

    private async Task RunReconcileLoopAsync(CancellationToken ct)
    {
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

                await _stateLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    ReconcileLocked();
                }
                finally
                {
                    _stateLock.Release();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Hub reconcile pass encountered an error.");
            }
        }
    }

    private void ReconcileLocked()
    {
        var devices = _exporter.EnumeratePhysicalDevices();
        var evaluations = HubPolicyEngine.EvaluateBatch(devices, _config.AllowlistRules ?? []);

        _lastEvaluations.Clear();
        var currentlyAllowed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var eval in evaluations)
        {
            _lastEvaluations[eval.Device.BusId] = eval;
            if (eval.IsAllowed)
            {
                currentlyAllowed.Add(eval.Device.BusId);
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
                _logger.LogWarning("Retaining ownership of {BusId} to retry failed cleanup: {Error}", staleBusId, unbound.ErrorMessage);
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
        foreach (string busId in currentlyAllowed)
        {
            if (_kernelStates.ContainsKey(busId))
            {
                continue;
            }

            // Never silently take over a bus ID already registered externally in match_busid.
            if (currentMatches.Contains(busId) && !_ownedBusIds.Contains(busId))
            {
                _logger.LogWarning("Skipping {BusId}: already bound/registered externally in match_busid.", busId);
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
                        _logger.LogWarning("Adopted orphaned EtherBus-owned kernel session on {BusId}; writing -1 to usbip_sockfd.", busId);
                        _exporter.RequestKernelDisconnect(busId);
                    }
                    continue;
                }
            }

            if (!currentMatches.Contains(busId) &&
                !HubKernelStateEngine.CanBindAnotherDevice(currentMatches, _config.MaxBoundDevices))
            {
                _logger.LogWarning("Cannot bind {BusId}: reached maxBoundDevices cap ({Max}, mainline Linux MAX_BUSID=16).",
                    busId, _config.MaxBoundDevices);
                continue;
            }

            // Write-ahead ownership persistence so a crash mid-bind still knows EtherBus owns busId on restart.
            _ownedBusIds.Add(busId);
            _identityStore.SaveOwnedBusIds(_ownedBusIds);

            var bound = _exporter.BindDevice(busId);
            if (!bound.IsSuccess)
            {
                if (!currentMatches.Contains(busId))
                {
                    _ownedBusIds.Remove(busId);
                }

                continue;
            }

            currentMatches.Add(busId);
            var statusRes = _exporter.ReadKernelDeviceStatus(busId);
            var kStatus = statusRes.IsSuccess ? statusRes.Value : LinuxUsbIpKernelStatus.Available;
            _kernelStates[busId] = HubKernelStateEngine.ReconcileStartup(busId, kStatus, GetMonotonicMs());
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
                _logger.LogInformation("Kernel state for {BusId}: {Prev} -> {Next} ({Error})",
                    busId, state.Status, next.Status, next.LastError ?? "ok");
                _kernelStates[busId] = next;
            }
        }

        _identityStore.SaveOwnedBusIds(_ownedBusIds);
        PublishSnapshotsLocked();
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

    internal async Task<Result<UsbIpDeviceWireDescriptor>> ImportDeviceAsync(
        string busId, string remoteIp, Socket acceptedSocket, CancellationToken ct)
    {
        var validated = DeviceLifecycleEngine.ValidateBusId(busId);
        if (!validated.IsSuccess)
        {
            return Result<UsbIpDeviceWireDescriptor>.Fail(validated.ErrorCode, validated.ErrorMessage);
        }

        busId = validated.Value!;

        await _stateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_kernelStates.TryGetValue(busId, out var current))
            {
                return Result<UsbIpDeviceWireDescriptor>.Fail("DEVICE_NOT_EXPORTED", $"Device '{busId}' is not exported.");
            }

            // Revalidate live physical USB device identity + policy immediately before import to close device-swap races.
            var liveDevice = _exporter.EnumeratePhysicalDevices()
                .FirstOrDefault(d => string.Equals(d.BusId, busId, StringComparison.Ordinal));
            if (liveDevice is null)
            {
                return Result<UsbIpDeviceWireDescriptor>.Fail("DEVICE_GONE", $"Device '{busId}' is no longer present.");
            }

            var liveEval = HubPolicyEngine.Evaluate(liveDevice, _config.AllowlistRules ?? []);
            if (!liveEval.IsAllowed)
            {
                _logger.LogWarning("Blocked import of swapped/denied device at {BusId} ({Outcome}): {Reason}",
                    busId, liveEval.Outcome, liveEval.Reason);
                _exporter.RequestKernelDisconnect(busId);
                if (_exporter.UnbindDevice(busId).IsSuccess)
                {
                    _ownedBusIds.Remove(busId);
                }

                _kernelStates.Remove(busId);
                PublishSnapshotsLocked();
                return Result<UsbIpDeviceWireDescriptor>.Fail("DEVICE_POLICY_DENIED", liveEval.Reason);
            }

            var kernelNow = _exporter.ReadKernelDeviceStatus(busId);
            if (!kernelNow.IsSuccess || kernelNow.Value != LinuxUsbIpKernelStatus.Available)
            {
                return Result<UsbIpDeviceWireDescriptor>.Fail("KERNEL_NOT_AVAILABLE", $"Kernel usbip_status for '{busId}' is not Available.");
            }

            var attaching = HubKernelStateEngine.BeginAttach(current, remoteIp, GetMonotonicMs());
            if (!attaching.IsSuccess)
            {
                return Result<UsbIpDeviceWireDescriptor>.Fail(attaching.ErrorCode, attaching.ErrorMessage);
            }

            var desc = _exporter.ReadWireDescriptor(busId);
            if (!desc.IsSuccess)
            {
                return desc;
            }

            _kernelStates[busId] = attaching.Value!;
            PublishSnapshotsLocked();

            try
            {
                await LinuxUsbIpHostListener.SendAllAsync(
                    acceptedSocket,
                    LinuxUsbIpHostListener.BuildImportReplySuccess(desc.Value!),
                    ct).ConfigureAwait(false);

                var handoff = _exporter.HandoffSocketToKernel(busId, acceptedSocket);
                if (!handoff.IsSuccess)
                {
                    _kernelStates[busId] = HubKernelStateEngine.BeginReclaim(attaching.Value!, GetMonotonicMs(), handoff.ErrorMessage);
                    _exporter.RequestKernelDisconnect(busId);
                    PublishSnapshotsLocked();
                    _hotplugSignals.Writer.TryWrite(true);
                    return Result<UsbIpDeviceWireDescriptor>.Fail(handoff.ErrorCode, handoff.ErrorMessage);
                }

                var active = HubKernelStateEngine.CompleteAttach(attaching.Value!, GetMonotonicMs());
                _kernelStates[busId] = active.Value!;
                PublishSnapshotsLocked();
                _hotplugSignals.Writer.TryWrite(true);
                return desc;
            }
            catch (Exception ex)
            {
                // Roll back Attaching -> Reclaiming on ALL failures (including OperationCanceledException) so devices never wedge.
                _kernelStates[busId] = HubKernelStateEngine.BeginReclaim(attaching.Value!, GetMonotonicMs(), ex.Message);
                _exporter.RequestKernelDisconnect(busId);
                PublishSnapshotsLocked();
                _hotplugSignals.Writer.TryWrite(true);
                if (ex is OperationCanceledException)
                {
                    throw;
                }

                return Result<UsbIpDeviceWireDescriptor>.Fail("IMPORT_IO_ERROR", ex.Message);
            }
        }
        finally
        {
            _stateLock.Release();
        }
    }

    private long GetMonotonicMs() =>
        (long)(_timeProvider.GetTimestamp() * 1000.0 / _timeProvider.TimestampFrequency);
}
