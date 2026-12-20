using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace EtherBus.Core;

/// <summary>
/// Resolves the identity of the process serving a connected named pipe and applies <see cref="PipeServerTrustPolicy"/>.
/// </summary>
[SupportedOSPlatform("windows")]
public static partial class WindowsPipeServerVerifier
{
    public const string ServiceName = "EtherBusService";

    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const int ScStatusProcessInfo = 0;
    private const uint ServiceRunning = 4;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;

    /// <summary>
    /// Checks the server end of a connected pipe. Any failure to establish identity yields Untrusted.
    /// </summary>
    public static PipeServerVerdict Verify(SafePipeHandle pipe, uint? ownedSidecarPid)
    {
        try
        {
            if (!GetNamedPipeServerProcessId(pipe.DangerousGetHandle(), out uint serverPid))
            {
                return PipeServerVerdict.Untrusted;
            }

            if (!TryQueryServicePid(out uint? servicePid))
            {
                return PipeServerVerdict.Untrusted;
            }

            bool sameUser = servicePid is null && ServerRunsAsCurrentUser(serverPid);
            return PipeServerTrustPolicy.Evaluate(serverPid, servicePid, ownedSidecarPid, sameUser);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            return PipeServerVerdict.Untrusted;
        }
    }

    /// <summary>
    /// Reads the running service process id from the Service Control Manager.
    /// Returns false when the SCM cannot be queried; a stopped or absent service yields true with a null pid.
    /// </summary>
    public static bool TryQueryServicePid(out uint? servicePid)
    {
        servicePid = null;
        nint scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == 0)
        {
            return false;
        }

        try
        {
            nint service = OpenServiceW(scm, ServiceName, ServiceQueryStatus);
            if (service == 0)
            {
                return Marshal.GetLastWin32Error() == 1060; // ERROR_SERVICE_DOES_NOT_EXIST
            }

            try
            {
                if (!QueryServiceStatusEx(service, ScStatusProcessInfo, out ServiceStatusProcess status,
                        (uint)Marshal.SizeOf<ServiceStatusProcess>(), out _))
                {
                    return false;
                }

                if (status.CurrentState == ServiceRunning && status.ProcessId != 0)
                {
                    servicePid = status.ProcessId;
                }

                return true;
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    private static bool ServerRunsAsCurrentUser(uint serverPid)
    {
        nint process = OpenProcess(ProcessQueryLimitedInformation, false, serverPid);
        if (process == 0)
        {
            return false;
        }

        try
        {
            if (!OpenProcessToken(process, TokenQuery, out nint token))
            {
                return false;
            }

            try
            {
                using var serverIdentity = new WindowsIdentity(token);
                using var currentIdentity = WindowsIdentity.GetCurrent();
                return serverIdentity.User is { } serverSid
                    && currentIdentity.User is { } currentSid
                    && serverSid.Equals(currentSid);
            }
            finally
            {
                CloseHandle(token);
            }
        }
        finally
        {
            CloseHandle(process);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
        public uint ProcessId;
        public uint ServiceFlags;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(nint pipe, out uint serverProcessId);

    [LibraryImport("advapi32.dll", EntryPoint = "OpenSCManagerW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint OpenSCManagerW(string? machineName, string? databaseName, uint access);

    [LibraryImport("advapi32.dll", EntryPoint = "OpenServiceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint OpenServiceW(nint scManager, string serviceName, uint access);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryServiceStatusEx(nint service, int infoLevel, out ServiceStatusProcess buffer, uint bufferSize, out uint bytesNeeded);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseServiceHandle(nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint process, uint access, out nint token);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
