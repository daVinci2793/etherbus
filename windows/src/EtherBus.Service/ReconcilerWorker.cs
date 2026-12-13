using System.Diagnostics;
using System.Net.NetworkInformation;
using EtherBus.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EtherBus.Service;

/// <summary>
/// Periodic background reconciler driving Sunshine stream handoff, sleep detach,
/// and fail-closed HardwareId auto-reconnect using pure DeviceLifecycleEngine rules.
/// </summary>
public sealed class ReconcilerWorker : BackgroundService
{
    private readonly ILogger<ReconcilerWorker> _logger;
    private readonly NamedPipeIpcServer _ipcServer;
    private readonly UsbIpBackend _backend;

    public ReconcilerWorker(
        ILogger<ReconcilerWorker> logger,
        NamedPipeIpcServer ipcServer,
        UsbIpBackend backend)
    {
        _logger = logger;
        _ipcServer = ipcServer;
        _backend = backend;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(4));
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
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
            var procNames = Process.GetProcesses().Select(p =>
            {
                try { return p.ProcessName; }
                catch { return string.Empty; }
                finally { p.Dispose(); }
            }).Where(n => n.Length > 0).ToArray();

            var udpPorts = GetActiveUdpPorts();
            var provider = StreamDetection.DetectActiveStreamingProvider(procNames, udpPorts, cfg.SunshinePort);
            _ipcServer.SetStreamActive(provider is not null);
        }

        var hasBoundSlots = cfg.GamepadSlots is { Count: > 0 };
        if ((!cfg.AutoConnectFavorites || snap.Favorites.Count == 0) && !hasBoundSlots)
            return;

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

        foreach (var port in plan.PortsToDetach)
        {
            _logger.LogInformation("Reconciler detaching port {Port}.", port);
            var detached = await _backend.DetachPortAsync(port, ct).ConfigureAwait(false);
            if (!detached.IsSuccess)
                _logger.LogWarning("Detach of port {Port} failed: {Message}", port, detached.ErrorMessage);
        }

        foreach (var fav in plan.FavoritesToAttach)
        {
            try
            {
                var hostRes = await _backend.QueryHostAsync(fav.ServerIp, ct).ConfigureAwait(false);
                if (!hostRes.IsSuccess) continue;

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
                    _logger.LogWarning("Attach of {Host}/{BusId} failed: {Message}",
                        fav.ServerIp, target.Value!.BusId, attached.ErrorMessage);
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
    }

    private static IReadOnlyCollection<int> GetActiveUdpPorts()
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveUdpListeners()
                .Select(ep => ep.Port)
                .ToArray();
        }
        catch
        {
            return Array.Empty<int>();
        }
    }
}
