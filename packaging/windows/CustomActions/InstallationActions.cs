using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.JobObjects;
using Windows.Win32.System.Services;
using WixToolset.Dtf.WindowsInstaller;

namespace EtherBus.CustomActions;

public static class InstallationActions
{
    private const string ServiceName = "EtherBusService";
    private const string EtherBusRegistryKey = @"Software\EtherBus";
    private const string VolatileRebootsSubKey = "VolatileReboots";
    private const string DriverRebootSubKey = "DriverReboot";
    private const string DriverRebootValueName = "Required";
    private const string LocalSystemSid = "S-1-5-18";
    private const string BuiltinAdministratorsSid = "S-1-5-32-544";
    private const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    private const string CreatorOwnerSid = "S-1-3-0";
    private const uint NonAdminForbiddenWriteMask = 0x520D0156u;

    [CustomAction]
    public static unsafe ActionResult PrepareServiceRollback(Session session)
    {
        try
        {
            using var manager = PInvoke.OpenSCManager(null, null, 1);
            if (manager.IsInvalid)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            using var service = PInvoke.OpenService(manager, ServiceName, 1);
            if (service.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                if (error == 1060)
                {
                    return ActionResult.Success;
                }

                throw new Win32Exception(error);
            }
            using var controller = new ServiceController(ServiceName);
            byte* buffer = stackalloc byte[8192];
            Check(PInvoke.QueryServiceConfig2W(service, SERVICE_CONFIG.SERVICE_CONFIG_FAILURE_ACTIONS, buffer, 8192, out _));
            var recovery = (SERVICE_FAILURE_ACTIONSW*)buffer;
            var snapshot = new ServiceSnapshot
            {
                StartType = (int)controller.StartType,
                WasRunning = controller.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending,
                ResetPeriod = recovery->dwResetPeriod,
                Command = recovery->lpCommand.ToString(),
                RebootMessage = recovery->lpRebootMsg.ToString(),
                Actions = new uint[checked((int)recovery->cActions * 2)]
            };
            for (int index = 0; index < recovery->cActions; index++)
            {
                snapshot.Actions[index * 2] = (uint)recovery->lpsaActions[index].Type;
                snapshot.Actions[index * 2 + 1] = recovery->lpsaActions[index].Delay;
            }
            Check(PInvoke.QueryServiceConfig2W(service, SERVICE_CONFIG.SERVICE_CONFIG_DELAYED_AUTO_START_INFO, buffer, 8192, out _));
            snapshot.Delayed = ((SERVICE_DELAYED_AUTO_START_INFO*)buffer)->fDelayedAutostart;
            Check(PInvoke.QueryServiceConfig2W(service, SERVICE_CONFIG.SERVICE_CONFIG_REQUIRED_PRIVILEGES_INFO, buffer, 8192, out _));
            snapshot.RequiredPrivileges = ReadMultiSz(((SERVICE_REQUIRED_PRIVILEGES_INFOW*)buffer)->pmszRequiredPrivileges);
            using var output = new MemoryStream();
            new DataContractJsonSerializer(typeof(ServiceSnapshot)).WriteObject(output, snapshot);
            session["RollbackServiceConfiguration"] = new CustomActionData
            {
                ["snapshot"] = Convert.ToBase64String(output.ToArray())
            }.ToString();
            return ActionResult.Success;
        }
        catch (Exception ex)
        {
            session.Log("Could not capture service rollback configuration: {0}", ex.Message);
            return ActionResult.Failure;
        }
    }

