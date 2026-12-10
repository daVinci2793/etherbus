using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EtherBus.Service;

public sealed record ServiceRunOptions(bool Ephemeral, int? ParentPid);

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

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using IDisposable? powerMonitor = OperatingSystem.IsWindows()
                ? new SessionPowerMonitor(
                    _loggerFactory.CreateLogger<SessionPowerMonitor>(),
                    suspended => _ipcServer.SetPowerSuspended(suspended))
                : null;

            if (_options.Ephemeral && _options.ParentPid is int parentPid)
            {
                _ = WatchParentProcessAsync(parentPid, stoppingToken);
            }

            _logger.LogInformation("EtherBus Service active (PID {Pid}, Ephemeral={Ephemeral}).",
                Environment.ProcessId, _options.Ephemeral);
            await _ipcServer.RunAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("EtherBus Service stopping gracefully.");
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "Fatal error in EtherBus Service; exiting with code 1 for SCM/systemd recovery.");
            Environment.Exit(1);
        }
    }

    private async Task WatchParentProcessAsync(int parentPid, CancellationToken ct)
    {
        try
        {
            using var parent = Process.GetProcessById(parentPid);
            await parent.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            // Parent already exited
        }
        catch (OperationCanceledException)
        {
            return;
        }

        _logger.LogInformation("Parent UI process {ParentPid} exited; shutting down ephemeral sidecar.", parentPid);
        _lifetime.StopApplication();
    }
}
