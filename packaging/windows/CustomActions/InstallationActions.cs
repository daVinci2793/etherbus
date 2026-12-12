using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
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
    private const string RebootMarkerRoot = @"Software\EtherBus\InstallerReboots\";

    [CustomAction]
    public static unsafe ActionResult PrepareServiceRollback(Session session)
    {
        try
        {
            using var manager = PInvoke.OpenSCManager(null, null, 1);
            if (manager.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            using var service = PInvoke.OpenService(manager, ServiceName, 1);
            if (service.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                if (error == 1060) return ActionResult.Success;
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
            for (var index = 0; index < recovery->cActions; index++)
            {
                snapshot.Actions[index * 2] = (uint)recovery->lpsaActions[index].Type;
                snapshot.Actions[index * 2 + 1] = recovery->lpsaActions[index].Delay;
            }
            Check(PInvoke.QueryServiceConfig2W(service, SERVICE_CONFIG.SERVICE_CONFIG_DELAYED_AUTO_START_INFO, buffer, 8192, out _));
            snapshot.Delayed = ((SERVICE_DELAYED_AUTO_START_INFO*)buffer)->fDelayedAutostart;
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
            if (manager.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            using var service = PInvoke.OpenService(manager, ServiceName, 0x0002 | 0x0010);
            if (service.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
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
            for (var index = 0; index < snapshot.Actions.Length / 2; index++)
                actions[index] = new SC_ACTION { Type = (SC_ACTION_TYPE)snapshot.Actions[index * 2], Delay = snapshot.Actions[index * 2 + 1] };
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
            controller.Refresh();
            if (snapshot.WasRunning && controller.Status != ServiceControllerStatus.Running)
            {
                if (controller.Status == ServiceControllerStatus.StopPending)
                    controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                if (snapshot.StartType == (int)ServiceStartMode.Disabled)
                    Check(PInvoke.ChangeServiceConfig(service, (ENUM_SERVICE_TYPE)uint.MaxValue,
                        SERVICE_START_TYPE.SERVICE_DEMAND_START, (SERVICE_ERROR)uint.MaxValue, null, null, null, null, null, null));
                try
                {
                    controller.Refresh();
                    if (controller.Status == ServiceControllerStatus.Stopped) controller.Start();
                    controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
                }
                finally
                {
                    if (snapshot.StartType == (int)ServiceStartMode.Disabled)
                        Check(PInvoke.ChangeServiceConfig(service, (ENUM_SERVICE_TYPE)uint.MaxValue,
                            SERVICE_START_TYPE.SERVICE_DISABLED, (SERVICE_ERROR)uint.MaxValue, null, null, null, null, null, null));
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
    public static unsafe ActionResult InstallUsbIpDriver(Session session)
    {
        try
        {
            var productCode = Guid.Parse(session.CustomActionData["ProductCode"]).ToString("B");
            using var marker = Registry.LocalMachine.CreateSubKey(RebootMarkerRoot + productCode);
            marker.SetValue("Required", 0, RegistryValueKind.DWord);
            var exitCode = RunInstalledHelper(session, "--install-driver");
            if (exitCode == 3010) marker.SetValue("Required", 1, RegistryValueKind.DWord);
            else if (exitCode != 0) return ActionResult.Failure;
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
            var mode = session.CustomActionData["StartMode"].TrimStart('#');
            if (mode != "" && mode != "2" && mode != "3" && mode != "4")
                throw new InvalidDataException("Invalid service startup mode.");
            return RunInstalledHelper(session, "--install --start-mode=" + mode) == 0
                ? ActionResult.Success : ActionResult.Failure;
        }
        catch (Exception ex)
        {
            session.Log("Service configuration failed: {0}", ex.Message);
            return ActionResult.Failure;
        }
    }

    private static unsafe int RunInstalledHelper(Session session, string arguments)
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EtherBus");
        var executable = Path.Combine(directory, "EtherBus.Service.exe");
        using var payload = File.Open(executable, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var hash = SHA256.Create();
        var actualHash = BitConverter.ToString(hash.ComputeHash(payload)).Replace("-", "");
        if (!string.Equals(actualHash, session.CustomActionData["ExpectedHash"], StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Installed maintenance payload differs from this MSI. Close EtherBus and retry with a newer release; a locked or same-version executable may still be on disk.");
        var gateName = @"Local\EtherBus.DriverSetup." + Guid.NewGuid().ToString("N");
        using var gate = new EventWaitHandle(false, EventResetMode.ManualReset, gateName);
        using var job = PInvoke.CreateJobObject(null, null);
        if (job.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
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
            if (args.Data == null) return;
            lock (diagnostic)
                if (diagnostic.Length < 16384)
                    diagnostic.AppendLine(args.Data.Substring(0, Math.Min(args.Data.Length, 16384 - diagnostic.Length)));
        }
        process.OutputDataReceived += Capture;
        process.ErrorDataReceived += Capture;
        if (!process.Start()) throw new InvalidOperationException("Could not start installation maintenance.");
        try
        {
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            using var handle = new Microsoft.Win32.SafeHandles.SafeProcessHandle(process.Handle, false);
            Check(PInvoke.AssignProcessToJobObject(job, handle));
            // The helper waits before spawning driver tools, closing the job-assignment race.
            gate.Set();
            if (!process.WaitForExit(300000))
                throw new System.TimeoutException("Installation maintenance exceeded five minutes.");
            job.Dispose();
            process.WaitForExit();
            if (process.ExitCode != 0 && process.ExitCode != 3010)
            {
                lock (diagnostic)
                    session.Log("Installation maintenance failed with {0}: {1}", process.ExitCode, diagnostic.ToString());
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

    [CustomAction]
    public static ActionResult ReportDriverReboot(Session session)
    {
        var productCode = Guid.Parse(session["ProductCode"]).ToString("B");
        using var marker = Registry.LocalMachine.OpenSubKey(RebootMarkerRoot + productCode);
        if (marker?.GetValue("Required") is int value && value == 1)
        {
            session.SetMode(InstallRunMode.RebootAtEnd, true);
            using var message = new Record(0) { FormatString = "EtherBus setup requires a Windows restart to finish driver installation. Restart at a convenient time." };
            session.Message(InstallMessage.Warning, message);
        }
        return ActionResult.Success;
    }

    private static void Check(BOOL success)
    {
        if (!success) throw new Win32Exception(Marshal.GetLastWin32Error());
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
    }
}
