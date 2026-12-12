using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.ServiceProcess;
using System.Text;
using EtherBus.Core;
using Windows.Win32;
using Windows.Win32.Devices.DeviceAndDriverInstallation;
using Windows.Win32.Foundation;
using Windows.Win32.System.Services;

namespace EtherBus.Service;

[SupportedOSPlatform("windows6.0")]
internal static class WindowsInstallation
{
    internal const string ServiceName = "EtherBusService";
    private const string DisplayName = "EtherBus USB over IP Service";
    private const string HubHardwareId = @"ROOT\USBIP_WIN2\UDE";
    private const uint ServiceAccess = 0x0001 | 0x0002 | 0x0010; // query config, change config, start

    internal static string RequireInstalledDirectory()
    {
        var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EtherBus");
        if (!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory)),
                expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Run installation maintenance from the protected Program Files\\EtherBus directory.");
        return expected;
    }

    internal static unsafe void InstallOrRepair(int? requestedStartType = null)
    {
        var executable = Path.Combine(RequireInstalledDirectory(), "EtherBus.Service.exe");
        using var manager = PInvoke.OpenSCManager(null, null, 0x0001 | 0x0002);
        if (manager.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());

        var service = PInvoke.OpenService(manager, ServiceName, ServiceAccess);
        var created = false;
        if (service.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            service.Dispose();
            if (error != 1060) throw new Win32Exception(error);
            service = PInvoke.CreateService(manager, ServiceName, DisplayName, ServiceAccess | 0x00010000,
                ENUM_SERVICE_TYPE.SERVICE_WIN32_OWN_PROCESS, SERVICE_START_TYPE.SERVICE_AUTO_START,
                SERVICE_ERROR.SERVICE_ERROR_NORMAL, $"\"{executable}\"", null, null, "LocalSystem", null);
            if (service.IsInvalid)
            {
                error = Marshal.GetLastPInvokeError();
                service.Dispose();
                throw new Win32Exception(error);
            }
            created = true;
        }

        using (service)
        {
            try
            {
                byte* buffer = stackalloc byte[8192];
                Check(PInvoke.QueryServiceConfig(service, (QUERY_SERVICE_CONFIGW*)buffer, 8192, out _));
                var selected = WindowsInstallationPolicy.SelectServiceStartType(
                    requestedStartType, created ? null : (int)((QUERY_SERVICE_CONFIGW*)buffer)->dwStartType);
                if (!selected.IsSuccess) throw new ArgumentException(selected.ErrorMessage);
                var startType = (SERVICE_START_TYPE)selected.Value;
                Check(PInvoke.ChangeServiceConfig(service, ENUM_SERVICE_TYPE.SERVICE_WIN32_OWN_PROCESS,
                    startType, SERVICE_ERROR.SERVICE_ERROR_NORMAL, $"\"{executable}\"",
                    null, null, "LocalSystem", null, DisplayName));

                var delayed = new SERVICE_DELAYED_AUTO_START_INFO
                {
                    fDelayedAutostart = startType == SERVICE_START_TYPE.SERVICE_AUTO_START
                };
                Check(PInvoke.ChangeServiceConfig2W(service, SERVICE_CONFIG.SERVICE_CONFIG_DELAYED_AUTO_START_INFO, &delayed));
                SC_ACTION* actions = stackalloc SC_ACTION[3]
                {
                    new() { Type = SC_ACTION_TYPE.SC_ACTION_RESTART, Delay = 5000 },
                    new() { Type = SC_ACTION_TYPE.SC_ACTION_RESTART, Delay = 5000 },
                    new() { Type = SC_ACTION_TYPE.SC_ACTION_NONE, Delay = 0 }
                };
                var recovery = new SERVICE_FAILURE_ACTIONSW { dwResetPeriod = 86400, cActions = 3, lpsaActions = actions };
                Check(PInvoke.ChangeServiceConfig2W(service, SERVICE_CONFIG.SERVICE_CONFIG_FAILURE_ACTIONS, &recovery));
                fixed (char* description = "Manages remote USB/IP connections and persistent virtual gamepads.")
                {
                    var info = new SERVICE_DESCRIPTIONW { lpDescription = description };
                    Check(PInvoke.ChangeServiceConfig2W(service, SERVICE_CONFIG.SERVICE_CONFIG_DESCRIPTION, &info));
                }
            }
            catch
            {
                if (created && !PInvoke.DeleteService(service))
                    Console.Error.WriteLine($"Could not roll back new service registration: {Marshal.GetLastPInvokeError()}");
                throw;
            }
        }
    }

    internal static void Uninstall()
    {
        RequireInstalledDirectory();
        using var manager = PInvoke.OpenSCManager(null, null, 0x0001);
        if (manager.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
        using var service = PInvoke.OpenService(manager, ServiceName, 0x00010000);
        if (service.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == 1060) return;
            throw new Win32Exception(error);
        }
        using var controller = new ServiceController(ServiceName);
        if (controller.Status != ServiceControllerStatus.Stopped)
        {
            controller.Stop();
            controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
        }
        Check(PInvoke.DeleteService(service));
    }

    internal static async Task<int> InstallDriverAsync(CancellationToken ct)
    {
        var directory = RequireInstalledDirectory();
        var inf = Path.Combine(directory, "drivers", "usbip2_ude.inf");
        var staged = await RunDriverToolAsync(DriverSetupTool.PnpUtil,
            Path.Combine(Environment.SystemDirectory, "pnputil.exe"), ["/add-driver", inf, "/install"], ct).ConfigureAwait(false);
        if (!staged.IsSuccess) throw new InvalidOperationException(staged.ErrorMessage);
        var reboot = staged.Value;
        if (!HubExists())
        {
            var installed = await RunDriverToolAsync(DriverSetupTool.Devnode,
                Path.Combine(directory, "devnode.exe"), ["install", inf, HubHardwareId], ct).ConfigureAwait(false);
            if (!installed.IsSuccess) throw new InvalidOperationException(installed.ErrorMessage);
            reboot |= installed.Value;
            if (!HubExists()) throw new InvalidOperationException("The USB/IP root device was not created.");
        }
        return reboot ? 3010 : 0;
    }

    private static async Task<Result<bool>> RunDriverToolAsync(
        DriverSetupTool tool, string executable, string[] arguments, CancellationToken ct)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = RequireInstalledDirectory()
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = info };
        var result = await ProcessRunner.RunCapturedAsync(process, TimeSpan.FromSeconds(120), ct).ConfigureAwait(false);
        if (!result.IsSuccess) return Result<bool>.Fail(result.ErrorCode, result.ErrorMessage);
        var output = result.Value!;
        return WindowsInstallationPolicy.InterpretDriverResult(tool, output.ExitCode, output.StandardOutput, output.StandardError);
    }

    internal static unsafe bool HubExists(bool requireStarted = false)
    {
        using var devices = PInvoke.SetupDiGetClassDevs(null, "ROOT", default, SETUP_DI_GET_CLASS_DEVS_FLAGS.DIGCF_ALLCLASSES);
        if (devices.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
        var buffer = new byte[65536];
        for (uint index = 0; ; index++)
        {
            var device = new SP_DEVINFO_DATA { cbSize = (uint)sizeof(SP_DEVINFO_DATA) };
            if (!PInvoke.SetupDiEnumDeviceInfo(devices, index, ref device))
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == 259) return false;
                throw new Win32Exception(error);
            }
            if (!PInvoke.SetupDiGetDeviceRegistryProperty(devices, device, SETUP_DI_REGISTRY_PROPERTY.SPDRP_HARDWAREID,
                    out var type, buffer, out var size))
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == 13) continue; // Root devices can have no hardware-ID property.
                throw new Win32Exception(error);
            }
            if (type != 7 || size > buffer.Length || size % 2 != 0)
                throw new InvalidDataException("Invalid device hardware-ID property.");
            if (Encoding.Unicode.GetString(buffer, 0, (int)size)
                .Split('\0', StringSplitOptions.RemoveEmptyEntries).Contains(HubHardwareId, StringComparer.OrdinalIgnoreCase))
            {
                if (!requireStarted) return true;
                var result = PInvoke.CM_Get_DevNode_Status(out var status, out var problem, device.DevInst, 0);
                if ((uint)result != 0)
                    throw new InvalidOperationException($"Could not query USB/IP device status (CONFIGRET {(uint)result}).");
                if ((status & CM_DEVNODE_STATUS_FLAGS.DN_STARTED) != 0 && problem == 0) return true;
            }
        }
    }

    private static void Check(BOOL success)
    {
        if (!success) throw new Win32Exception(Marshal.GetLastPInvokeError());
    }
}
