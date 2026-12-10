using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Configuration;
using Microsoft.Extensions.Logging.EventLog;
using EtherBus.Service;

const string ServiceName = "EtherBusService";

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
builder.Services.AddSingleton<UsbIpBackend>();
builder.Services.AddSingleton<NamedPipeIpcServer>();
builder.Services.AddHostedService<WindowsServiceWorker>();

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