    [CustomAction]
    public static unsafe ActionResult RollbackServiceConfiguration(Session session)
    {
        try
        {
            using var input = new MemoryStream(Convert.FromBase64String(session.CustomActionData["snapshot"]));
            var snapshot = (ServiceSnapshot)new DataContractJsonSerializer(typeof(ServiceSnapshot)).ReadObject(input);
            using var manager = PInvoke.OpenSCManager(null, null, 1);
            if (manager.IsInvalid)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            using var service = PInvoke.OpenService(manager, ServiceName, 0x0002 | 0x0010);
            if (service.IsInvalid)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            using var controller = new ServiceController(ServiceName);
            if (!snapshot.WasRunning && controller.Status != ServiceControllerStatus.Stopped)
            {
                controller.Stop();
                controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
            }
            Check(PInvoke.ChangeServiceConfig(service, (ENUM_SERVICE_TYPE)uint.MaxValue,
                (SERVICE_START_TYPE)snapshot.StartType, (SERVICE_ERROR)uint.MaxValue, null, null, null, null, null, null));
            var delayed = new SERVICE_DELAYED_AUTO_START_INFO { fDelayedAutostart = snapshot.Delayed };
            Check(PInvoke.ChangeServiceConfig2W(service, SERVICE_CONFIG.SERVICE_CONFIG_DELAYED_AUTO_START_INFO, &delayed));
            var actions = new SC_ACTION[Math.Max(1, snapshot.Actions.Length / 2)];
            for (int index = 0; index < snapshot.Actions.Length / 2; index++)
            {
                actions[index] = new SC_ACTION { Type = (SC_ACTION_TYPE)snapshot.Actions[index * 2], Delay = snapshot.Actions[index * 2 + 1] };
            }

            fixed (SC_ACTION* nativeActions = actions)
            fixed (char* command = snapshot.Command ?? "")
            fixed (char* rebootMessage = snapshot.RebootMessage ?? "")
            {
                var recovery = new SERVICE_FAILURE_ACTIONSW
                {
                    dwResetPeriod = snapshot.ResetPeriod,
                    cActions = (uint)(snapshot.Actions.Length / 2),
                    lpsaActions = nativeActions,
                    lpCommand = command,
                    lpRebootMsg = rebootMessage
                };
                Check(PInvoke.ChangeServiceConfig2W(service, SERVICE_CONFIG.SERVICE_CONFIG_FAILURE_ACTIONS, &recovery));
            }

            // An empty multi-string restores the unrestricted default of installs that predate required privileges.
            fixed (char* privileges = string.IsNullOrEmpty(snapshot.RequiredPrivileges) ? "\0" : snapshot.RequiredPrivileges)
            {
                var required = new SERVICE_REQUIRED_PRIVILEGES_INFOW { pmszRequiredPrivileges = privileges };
                Check(PInvoke.ChangeServiceConfig2W(service, SERVICE_CONFIG.SERVICE_CONFIG_REQUIRED_PRIVILEGES_INFO, &required));
            }
            if (snapshot.WasRunning && controller.Status != ServiceControllerStatus.Running)
            {
                if (controller.Status == ServiceControllerStatus.StopPending)
                {
                    controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                }

                if (snapshot.StartType == (int)ServiceStartMode.Disabled)
                {
                    Check(PInvoke.ChangeServiceConfig(service, (ENUM_SERVICE_TYPE)uint.MaxValue,
                        SERVICE_START_TYPE.SERVICE_DEMAND_START, (SERVICE_ERROR)uint.MaxValue, null, null, null, null, null, null));
                }

                try
                {
                    controller.Refresh();
                    if (controller.Status == ServiceControllerStatus.Stopped)
                    {
                        controller.Start();
                    }

                    controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
                }
                finally
                {
                    if (snapshot.StartType == (int)ServiceStartMode.Disabled)
                    {
                        Check(PInvoke.ChangeServiceConfig(service, (ENUM_SERVICE_TYPE)uint.MaxValue,
                            SERVICE_START_TYPE.SERVICE_DISABLED, (SERVICE_ERROR)uint.MaxValue, null, null, null, null, null, null));
                    }
                }
            }
            return ActionResult.Success;
        }
        catch (Exception ex)
        {
            session.Log("Could not restore service configuration during rollback: {0}", ex.Message);
            return ActionResult.Failure;
        }
    }

