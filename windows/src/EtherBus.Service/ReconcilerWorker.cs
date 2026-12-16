using System.Diagnostics;
using System.Net.NetworkInformation;
using EtherBus.Core;

namespace EtherBus.Service;

/// <summary>
/// Periodic background reconciler driving Sunshine stream handoff, sleep detach,
/// and fail-closed HardwareId auto-reconnect using pure DeviceLifecycleEngine rules.
/// </summary>
public sealed class ReconcilerWorker(
    ILogger<ReconcilerWorker> logger,
    NamedPipeIpcServer ipcServer,
    UsbIpBackend backend,
    Hub.HubHostWorker? hubWorker = null) : BackgroundService
{
    private readonly ILogger<ReconcilerWorker> _logger = logger;
    private readonly NamedPipeIpcServer _ipcServer = ipcServer;
    private readonly UsbIpBackend _backend = backend;
    private readonly Hub.HubHostWorker? _hubWorker = hubWorker;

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
                _logger.LogWarning(ex, "Background reconcile cycle encountered an error.");
            }
        }
    }

    private async Task ReconcileOnceAsync(CancellationToken ct)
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
        if ((!cfg.AutoConnectFavorites || snap.Favorites.Count == 0) && !hasBoundSlots)
        {
            await ProbeStaticPeersBoundedAsync(ct).ConfigureAwait(false);
            return;
        }

        var livePorts = await _backend.ListAttachedPortsAsync(ct).ConfigureAwait(false);
        if (!livePorts.IsSuccess)
        {
            _logger.LogWarning("Skipping reconciliation because the port snapshot is unknown: {Code}: {Message}",
                livePorts.ErrorCode, livePorts.ErrorMessage);
            return;
        }
        var updatedSnap = _ipcServer.BuildSnapshot();
        var plan = DeviceLifecycleEngine.Reconcile(
            livePorts.Value!,
            updatedSnap.Favorites,
            isStreamActive: updatedSnap.IsStreamActive,
            isPowerSuspended: updatedSnap.IsPowerSuspended && cfg.AutoDetachOnSleep,
            persistentGamepadSlots: cfg.GamepadSlots);

        foreach (int port in plan.PortsToDetach)
        {
            _logger.LogInformation("Reconciler detaching port {Port}.", port);
            var detached = await _backend.DetachPortAsync(port, ct).ConfigureAwait(false);
            if (!detached.IsSuccess)
            {
                _logger.LogWarning("Detach of port {Port} failed: {Message}", port, detached.ErrorMessage);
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
                    _logger.LogDebug("Favorite '{Desc}' not attached: {Reason}", fav.Description, target.ErrorMessage);
                    continue;
                }

                _logger.LogInformation("Reconciler attaching favorite '{Desc}' on {Ip} bus {BusId}.",
                    fav.Description, fav.ServerIp, target.Value!.BusId);
                var attached = await _backend.AttachDeviceAsync(fav.ServerIp, target.Value!.BusId, ct).ConfigureAwait(false);
                if (!attached.IsSuccess)
                {
                    _logger.LogWarning("Attach of {Host}/{BusId} failed: {Message}",
                        fav.ServerIp, target.Value!.BusId, attached.ErrorMessage);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Reconciliation of favorite {Host}/{BusId} failed; continuing with other favorites.",
                    fav.ServerIp, fav.BusId);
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
