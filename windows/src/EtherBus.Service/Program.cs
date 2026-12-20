using System.IO.Pipes;
using System.Security.Principal;
using EtherBus.Core;
using EtherBus.Service;
using EtherBus.Service.Observability;
using Microsoft.Extensions.Hosting.WindowsServices;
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
        string? gateName = args.FirstOrDefault(a => a.StartsWith("--job-gate=", StringComparison.Ordinal))?.Split('=', 2)[1];
        if (gateName is not null)
        {
            using var gate = EventWaitHandle.OpenExisting(gateName);
            if (!gate.WaitOne(TimeSpan.FromSeconds(30)))
            {
                throw new TimeoutException("Installer did not establish process ownership.");
            }
        }
        if (args.Contains("--install-driver", StringComparer.OrdinalIgnoreCase))
        {
            int driverExit = await WindowsInstallation.InstallDriverAsync(CancellationToken.None);
            if (driverExit is 0 or 3010)
            {
                // The virtual gamepad driver ships with the product; installing it here keeps machine-wide
                // driver changes inside the elevated installer. A failure is reported and does not fail setup.
                await using var gamepadBackend = new EtherBus.Service.Gamepads.HidMaestroBackend(
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<EtherBus.Service.Gamepads.HidMaestroBackend>.Instance);
                var gamepadDriver = gamepadBackend.InstallDriver();
                if (!gamepadDriver.IsSuccess)
                {
                    Console.Error.WriteLine($"Virtual gamepad driver installation deferred: {gamepadDriver.ErrorCode}: {gamepadDriver.ErrorMessage}");
                }
            }

            return driverExit;
        }
        if (args.Contains("--uninstall", StringComparer.OrdinalIgnoreCase))
        {
            WindowsInstallation.Uninstall();
        }
        else
        {
            string? mode = args.FirstOrDefault(a => a.StartsWith("--start-mode=", StringComparison.OrdinalIgnoreCase))?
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
string? parentStartArgument = args.FirstOrDefault(a => a.StartsWith("--parent-start-ticks=", StringComparison.Ordinal))?.Split('=', 2)[1];
long? parentStartTicks = parentStartArgument is null ? null : long.Parse(parentStartArgument, System.Globalization.CultureInfo.InvariantCulture);
string? shutdownEvent = args.FirstOrDefault(a => a.StartsWith("--shutdown-event=", StringComparison.Ordinal))?.Split('=', 2)[1];
int? parentPid = null;
for (int i = 0; i < args.Length - 1; i++)
{
    if (string.Equals(args[i], "--parent-pid", StringComparison.OrdinalIgnoreCase) &&
        int.TryParse(args[i + 1], out int parsedPid))
    {
        parentPid = parsedPid;
    }
}

HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);

var logOptionsResult = TelemetryConfigValidator.ParseLogRuntimeOptions(
    Environment.GetEnvironmentVariable("ETHERBUS_LOG_LEVEL"),
    Environment.GetEnvironmentVariable("ETHERBUS_LOG_FORMAT"));
var logOptions = logOptionsResult.IsSuccess ? logOptionsResult.Value! : new LogRuntimeOptions();
if (Enum.TryParse<LogLevel>(logOptions.MinimumLevel, ignoreCase: true, out var parsedMinLevel))
{
    builder.Logging.SetMinimumLevel(parsedMinLevel);
}

bool runningAsWindowsService = OperatingSystem.IsWindows() &&
    !isConsole && !isEphemeral && WindowsServiceHelpers.IsWindowsService();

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

// Register JSON console formatter AFTER AddSystemd() so ETHERBUS_LOG_FORMAT=json always takes precedence.
if (logOptions.UseJsonConsole)
{
    builder.Logging.AddJsonConsole(options =>
    {
        options.UseUtcTimestamp = true;
        options.IncludeScopes = true;
    });
}

if (OperatingSystem.IsWindows())
{
    if (runningAsWindowsService)
    {
        LoggerProviderOptions.RegisterProviderOptions<EventLogSettings, EventLogLoggerProvider>(builder.Services);
        builder.Logging.AddEventLog(options =>
        {
            if (OperatingSystem.IsWindows())
            {
                options.LogName = TelemetryConstants.WindowsEventLogName;
                options.SourceName = TelemetryConstants.WindowsEventLogSourceName;
            }
        });
        builder.Logging.AddFilter<EventLogLoggerProvider>(null, LogLevel.Warning);
        builder.Logging.AddFilter<EventLogLoggerProvider>("EtherBus", LogLevel.Information);
    }
    else
    {
        // Remove default EventLogLoggerProvider in non-service runs so non-elevated --ephemeral sidecars
        // never hit SecurityException and developer --console runs do not pollute Event Viewer.
        var eventLogDescriptors = builder.Services
            .Where(d => d.ServiceType == typeof(ILoggerProvider) &&
                        d.ImplementationType == typeof(EventLogLoggerProvider))
            .ToArray();
        foreach (var descriptor in eventLogDescriptors)
        {
            builder.Services.Remove(descriptor);
        }
    }
}

