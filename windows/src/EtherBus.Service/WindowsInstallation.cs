using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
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
        string expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EtherBus");
        if (!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory)),
                expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Run installation maintenance from the protected Program Files\\EtherBus directory.");
        }

        ValidateProtectedDirectory(expected);
        return expected;
    }

    internal static void ValidateProtectedDirectory(string directoryPath)
    {
        if (!Directory.Exists(directoryPath))
        {
            throw new DirectoryNotFoundException($"Protected directory does not exist: '{directoryPath}'.");
        }

        var info = new DirectoryInfo(directoryPath);
        bool isReparsePoint = (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null;
        var security = info.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        string? ownerSid = security.GetOwner(typeof(SecurityIdentifier))?.Value;
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        var entries = new List<DirectoryAccessEntry>(rules.Count);
        foreach (FileSystemAccessRule rule in rules)
        {
            entries.Add(new DirectoryAccessEntry(
                rule.IdentityReference.Value,
                rule.AccessControlType == AccessControlType.Allow,
                unchecked((uint)rule.FileSystemRights),
                (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0));
        }

        var validation = WindowsInstallationPolicy.ValidateProtectedInstallDirectory(ownerSid, isReparsePoint, entries);
        if (!validation.IsSuccess)
        {
            throw new InvalidOperationException($"Directory '{directoryPath}' failed security validation: {validation.ErrorMessage}");
        }
    }

    internal static void SecureMachineStateDirectory(string dataDirectory)
    {
        if (File.Exists(dataDirectory))
        {
            throw new IOException($"Machine state path must be a directory: '{dataDirectory}'.");
        }

        if (Directory.Exists(dataDirectory))
        {
            var existingInfo = new DirectoryInfo(dataDirectory);
            if ((existingInfo.Attributes & FileAttributes.ReparsePoint) != 0 || existingInfo.LinkTarget is not null)
            {
                throw new IOException($"Machine state directory must not be a reparse point: '{dataDirectory}'.");
            }
        }
        else
        {
            Directory.CreateDirectory(dataDirectory);
        }

        var directoryInfo = new DirectoryInfo(dataDirectory);
        if ((directoryInfo.Attributes & FileAttributes.ReparsePoint) != 0 || directoryInfo.LinkTarget is not null)
        {
            throw new IOException($"Machine state directory must not be a reparse point: '{dataDirectory}'.");
        }

        var directorySecurity = new DirectorySecurity();
        directorySecurity.SetSecurityDescriptorSddlForm(
            WindowsInstallationPolicy.ProtectedDataDirectorySddl,
            AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access);
        directoryInfo.SetAccessControl(directorySecurity);

        foreach (var entry in directoryInfo.EnumerateFileSystemInfos())
        {
            if (!WindowsInstallationPolicy.IsSensitiveMachineStateFileName(entry.Name))
            {
                continue;
            }

            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 || entry.LinkTarget is not null)
            {
                throw new IOException($"Machine state file must not be a reparse point: '{entry.FullName}'.");
            }

            if ((entry.Attributes & FileAttributes.Directory) != 0 || entry is not FileInfo fileInfo)
            {
                throw new IOException($"Machine state entry must be a regular file: '{entry.FullName}'.");
            }

            var fileSecurity = new FileSecurity();
            fileSecurity.SetSecurityDescriptorSddlForm(
                WindowsInstallationPolicy.ProtectedDataFileSddl,
                AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access);
            fileInfo.SetAccessControl(fileSecurity);
        }
    }

    private static void EnsureEventLogSourceRegistered()
    {
        try
        {
            if (!System.Diagnostics.EventLog.SourceExists(TelemetryConstants.WindowsEventLogSourceName))
            {
                System.Diagnostics.EventLog.CreateEventSource(
                    TelemetryConstants.WindowsEventLogSourceName,
                    TelemetryConstants.WindowsEventLogName);
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or InvalidOperationException or ArgumentException or Win32Exception)
        {
            // Never fail installation on an existing EventLog source conflict or restricted registry ACL.
            Console.Error.WriteLine($"Warning: could not register Windows Event Log source '{TelemetryConstants.WindowsEventLogSourceName}': {ex.Message}");
        }
    }

    internal static unsafe void InstallOrRepair(int? requestedStartType = null)
    {
        string executable = Path.Combine(RequireInstalledDirectory(), "EtherBus.Service.exe");
        string dataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "EtherBus");
        SecureMachineStateDirectory(dataDirectory);
        EnsureEventLogSourceRegistered();

        using var manager = PInvoke.OpenSCManager(null, null, 0x0001 | 0x0002);
        if (manager.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        var service = PInvoke.OpenService(manager, ServiceName, ServiceAccess);
        bool created = false;
        if (service.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            service.Dispose();
            if (error != 1060)
            {
                throw new Win32Exception(error);
            }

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
                if (!selected.IsSuccess)
                {
                    throw new ArgumentException(selected.ErrorMessage);
                }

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
                {
                    Console.Error.WriteLine($"Could not roll back new service registration: {Marshal.GetLastPInvokeError()}");
                }

                throw;
            }
        }
    }

    internal static void Uninstall()
    {
        RequireInstalledDirectory();
        using var manager = PInvoke.OpenSCManager(null, null, 0x0001);
        if (manager.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        using var service = PInvoke.OpenService(manager, ServiceName, 0x00010000);
        if (service.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error == 1060)
            {
                return;
            }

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

    internal static async Task<int> InstallDriverAsync(
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? expectedHashes = null)
    {
        string directory = RequireInstalledDirectory();
        string driversDirectory = Path.Combine(directory, "drivers");
        ValidateProtectedDirectory(driversDirectory);

        string infPath = Path.Combine(driversDirectory, "usbip2_ude.inf");
        string sysPath = Path.Combine(driversDirectory, "usbip2_ude.sys");
        string catPath = Path.Combine(driversDirectory, "usbip2_ude.cat");
        string filterInfPath = Path.Combine(driversDirectory, "usbip2_filter.inf");
        string filterSysPath = Path.Combine(driversDirectory, "usbip2_filter.sys");
        string filterCatPath = Path.Combine(driversDirectory, "usbip2_filter.cat");

        // Hold read-only handles across hash verification and installation to close TOCTOU.
        using var infHandle = OpenVerifiedArtifact(infPath, "usbip2_ude.inf", expectedHashes);
        using var sysHandle = OpenVerifiedArtifact(sysPath, "usbip2_ude.sys", expectedHashes);
        using var catHandle = OpenVerifiedArtifact(catPath, "usbip2_ude.cat", expectedHashes);
        using var filterInfHandle = OpenVerifiedArtifact(filterInfPath, "usbip2_filter.inf", expectedHashes);
        using var filterSysHandle = OpenVerifiedArtifact(filterSysPath, "usbip2_filter.sys", expectedHashes);
        using var filterCatHandle = OpenVerifiedArtifact(filterCatPath, "usbip2_filter.cat", expectedHashes);

        string pnpUtilExe = Path.Combine(Environment.SystemDirectory, "pnputil.exe");
        var staged = await RunDriverToolAsync(DriverSetupTool.PnpUtil,
            pnpUtilExe, ["/add-driver", infPath, "/install"], directory, ct).ConfigureAwait(false);
        if (!staged.IsSuccess)
        {
            throw new InvalidOperationException(staged.ErrorMessage);
        }

        bool reboot = staged.Value;
        if (!HubExists())
        {
            reboot |= InstallRootHubDevice(infPath, HubHardwareId);
            if (!HubExists())
            {
                throw new InvalidOperationException("The USB/IP root device was not created.");
            }
        }

        // Install the companion usbip2_filter Extension INF on USB\ROOT_HUB30 so Windows UDECX forwards
        // SET_CONFIGURATION, SET_INTERFACE, and CLEAR_HALT control transfers to remote USB/IP hosts.
        var filterStaged = await RunDriverToolAsync(DriverSetupTool.PnpUtil,
            pnpUtilExe, ["/add-driver", filterInfPath, "/install"], directory, ct).ConfigureAwait(false);
        if (!filterStaged.IsSuccess)
        {
            throw new InvalidOperationException(filterStaged.ErrorMessage);
        }

        reboot |= filterStaged.Value;
        return reboot ? 3010 : 0;
    }

    internal static unsafe bool InstallRootHubDevice(string infPath, string hardwareId)
    {
        var hwIdBytes = WindowsInstallationPolicy.BuildHardwareIdMultiSzBytes(hardwareId);
        if (!hwIdBytes.IsSuccess)
        {
            throw new ArgumentException(hwIdBytes.ErrorMessage, nameof(hardwareId));
        }

        Span<char> className = stackalloc char[(int)PInvoke.MAX_CLASS_NAME_LEN];
        Check(PInvoke.SetupDiGetINFClass(infPath, out Guid classGuid, className, out _));
        int classNameEnd = className.IndexOf('\0');
        string resolvedClassName = (classNameEnd >= 0 ? className[..classNameEnd] : className).ToString();

        using var devInfoSet = PInvoke.SetupDiCreateDeviceInfoList(classGuid, HWND.Null);
        if (devInfoSet.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        var devInfoData = new SP_DEVINFO_DATA { cbSize = (uint)sizeof(SP_DEVINFO_DATA) };
        Check(PInvoke.SetupDiCreateDeviceInfo(
            devInfoSet,
            resolvedClassName,
            classGuid,
            null,
            HWND.Null,
            SETUP_DI_DEVICE_CREATION_FLAGS.DICD_GENERATE_ID,
            ref devInfoData));

        Check(PInvoke.SetupDiSetDeviceRegistryProperty(
            devInfoSet,
            ref devInfoData,
            SETUP_DI_REGISTRY_PROPERTY.SPDRP_HARDWAREID,
            hwIdBytes.Value));

        Check(PInvoke.SetupDiCallClassInstaller(DI_FUNCTION.DIF_REGISTERDEVICE, devInfoSet, devInfoData));

        bool registered = true;
        try
        {
            bool rebootRequired = QueryDeviceInstallRebootRequired(devInfoSet, devInfoData);

            var updated = PInvoke.UpdateDriverForPlugAndPlayDevices(
                HWND.Null,
                hardwareId,
                infPath,
                UPDATEDRIVERFORPLUGANDPLAYDEVICES_FLAGS.INSTALLFLAG_FORCE |
                UPDATEDRIVERFORPLUGANDPLAYDEVICES_FLAGS.INSTALLFLAG_NONINTERACTIVE,
                out var driverReboot);
            int updateError = updated ? 0 : Marshal.GetLastPInvokeError();

            var interpreted = WindowsInstallationPolicy.InterpretSetupApiDriverResult(updated, updateError, driverReboot);
            if (!interpreted.IsSuccess)
            {
                throw new InvalidOperationException(interpreted.ErrorMessage);
            }

            registered = false;
            return rebootRequired || interpreted.Value;
        }
        catch
        {
            if (registered)
            {
                // Clean up the newly registered phantom devnode so failed driver binding never leaves an Unknown Device.
                _ = PInvoke.SetupDiCallClassInstaller(DI_FUNCTION.DIF_REMOVE, devInfoSet, devInfoData);
            }
            throw;
        }
    }

    private static bool QueryDeviceInstallRebootRequired(
        SetupDiDestroyDeviceInfoListSafeHandle devInfoSet,
        in SP_DEVINFO_DATA devInfoData)
    {
        var installParams = new SP_DEVINSTALL_PARAMS_W { cbSize = (uint)Marshal.SizeOf<SP_DEVINSTALL_PARAMS_W>() };
        if (!PInvoke.SetupDiGetDeviceInstallParams(devInfoSet, devInfoData, ref installParams))
        {
            return false;
        }

        const SETUP_DI_DEVICE_INSTALL_FLAGS rebootMask =
            SETUP_DI_DEVICE_INSTALL_FLAGS.DI_NEEDREBOOT | SETUP_DI_DEVICE_INSTALL_FLAGS.DI_NEEDRESTART;
        return (installParams.Flags & rebootMask) != 0;
    }

    private static FileStream OpenVerifiedArtifact(
        string path,
        string artifactKey,
        IReadOnlyDictionary<string, string>? expectedHashes)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException($"Installation artifact must not be a reparse point: '{path}'.");
        }

        if ((attributes & FileAttributes.Directory) != 0)
        {
            throw new IOException($"Installation artifact must be a regular file: '{path}'.");
        }

        var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var info = new FileInfo(path);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null)
            {
                throw new IOException($"Installation artifact must not be a reparse point: '{path}'.");
            }

            string actualHash = Convert.ToHexString(SHA256.HashData(stream));
            if (expectedHashes is not null && expectedHashes.TryGetValue(artifactKey, out string? expectedHash))
            {
                var check = WindowsInstallationPolicy.ValidateArtifactHash(artifactKey, expectedHash, actualHash);
                if (!check.IsSuccess)
                {
                    throw new InvalidDataException(check.ErrorMessage);
                }
            }

            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static async Task<Result<bool>> RunDriverToolAsync(
        DriverSetupTool tool, string executable, string[] arguments, string workingDirectory, CancellationToken ct)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory
        };
        foreach (string argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = info };
        var result = await ProcessRunner.RunCapturedAsync(process, TimeSpan.FromSeconds(120), ct).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return Result<bool>.Fail(result.ErrorCode, result.ErrorMessage);
        }

        var output = result.Value!;
        return WindowsInstallationPolicy.InterpretDriverResult(tool, output.ExitCode, output.StandardOutput, output.StandardError);
    }

    internal enum FilterDriverState
    {
        Missing = 0,
        RebootPending = 1,
        Running = 2
    }

    internal static FilterDriverState GetFilterDriverState()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\usbip2_filter");
            if (key is null)
            {
                return FilterDriverState.Missing;
            }

            using var sc = new ServiceController("usbip2_filter");
            return sc.Status == ServiceControllerStatus.Running
                ? FilterDriverState.Running
                : FilterDriverState.RebootPending;
        }
        catch
        {
            return FilterDriverState.Missing;
        }
    }

    internal static unsafe bool HubExists(bool requireStarted = false)
    {
        using var devices = PInvoke.SetupDiGetClassDevs(null, "ROOT", default,
            SETUP_DI_GET_CLASS_DEVS_FLAGS.DIGCF_ALLCLASSES | SETUP_DI_GET_CLASS_DEVS_FLAGS.DIGCF_PRESENT);
        if (devices.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        byte[] buffer = new byte[65536];
        for (uint index = 0; ; index++)
        {
            var device = new SP_DEVINFO_DATA { cbSize = (uint)sizeof(SP_DEVINFO_DATA) };
            if (!PInvoke.SetupDiEnumDeviceInfo(devices, index, ref device))
            {
                int error = Marshal.GetLastPInvokeError();
                if (error == 259)
                {
                    return false;
                }

                throw new Win32Exception(error);
            }
            if (!PInvoke.SetupDiGetDeviceRegistryProperty(devices, device, SETUP_DI_REGISTRY_PROPERTY.SPDRP_HARDWAREID,
                    out uint type, buffer, out uint size))
            {
                int error = Marshal.GetLastPInvokeError();
                if (error == 13)
                {
                    continue; // Root devices can have no hardware-ID property.
                }

                throw new Win32Exception(error);
            }
            if (type != 7 || size > buffer.Length || size % 2 != 0)
            {
                throw new InvalidDataException("Invalid device hardware-ID property.");
            }

            if (Encoding.Unicode.GetString(buffer, 0, (int)size)
                .Split('\0', StringSplitOptions.RemoveEmptyEntries).Contains(HubHardwareId, StringComparer.OrdinalIgnoreCase))
            {
                if (!requireStarted)
                {
                    return true;
                }

                var result = PInvoke.CM_Get_DevNode_Status(out var status, out var problem, device.DevInst, 0);
                if (result != 0)
                {
                    throw new InvalidOperationException($"Could not query USB/IP device status (CONFIGRET {(uint)result}).");
                }

                if ((status & CM_DEVNODE_STATUS_FLAGS.DN_STARTED) != 0 && problem == 0)
                {
                    return true;
                }
            }
        }
    }

    private static void Check(BOOL success)
    {
        if (!success)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }
}
