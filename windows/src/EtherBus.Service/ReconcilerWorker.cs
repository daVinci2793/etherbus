using System.Diagnostics;
using System.Net.NetworkInformation;
using EtherBus.Core;
using EtherBus.Service.Observability;

namespace EtherBus.Service;

/// <summary>
/// Periodic background reconciler driving Sunshine stream handoff, sleep detach,
/// and fail-closed HardwareId auto-reconnect using pure DeviceLifecycleEngine rules.
/// </summary>
public sealed class ReconcilerWorker(
    ILogger<ReconcilerWorker> logger,
    NamedPipeIpcServer ipcServer,
    UsbIpBackend backend,
    Hub.HubHostWorker? hubWorker = null,
    EtherBusTelemetry? telemetry = null) : BackgroundService
{
    private readonly ILogger<ReconcilerWorker> _logger = logger;
    private readonly NamedPipeIpcServer _ipcServer = ipcServer;
    private readonly UsbIpBackend _backend = backend;
    private readonly Hub.HubHostWorker? _hubWorker = hubWorker;
    private readonly EtherBusTelemetry? _telemetry = telemetry;
    private string? _lastPortSnapshotErrorCode;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(4));
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            if (_hubWorker?.CurrentConfiguration.Role == NodeRole.Host)
            {
                continue;
            }

            try
            {
                await ReconcileOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                EtherBusLog.ReconcilerCycleError(_logger, ex);
            }
        }
    }

    internal async Task ReconcileOnceAsync(CancellationToken ct)
    {
        var snap = _ipcServer.BuildSnapshot();
        var cfg = snap.Config ?? new ServiceConfig();

        if (cfg.SunshineHandoff)
        {
            string[] procNames = [.. Process.GetProcesses().Select(p =>
            {
                try { return p.ProcessName; }
                catch { return string.Empty; }
                finally { p.Dispose(); }
            }).Where(n => n.Length > 0)];

            int[] udpPorts = GetActiveUdpPorts();
            string? provider = StreamDetection.DetectActiveStreamingProvider(procNames, udpPorts, cfg.SunshinePort);
            _ipcServer.SetStreamActive(provider is not null);
        }

        bool hasBoundSlots = cfg.GamepadSlots is { Count: > 0 };
        bool needsSleepDetach = snap.IsPowerSuspended && cfg.AutoDetachOnSleep;
        if ((!cfg.AutoConnectFavorites || snap.Favorites.Count == 0) && !hasBoundSlots && !needsSleepDetach)
        {
            await ProbeStaticPeersBoundedAsync(ct).ConfigureAwait(false);
            return;
        }

        var livePorts = await _backend.ListAttachedPortsAsync(ct).ConfigureAwait(false);
        if (!livePorts.IsSuccess)
        {
            using var errSpan = _telemetry?.StartReconcilerTick();
            errSpan?.SetTag("etherbus.outcome", "port_list_error");
            errSpan?.SetStatus(ActivityStatusCode.Error, livePorts.ErrorCode);
            // A persistent condition (for example a missing usbip tool) is logged when it appears or changes,
            // not on every tick, so flash-backed journals are not filled with identical lines.
            if (!string.Equals(_lastPortSnapshotErrorCode, livePorts.ErrorCode, StringComparison.Ordinal))
            {
                _lastPortSnapshotErrorCode = livePorts.ErrorCode;
                EtherBusLog.ReconcilerPortSnapshotUnknown(_logger, livePorts.ErrorCode, livePorts.ErrorMessage);
            }

            return;
        }

        _lastPortSnapshotErrorCode = null;

        var updatedSnap = _ipcServer.BuildSnapshot();
        var updatedCfg = updatedSnap.Config ?? cfg;
        var plan = DeviceLifecycleEngine.Reconcile(
            livePorts.Value!,
            updatedCfg.AutoConnectFavorites ? updatedSnap.Favorites : [],
            isStreamActive: updatedSnap.IsStreamActive,
            isPowerSuspended: updatedSnap.IsPowerSuspended && updatedCfg.AutoDetachOnSleep,
            persistentGamepadSlots: updatedCfg.GamepadSlots);

        // Emit a trace span only when the tick actually performs attach/detach work so idle polls never flood Tempo.
        using var tickSpan = (plan.PortsToDetach.Count > 0 || plan.FavoritesToAttach.Count > 0)
            ? _telemetry?.StartReconcilerTick()
            : null;
        tickSpan?.SetTag("etherbus.attached_count", livePorts.Value!.Count);
        tickSpan?.SetTag("etherbus.detached_count", plan.PortsToDetach.Count);
        tickSpan?.SetTag("etherbus.outcome", "ok");

        foreach (int port in plan.PortsToDetach)
        {
            EtherBusLog.ReconcilerDetachingPort(_logger, port);
            var detached = await _backend.DetachPortAsync(port, ct).ConfigureAwait(false);
            if (!detached.IsSuccess)
            {
                EtherBusLog.ReconcilerDetachFailed(_logger, port, detached.ErrorMessage);
            }
        }

        foreach (var fav in plan.FavoritesToAttach)
        {
            try
            {
                var hostRes = await _backend.QueryHostAsync(fav.ServerIp, ct).ConfigureAwait(false);
                if (!hostRes.IsSuccess)
                {
                    continue;
                }

                var target = DeviceLifecycleEngine.ResolveFavoriteTarget(fav, hostRes.Value!.Devices);
                if (!target.IsSuccess)
                {
                    EtherBusLog.ReconcilerFavoriteSkipped(_logger, fav.Description, target.ErrorMessage);
                    continue;
                }

                EtherBusLog.ReconcilerAttachingFavorite(_logger, fav.Description, fav.ServerIp, target.Value!.BusId);
                var attached = await _backend.AttachDeviceAsync(fav.ServerIp, target.Value!.BusId, ct).ConfigureAwait(false);
                if (!attached.IsSuccess)
                {
                    EtherBusLog.ReconcilerAttachFailed(_logger, fav.ServerIp, target.Value!.BusId, attached.ErrorMessage);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                EtherBusLog.ReconcilerFavoriteException(_logger, ex, fav.ServerIp, fav.BusId);
            }
        }

        await ProbeStaticPeersBoundedAsync(ct).ConfigureAwait(false);
    }

    private async Task ProbeStaticPeersBoundedAsync(CancellationToken ct)
    {
        var staticPeers = _hubWorker?.CurrentConfiguration.StaticPeers;
        if (staticPeers is not { Count: > 0 })
        {
            return;
        }

        using var gate = new SemaphoreSlim(4, 4);
        await Task.WhenAll(staticPeers.Select(async peer =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var peerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                peerCts.CancelAfter(TimeSpan.FromMilliseconds(1500));
                var query = await _backend.QueryHostAsync(peer.Host, peerCts.Token).ConfigureAwait(false);
                if (query.IsSuccess)
                {
                    _ipcServer.SyncDiscoveredHost(query.Value!);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Offline static peer timed out without blocking sleep/favorite reconciliation.
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);
    }

    private static int[] GetActiveUdpPorts()
    {
        try
        {
            return [.. IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveUdpListeners()
                .Select(ep => ep.Port)];
        }
        catch
        {
            return [];
        }
    }
}