builder.Services.AddSingleton<LocalMetricsCollector>();
builder.Services.AddSingleton<EtherBusTelemetry>();

var telemetryConfigResult = TelemetryConfigLoader.LoadValidatedConfig(isEphemeral: isEphemeral);
bool otlpExportActive = telemetryConfigResult.Config.IsSuccess &&
    telemetryConfigResult.Config.Value!.Enabled &&
    OpenTelemetrySetup.ConfigureOptIn(builder, telemetryConfigResult.Config.Value!);
builder.Services.AddSingleton(new TelemetryRuntimeState(otlpExportActive));
builder.Services.AddSingleton(new ServiceRunOptions(isEphemeral, parentPid, parentStartTicks, shutdownEvent));
builder.Services.AddSingleton<ServiceStateStore>();
builder.Services.AddSingleton<ControlCredentialStore>();
builder.Services.AddSingleton<RemoteControlClient>();
builder.Services.AddSingleton<LanHostDiscovery>();
builder.Services.AddSingleton<DriverHealthChecker>();
builder.Services.AddSingleton<UsbIpBackend>();
builder.Services.AddSingleton<EtherBus.Service.Hub.HubConfigurationLoader>();
builder.Services.AddSingleton<EtherBus.Service.Hub.IUsbHostExporter, EtherBus.Service.Hub.LinuxUsbIpHostExporter>();
builder.Services.AddSingleton<EtherBus.Service.Hub.ILinuxEvdevEnumerator, EtherBus.Service.Hub.LinuxEvdevEnumerator>();
builder.Services.AddSingleton<EtherBus.Service.Hub.ILinuxEvdevStreamAdapter, EtherBus.Service.Hub.LinuxEvdevStreamAdapter>();
builder.Services.AddSingleton<EtherBus.Service.Hub.LinuxEvdevGamepadSenderWorker>();
builder.Services.AddSingleton<EtherBus.Service.Hub.IGamepadLeaseCoordinator>(sp =>
    sp.GetRequiredService<EtherBus.Service.Hub.LinuxEvdevGamepadSenderWorker>());
builder.Services.AddSingleton(sp =>
{
    var stateStore = sp.GetRequiredService<ServiceStateStore>();
    string stateDir = Path.GetDirectoryName(stateStore.StatePath)!;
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
builder.Services.AddHostedService(sp => sp.GetRequiredService<EtherBus.Service.Hub.LinuxEvdevGamepadSenderWorker>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<EtherBus.Service.Hub.HubHostWorker>());

IHost host = builder.Build();

// Start LocalMetricsCollector eagerly before workers launch so startup and hot-path measurements are captured.
_ = host.Services.GetRequiredService<LocalMetricsCollector>();
_ = host.Services.GetRequiredService<EtherBusTelemetry>();
if (!logOptionsResult.IsSuccess)
{
    EtherBusLog.InvalidRuntimeLogConfig(
        host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("EtherBus.Service.Startup"),
        logOptionsResult.ErrorCode,
        logOptionsResult.ErrorMessage);
}

if (!telemetryConfigResult.Config.IsSuccess)
{
    EtherBusLog.TelemetryConfigRejected(
        host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("EtherBus.Service.Startup"),
        telemetryConfigResult.Config.ErrorCode,
        telemetryConfigResult.Config.ErrorMessage);
}
else if (telemetryConfigResult.Warnings.Count > 0)
{
    var startupLogger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("EtherBus.Service.Startup");
    foreach (string warning in telemetryConfigResult.Warnings)
    {
        EtherBusLog.TelemetryConfigWarning(startupLogger, warning);
    }
}

string runMode = isEphemeral ? "ephemeral" : isConsole ? "console" : runningAsWindowsService ? "windows-service" : "daemon";
if (runningAsWindowsService && OperatingSystem.IsWindowsVersionAtLeast(6))
{
    var privilegeLogger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("EtherBus.Service.Startup");
    if (ServicePrivilegeReport.TryRead(out var tokenPrivileges, out int privilegeError))
    {
        string joinedPrivileges = string.Join(", ", tokenPrivileges);
        EtherBusLog.ServicePrivileges(privilegeLogger, joinedPrivileges);
    }
    else
    {
        EtherBusLog.ServicePrivilegesUnavailable(privilegeLogger, privilegeError);
    }
}
var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
lifetime.ApplicationStarted.Register(() => EtherBusEventSource.Log.ServiceLifecycle("started", runMode));
lifetime.ApplicationStopping.Register(() => EtherBusEventSource.Log.ServiceLifecycle("stopping", runMode));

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
            if (WindowsPipeServerVerifier.Verify(pipe.SafePipeHandle, null) != PipeServerVerdict.Trusted)
            {
                pipe.Dispose();
                Console.Error.WriteLine("Health check failed: PIPE_SERVER_UNTRUSTED");
                return 1;
            }
            stream = pipe;
        }
        else if (OperatingSystem.IsLinux())
        {
            stream = await UnixIpcEndpoint.ConnectClientAsync(cts.Token);
        }
        else
        {
            throw new PlatformNotSupportedException("EtherBus supports Windows and Linux service hosts.");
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