    [CustomAction]
    public static ActionResult InstallUsbIpDriver(Session session)
    {
        try
        {
            _ = Guid.Parse(session.CustomActionData["ProductCode"]);
            string directory = GetInstallDirectory();
            string driversDirectory = Path.Combine(directory, "drivers");
            ValidateProtectedInstallDirectory(directory);
            ValidateProtectedInstallDirectory(driversDirectory);

            var pinnedArtifacts = new[]
            {
                new PinnedArtifact(Path.Combine(driversDirectory, "usbip2_ude.inf"), session.CustomActionData["UdeInfHash"], "drivers\\usbip2_ude.inf"),
                new PinnedArtifact(Path.Combine(driversDirectory, "usbip2_ude.sys"), session.CustomActionData["UdeSysHash"], "drivers\\usbip2_ude.sys"),
                new PinnedArtifact(Path.Combine(driversDirectory, "usbip2_ude.cat"), session.CustomActionData["UdeCatHash"], "drivers\\usbip2_ude.cat"),
                new PinnedArtifact(Path.Combine(driversDirectory, "usbip2_filter.inf"), session.CustomActionData["FilterInfHash"], "drivers\\usbip2_filter.inf"),
                new PinnedArtifact(Path.Combine(driversDirectory, "usbip2_filter.sys"), session.CustomActionData["FilterSysHash"], "drivers\\usbip2_filter.sys"),
                new PinnedArtifact(Path.Combine(driversDirectory, "usbip2_filter.cat"), session.CustomActionData["FilterCatHash"], "drivers\\usbip2_filter.cat")
            };

            int exitCode = RunInstalledHelper(session, "--install-driver", pinnedArtifacts);
            if (exitCode == 3010)
            {
                RecordPendingDriverReboot();
            }
            else if (exitCode != 0)
            {
                return ActionResult.Failure;
            }

            // Preserve any existing volatile Required=1 marker across pre-reboot repairs or upgrades.
            return ActionResult.Success;
        }
        catch (Exception ex)
        {
            session.Log("Driver installation failed: {0}", ex.Message);
            return ActionResult.Failure;
        }
    }

    [CustomAction]
    public static ActionResult ConfigureService(Session session)
    {
        try
        {
            string mode = session.CustomActionData["StartMode"].TrimStart('#');
            if (mode is not "" and not "2" and not "3" and not "4")
            {
                throw new InvalidDataException("Invalid service startup mode.");
            }

            return RunInstalledHelper(session, "--install --start-mode=" + mode, []) == 0
                ? ActionResult.Success : ActionResult.Failure;
        }
        catch (Exception ex)
        {
            session.Log("Service configuration failed: {0}", ex.Message);
            return ActionResult.Failure;
        }
    }

    private static string GetInstallDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EtherBus");

