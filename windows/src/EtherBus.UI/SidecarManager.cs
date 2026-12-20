using System.Diagnostics;
using System.IO;
using EtherBus.Core;
using Microsoft.Win32;

namespace EtherBus.UI;

internal sealed class SidecarManager(EtherBusIpcClient ipc, Action<string> reportStatus)
{
    private readonly EtherBusIpcClient _ipc = ipc;
    private readonly Action<string> _reportStatus = reportStatus;
    private Process? _ownedSidecar;
    private EventWaitHandle? _sidecarShutdown;

    public void BindOwnedSidecar() =>
        _ipc.OwnedSidecarPid = () =>
        {
            try { return _ownedSidecar is { HasExited: false } p ? (uint)p.Id : null; }
            catch (InvalidOperationException) { return null; }
        };

    public async Task<Result<ServiceHealth>> EnsureConnectedAsync(CancellationToken ct)
    {
        var health = await _ipc.GetHealthAsync(ct);
        if (health.IsSuccess || ct.IsCancellationRequested)
        {
            return health;
        }

        TryStartEphemeral();
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startup.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            while (!health.IsSuccess && _ownedSidecar is { HasExited: false })
            {
                await Task.Delay(150, startup.Token);
                health = await _ipc.GetHealthAsync(startup.Token);
            }
        }
        catch (OperationCanceledException) when (startup.IsCancellationRequested) { }

        return health;
    }

    public void TryStartEphemeral()
    {
        if (_ownedSidecar is { HasExited: false })
        {
            return;
        }

        using var installed = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\EtherBusService");
        if (installed is not null)
        {
            _reportStatus("The installed service is unavailable. Check EtherBusService in Windows Services.");
            return;
        }

        string? svcExe = ResolveServiceExe();
        if (svcExe is null)
        {
            return;
        }

        EventWaitHandle? shutdownEvent = null;
        try
        {
            _ownedSidecar?.Dispose();
            _ownedSidecar = null;
            _sidecarShutdown?.Dispose();
            _sidecarShutdown = null;

            string eventName = @"Local\EtherBus.Sidecar." + Guid.NewGuid().ToString("N");
            shutdownEvent = new EventWaitHandle(false, EventResetMode.ManualReset, eventName);
            using var current = Process.GetCurrentProcess();
            var started = Process.Start(new ProcessStartInfo
            {
                FileName = svcExe,
                Arguments = $"--ephemeral --parent-pid {Environment.ProcessId} --parent-start-ticks={current.StartTime.ToUniversalTime().Ticks} --shutdown-event={eventName}",
                WorkingDirectory = Path.GetDirectoryName(svcExe) ?? AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (started is null)
            {
                shutdownEvent.Dispose();
                _reportStatus("Could not launch sidecar: process did not start.");
                return;
            }

            _ownedSidecar = started;
            _sidecarShutdown = shutdownEvent;
            _reportStatus("Started ephemeral EtherBus.Service sidecar.");
        }
        catch (Exception ex)
        {
            shutdownEvent?.Dispose();
            _reportStatus($"Could not launch sidecar: {ex.Message}");
        }
    }

    public async Task StopAsync()
    {
        var process = _ownedSidecar;
        if (process is null)
        {
            return;
        }

        try
        {
            _sidecarShutdown?.Set();
            if (!process.HasExited)
            {
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (TimeoutException)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
                }
            }
        }
        catch (Exception ex)
        {
            _reportStatus($"Could not finish stopping the owned sidecar: {ex.Message}");
        }
        finally
        {
            process.Dispose();
            _ownedSidecar = null;
            _sidecarShutdown?.Dispose();
            _sidecarShutdown = null;
        }
    }

    public static string? ResolveServiceExe()
    {
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "EtherBus.Service.exe"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\EtherBus.Service\bin\Release\net10.0\EtherBus.Service.exe")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\EtherBus.Service\bin\Debug\net10.0\EtherBus.Service.exe")),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EtherBus", "EtherBus.Service.exe")
        ];
        return candidates.FirstOrDefault(File.Exists);
    }
}
