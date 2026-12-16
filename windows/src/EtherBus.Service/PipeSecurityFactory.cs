using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace EtherBus.Service;

/// <summary>
/// Creates least-privilege Windows Named Pipe server instances for Session 0 Service <-> Desktop UI IPC.
/// </summary>
[SupportedOSPlatform("windows")]
public static class PipeSecurityFactory
{
    public static PipeSecurity BuildPipeSecurity()
    {
        var security = new PipeSecurity();

        // Service account (SYSTEM) and local Administrators get full control.
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        // When running interactively in --console dev mode, grant the current user FullControl.
        using var currentIdentity = WindowsIdentity.GetCurrent();
        if (currentIdentity.User is not null)
        {
            security.AddAccessRule(new PipeAccessRule(
                currentIdentity.User,
                PipeAccessRights.FullControl,
                AccessControlType.Allow));
        }

        // Interactive local desktop users receive ReadWrite | Synchronize (0x0012019B),
        // which satisfies CreateFile(GENERIC_READ | GENERIC_WRITE) while strictly excluding
        // PipeAccessRights.CreateNewInstance (0x00000004), Delete, and ChangePermissions.
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
            AccessControlType.Allow));

        // Explicitly deny remote network logons over SMB named pipes.
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Deny));

        return security;
    }

    public static NamedPipeServerStream CreateServerStream(string pipeName, int maxInstances, bool isFirstInstance)
    {
        var options = PipeOptions.Asynchronous | PipeOptions.WriteThrough;
        if (isFirstInstance)
        {
            options |= PipeOptions.FirstPipeInstance;
        }

        return NamedPipeServerStreamAcl.Create(
            pipeName: pipeName,
            direction: PipeDirection.InOut,
            maxNumberOfServerInstances: maxInstances,
            transmissionMode: PipeTransmissionMode.Byte,
            options: options,
            inBufferSize: 64 * 1024,
            outBufferSize: 64 * 1024,
            pipeSecurity: BuildPipeSecurity());
    }
}
