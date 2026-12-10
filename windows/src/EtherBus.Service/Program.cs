using System.Diagnostics;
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

if (args.Contains("--health-check", StringComparer.OrdinalIgnoreCase))
{
    return await RunHealthCheckAsync();
}

if (OperatingSystem.IsWindows() && args.Contains("--install", StringComparer.OrdinalIgnoreCase))
{
    return RunScCommand($"create {ServiceName} binPath= \"\\\"{Environment.ProcessPath}\\\"\" start= delayed-auto DisplayName= \"EtherBus USB/IP Service\"") == 0
        && RunScCommand($"description {ServiceName} \"Manages remote USB/IP device connections and auto-reconnect policies for EtherBus.\"") == 0
        && RunScCommand($"failure {ServiceName} reset= 86400 actions= restart/5000/restart/15000/restart/60000") == 0
        ? 0
        : 1;
}

if (OperatingSystem.IsWindows() && args.Contains("--uninstall", StringComparer.OrdinalIgnoreCase))
{
    _ = RunScCommand($"stop {ServiceName}");
    return RunScCommand($"delete {ServiceName}");
}

bool isConsole = args.Contains("--console", StringComparer.OrdinalIgnoreCase);
bool isEphemeral = args.Contains("--ephemeral", StringComparer.OrdinalIgnoreCase);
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

builder.Services.AddSingleton(new ServiceRunOptions(isEphemeral, parentPid));
builder.Services.AddSingleton<ServiceStateStore>();
builder.Services.AddSingleton<LanHostDiscovery>();
builder.Services.AddSingleton<DriverHealthChecker>();
builder.Services.AddSingleton<UsbIpBackend>();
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

IHost host = builder.Build();
host.Run();
return 0;

static int RunScCommand(string arguments)
{
    var psi = new ProcessStartInfo("sc.exe", arguments)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };
    using var proc = Process.Start(psi);
    if (proc is null) return 1;
    var output = proc.StandardOutput.ReadToEnd();
    var err = proc.StandardError.ReadToEnd();
    proc.WaitForExit();
    if (!string.IsNullOrWhiteSpace(output)) Console.WriteLine(output.Trim());
    if (!string.IsNullOrWhiteSpace(err)) Console.Error.WriteLine(err.Trim());
    return proc.ExitCode;
}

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
        else
        {
            var runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            var socketPath = string.Equals(Environment.UserName, "root", StringComparison.Ordinal)
                ? "/run/etherbus/control.sock"
                : Path.Combine(string.IsNullOrWhiteSpace(runtimeDir) ? "/tmp" : runtimeDir, "etherbus.sock");
            var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await sock.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token);
            stream = new NetworkStream(sock, ownsSocket: true);
        }

        await using (stream)
        {
            await IpcFraming.WriteFrameAsync(stream, new IpcRequest("health-probe", IpcCommands.GetHealth), cts.Token);
            var res = await IpcFraming.ReadFrameAsync<IpcResponse>(stream, cts.Token);
            if (!res.IsSuccess || !res.Value!.Ok)
            {
                Console.Error.WriteLine($"Health check failed: {res.ErrorCode} {res.ErrorMessage}");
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