    private static void RecordPendingDriverReboot()
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var etherBus = hklm.CreateSubKey(EtherBusRegistryKey) ?? throw new InvalidOperationException("Could not open EtherBus registry key.");
        using var volatileRoot = etherBus.CreateSubKey(
            VolatileRebootsSubKey,
            RegistryKeyPermissionCheck.ReadWriteSubTree,
            RegistryOptions.Volatile) ?? throw new InvalidOperationException("Could not create volatile reboot root key.");
        using var marker = volatileRoot.CreateSubKey(
            DriverRebootSubKey,
            RegistryKeyPermissionCheck.ReadWriteSubTree,
            RegistryOptions.Volatile) ?? throw new InvalidOperationException("Could not create volatile reboot marker key.");
        marker.SetValue(DriverRebootValueName, 1, RegistryValueKind.DWord);
    }

    private static bool IsTrustedAdminSid(string sid)
    {
        if (string.IsNullOrWhiteSpace(sid))
        {
            return false;
        }

        return sid.Equals(LocalSystemSid, StringComparison.OrdinalIgnoreCase)
            || sid.Equals(BuiltinAdministratorsSid, StringComparison.OrdinalIgnoreCase)
            || sid.Equals(TrustedInstallerSid, StringComparison.OrdinalIgnoreCase);
    }

    private static void ValidateProtectedInstallDirectory(string directoryPath)
    {
        if (!Directory.Exists(directoryPath))
        {
            throw new DirectoryNotFoundException($"Protected installation directory does not exist: '{directoryPath}'.");
        }

        var info = new DirectoryInfo(directoryPath);
        if ((info.Attributes & System.IO.FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException($"Installation directory must not be a reparse point: '{directoryPath}'.");
        }

        var security = Directory.GetAccessControl(directoryPath, AccessControlSections.Owner | AccessControlSections.Access);
        string ownerSid = security.GetOwner(typeof(SecurityIdentifier))?.Value;
        if (!IsTrustedAdminSid(ownerSid))
        {
            throw new InvalidOperationException(
                $"Installation directory '{directoryPath}' must be owned by TrustedInstaller, SYSTEM, or Administrators.");
        }

        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        foreach (FileSystemAccessRule rule in rules)
        {
            if (rule.AccessControlType != AccessControlType.Allow)
            {
                continue;
            }

            string sid = rule.IdentityReference.Value;
            if (IsTrustedAdminSid(sid))
            {
                continue;
            }

            bool isInheritOnly = (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0;
            if (string.Equals(sid, CreatorOwnerSid, StringComparison.OrdinalIgnoreCase) && isInheritOnly)
            {
                continue;
            }

            uint mask = unchecked((uint)rule.FileSystemRights);
            if ((mask & NonAdminForbiddenWriteMask) != 0)
            {
                throw new InvalidOperationException(
                    $"Installation directory '{directoryPath}' grants write permissions to untrusted principal '{sid}'.");
            }
        }
    }

    private static bool IsSha256Hex(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length != 64)
        {
            return false;
        }

        foreach (char ch in value)
        {
            bool isHex = ch is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';
            if (!isHex)
            {
                return false;
            }
        }
        return true;
    }

    private static FileStream OpenAndVerifyArtifact(string path, string expectedHash, string label)
    {
        if (!IsSha256Hex(expectedHash))
        {
            throw new InvalidDataException($"Missing or invalid pinned SHA-256 hash for '{label}'.");
        }

        var attributes = File.GetAttributes(path);
        if ((attributes & System.IO.FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException($"Installation artifact must not be a reparse point: '{path}'.");
        }

        if ((attributes & System.IO.FileAttributes.Directory) != 0)
        {
            throw new IOException($"Installation artifact must be a regular file: '{path}'.");
        }

        var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if ((File.GetAttributes(path) & System.IO.FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException($"Installation artifact must not be a reparse point: '{path}'.");
            }

            using var sha256 = SHA256.Create();
            string actualHash = BitConverter.ToString(sha256.ComputeHash(stream)).Replace("-", "");
            if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Installed artifact '{label}' differs from this MSI. Close EtherBus and retry with a newer release; a locked or same-version file may still be on disk.");
            }

            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static unsafe int RunInstalledHelper(Session session, string arguments, IReadOnlyList<PinnedArtifact> additionalArtifacts)
    {
        string directory = GetInstallDirectory();
        ValidateProtectedInstallDirectory(directory);
        string executable = Path.Combine(directory, "EtherBus.Service.exe");

        var lockedStreams = new List<FileStream>(1 + additionalArtifacts.Count);
        try
        {
            lockedStreams.Add(OpenAndVerifyArtifact(executable, session.CustomActionData["ExpectedHash"], "EtherBus.Service.exe"));
            foreach (var artifact in additionalArtifacts)
            {
                lockedStreams.Add(OpenAndVerifyArtifact(artifact.Path, artifact.ExpectedHash, artifact.Label));
            }

            string gateName = @"Local\EtherBus.DriverSetup." + Guid.NewGuid().ToString("N");
            using var gate = new EventWaitHandle(false, EventResetMode.ManualReset, gateName);
            using var job = PInvoke.CreateJobObject(null, null);
            if (job.IsInvalid)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            Check(PInvoke.SetInformationJobObject(job, JOBOBJECTINFOCLASS.JobObjectExtendedLimitInformation,
                new ReadOnlySpan<byte>(&limits, sizeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION))));
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo(executable, arguments + " --job-gate=" + gateName)
                {
                    WorkingDirectory = directory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            var diagnostic = new StringBuilder();
            void Capture(object sender, DataReceivedEventArgs args)
            {
                if (args.Data == null)
                {
                    return;
                }

                lock (diagnostic)
                {
                    if (diagnostic.Length < 16384)
                    {
                        diagnostic.AppendLine(args.Data.Substring(0, Math.Min(args.Data.Length, 16384 - diagnostic.Length)));
                    }
                }
            }
            process.OutputDataReceived += Capture;
            process.ErrorDataReceived += Capture;
            if (!process.Start())
            {
                throw new InvalidOperationException("Could not start installation maintenance.");
            }

            try
            {
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                using var handle = new Microsoft.Win32.SafeHandles.SafeProcessHandle(process.Handle, false);
                Check(PInvoke.AssignProcessToJobObject(job, handle));
                // The helper waits before spawning driver tools, closing the job-assignment race.
                gate.Set();
                if (!process.WaitForExit(300000))
                {
                    throw new System.TimeoutException("Installation maintenance exceeded five minutes.");
                }

                job.Dispose();
                process.WaitForExit();
                if (process.ExitCode is not 0 and not 3010)
                {
                    lock (diagnostic)
                    {
                        session.Log("Installation maintenance failed with {0}: {1}", process.ExitCode, diagnostic.ToString());
                    }
                }
                return process.ExitCode;
            }
            finally
            {
                job.Dispose();
                if (!process.HasExited)
                {
                    process.Kill();
                    process.WaitForExit(5000);
                }
            }
        }
        finally
        {
            foreach (var stream in lockedStreams)
            {
                stream.Dispose();
            }
        }
    }

    [CustomAction]
    public static ActionResult ReportDriverReboot(Session session)
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var marker = hklm.OpenSubKey(EtherBusRegistryKey + "\\" + VolatileRebootsSubKey + "\\" + DriverRebootSubKey);
        if (marker?.GetValue(DriverRebootValueName) is int value && value == 1)
        {
            session.SetMode(InstallRunMode.RebootAtEnd, true);
            using var message = new Record(0) { FormatString = "EtherBus setup requires a Windows restart to finish driver installation. Restart at a convenient time." };
            session.Message(InstallMessage.Warning, message);
        }
        return ActionResult.Success;
    }

    private static unsafe string ReadMultiSz(char* value)
    {
        if (value == null || *value == '\0')
        {
            return string.Empty;
        }

        int length = 0;
        while (value[length] != '\0' || value[length + 1] != '\0')
        {
            length++;
        }

        return new string(value, 0, length + 2);
    }

    private static void Check(BOOL success)
    {
        if (!success)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    private sealed class PinnedArtifact(string path, string expectedHash, string label)
    {
        public string Path { get; } = path;
        public string ExpectedHash { get; } = expectedHash;
        public string Label { get; } = label;
    }

    [DataContract]
    public sealed class ServiceSnapshot
    {
        [DataMember] public int StartType { get; set; }
        [DataMember] public bool Delayed { get; set; }
        [DataMember] public bool WasRunning { get; set; }
        [DataMember] public uint ResetPeriod { get; set; }
        [DataMember] public uint[] Actions { get; set; }
        [DataMember] public string Command { get; set; }
        [DataMember] public string RebootMessage { get; set; }
        [DataMember] public string RequiredPrivileges { get; set; }
    }
}
