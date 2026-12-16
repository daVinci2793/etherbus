using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.Principal;
using EtherBus.Core;
using EtherBus.Service;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Configuration;
using Microsoft.Extensions.Logging.EventLog;

const string ServiceName = "EtherBusService";

if (ControlCommandLine.IsRequested(args))
{
    return await ControlCommandLine.RunAsync(args);
}

if (args.Contains("--health-check", StringComparer.OrdinalIgnoreCase))
{
    return await RunHealthCheckAsync();
}

if (OperatingSystem.IsWindowsVersionAtLeast(6) && args.Any(arg =>
        arg.Equals("--install", StringComparison.OrdinalIgnoreCase) ||
        arg.Equals("--install-driver", StringComparison.OrdinalIgnoreCase) ||
        arg.Equals("--uninstall", StringComparison.OrdinalIgnoreCase)))
{
    try
    {
        var gateName = args.FirstOrDefault(a => a.StartsWith("--job-gate=", StringComparison.Ordinal))?.Split('=', 2)[1];
        if (gateName is not null)
        {
            using var gate = EventWaitHandle.OpenExisting(gateName);
            if (!gate.WaitOne(TimeSpan.FromSeconds(30)))
                throw new TimeoutException("Installer did not establish process ownership.");
        }
        if (args.Contains("--install-driver", StringComparer.OrdinalIgnoreCase))
        {
            return await WindowsInstallation.InstallDriverAsync(CancellationToken.None);
        }
        if (args.Contains("--uninstall", StringComparer.OrdinalIgnoreCase))
            WindowsInstallation.Uninstall();
        else
        {
            var mode = args.FirstOrDefault(a => a.StartsWith("--start-mode=", StringComparison.OrdinalIgnoreCase))?
                .Split('=', 2)[1].TrimStart('#');
            int? requestedMode = string.IsNullOrEmpty(mode) ? null : int.Parse(mode, System.Globalization.CultureInfo.InvariantCulture);
            WindowsInstallation.InstallOrRepair(requestedMode);
        }
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Installation maintenance failed: {ex.Message}");
        return 1;
    }
}

bool isConsole = args.Contains("--console", StringComparer.OrdinalIgnoreCase);
bool isEphemeral = args.Contains("--ephemeral", StringComparer.OrdinalIgnoreCase);
var parentStartArgument = args.FirstOrDefault(a => a.StartsWith("--parent-start-ticks=", StringComparison.Ordinal))?.Split('=', 2)[1];
long? parentStartTicks = parentStartArgument is null ? null : long.Parse(parentStartArgument, System.Globalization.CultureInfo.InvariantCulture);
var shutdownEvent = args.FirstOrDefault(a => a.StartsWith("--shutdown-event=", StringComparison.Ordinal))?.Split('=', 2)[1];
int? parentPid = null;
for (int i = 0; i < args.Length - 1; i++)
{
    if (string.Equals(args[i], "--parent-pid", StringComparison.OrdinalIgnoreCase) &&
        int.TryParse(args[i + 1], out var parsedPid))
    {
        parentPid = parsedPid;
    }
}

HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);

if (!isConsole && !isEphemeral)
{
    if (OperatingSystem.IsWindows())
    {
        builder.Services.AddWindowsService(options =>
        {
            options.ServiceName = ServiceName;
        });
    }
    else if (OperatingSystem.IsLinux())
    {
        builder.Services.AddSystemd();
    }
}

if (OperatingSystem.IsWindows())
{
    LoggerProviderOptions.RegisterProviderOptions<EventLogSettings, EventLogLoggerProvider>(builder.Services);
}

builder.Services.AddSingleton(new ServiceRunOptions(isEphemeral, parentPid, parentStartTicks, shutdownEvent));
builder.Services.AddSingleton<ServiceStateStore>();
builder.Services.AddSingleton<ControlCredentialStore>();
builder.Services.AddSingleton<RemoteControlClient>();
builder.Services.AddSingleton<LanHostDiscovery>();
builder.Services.AddSingleton<DriverHealthChecker>();
builder.Services.AddSingleton<UsbIpBackend>();
builder.Services.AddSingleton<EtherBus.Service.Hub.HubConfigurationLoader>();
builder.Services.AddSingleton<EtherBus.Service.Hub.IUsbHostExporter, EtherBus.Service.Hub.LinuxUsbIpHostExporter>();
builder.Services.AddSingleton(sp =>
{
    var stateStore = sp.GetRequiredService<ServiceStateStore>();
    var stateDir = Path.GetDirectoryName(stateStore.StatePath)!;
    return new EtherBus.Service.Hub.HubIdentityStore(
        stateDir,
        sp.GetRequiredService<ILogger<EtherBus.Service.Hub.HubIdentityStore>>());
});
builder.Services.AddSingleton<EtherBus.Service.Hub.HubHostWorker>();
builder.Services.AddSingleton<IVirtualGamepadBackend>(sp =>
{
    if (OperatingSystem.IsWindows())
    {
        return new EtherBus.Service.Gamepads.HidMaestroBackend(
            sp.GetRequiredService<ILogger<EtherBus.Service.Gamepads.HidMaestroBackend>>());
    }
    return new EtherBus.Service.Gamepads.LinuxUinputBackend(
        sp.GetRequiredService<ILogger<EtherBus.Service.Gamepads.LinuxUinputBackend>>());
});
builder.Services.AddSingleton<EtherBus.Service.Gamepads.GamepadSlotWorker>();
builder.Services.AddSingleton<NamedPipeIpcServer>();
builder.Services.AddHostedService<WindowsServiceWorker>();
builder.Services.AddHostedService<ReconcilerWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<EtherBus.Service.Gamepads.GamepadSlotWorker>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<EtherBus.Service.Hub.HubHostWorker>());

IHost host = builder.Build();
host.Run();
return 0;

static async Task<int> RunHealthCheckAsync()
{
    try
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        Stream stream;
        if (OperatingSystem.IsWindows())
        {
            var pipe = new NamedPipeClientStream(".", IpcConstants.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(cts.Token);
            stream = pipe;
        }
        else if (OperatingSystem.IsLinux())
        {
            stream = await UnixIpcEndpoint.ConnectClientAsync(cts.Token);
        }
        else throw new PlatformNotSupportedException("EtherBus supports Windows and Linux service hosts.");

        await using (stream)
        {
            await IpcFraming.WriteFrameAsync(stream, new IpcRequest("health-probe", IpcCommands.GetHealth), cts.Token);
            var res = await IpcFraming.ReadFrameAsync<IpcResponse>(stream, cts.Token);
            if (!res.IsSuccess || !res.Value!.Ok)
            {
                Console.Error.WriteLine($"Health check failed: {res.ErrorCode} {res.ErrorMessage}");
                return 1;
            }
            var health = System.Text.Json.JsonSerializer.Deserialize<ServiceHealth>(res.Value.PayloadJson!, IpcFraming.JsonOptions);
            if (!string.IsNullOrEmpty(health?.ConfigurationError))
            {
                Console.Error.WriteLine($"Health check failed: {health.ConfigurationError}");
                return 1;
            }
            Console.WriteLine(res.Value.PayloadJson);
            return 0;
        }
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Health check error: {ex.Message}");
        return 1;
    }
}
