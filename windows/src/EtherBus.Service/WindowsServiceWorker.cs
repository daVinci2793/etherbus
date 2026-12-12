using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EtherBus.Service;

public sealed record ServiceRunOptions(bool Ephemeral, int? ParentPid, long? ParentStartTicks = null, string? ShutdownEvent = null);

/// <summary>
/// Cross-platform hosted daemon worker supporting Windows Service, Linux systemd,
/// and ephemeral child-sidecar execution (--ephemeral --parent-pid).
/// </summary>
public sealed class WindowsServiceWorker : BackgroundService
{
    private readonly ILogger<WindowsServiceWorker> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly NamedPipeIpcServer _ipcServer;
    private readonly ServiceRunOptions _options;
    private readonly IHostApplicationLifetime _lifetime;

    public WindowsServiceWorker(
        ILogger<WindowsServiceWorker> logger,
        ILoggerFactory loggerFactory,
        NamedPipeIpcServer ipcServer,
        ServiceRunOptions options,
        IHostApplicationLifetime lifetime)
    {
        _logger = logger;
        _loggerFactory = loggerFactory;
        _ipcServer = ipcServer;
        _options = options;
        _lifetime = lifetime;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        WorkerSupervision.RunAsync(RunAsync, _logger, stoppingToken);

    private async Task RunAsync(CancellationToken stoppingToken)
    {
        using IDisposable? powerMonitor = OperatingSystem.IsWindows()
            ? new SessionPowerMonitor(
                _loggerFactory.CreateLogger<SessionPowerMonitor>(),
                suspended => _ipcServer.SetPowerSuspended(suspended))
            : null;

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var owner = _options.Ephemeral && _options.ParentPid is int parentPid
            ? WatchParentProcessAsync(parentPid, lifetime.Token)
            : Task.Delay(Timeout.Infinite, lifetime.Token);
        var ipc = _ipcServer.RunAsync(lifetime.Token);
        try
        {
            _logger.LogInformation("EtherBus Service active (PID {Pid}, Ephemeral={Ephemeral}).",
                Environment.ProcessId, _options.Ephemeral);
            var completed = await Task.WhenAny(ipc, owner).ConfigureAwait(false);
            await completed.ConfigureAwait(false);
            await ipc.ConfigureAwait(false);
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(ipc, owner).ConfigureAwait(false); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }
    }

    private async Task WatchParentProcessAsync(int parentPid, CancellationToken ct)
    {
        try
        {
            using var parent = Process.GetProcessById(parentPid);
            using var shutdown = OperatingSystem.IsWindows() && _options.ShutdownEvent is not null
                ? EventWaitHandle.OpenExisting(_options.ShutdownEvent)
                : null;
            await WaitForOwnerExitAsync(parent, _options.ParentStartTicks, shutdown, ct).ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            // Parent already exited
        }
        catch (OperationCanceledException)
        {
            return;
        }

        _logger.LogInformation("Owner {ParentPid} exited or requested shutdown; stopping ephemeral sidecar.", parentPid);
        _lifetime.StopApplication();
    }

    internal static async Task WaitForOwnerExitAsync(Process parent, long? startTicks, WaitHandle? shutdown, CancellationToken ct)
    {
        if (startTicks is long expected && parent.StartTime.ToUniversalTime().Ticks != expected) return;
        while (!parent.HasExited && shutdown?.WaitOne(0) != true)
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
    }
}
