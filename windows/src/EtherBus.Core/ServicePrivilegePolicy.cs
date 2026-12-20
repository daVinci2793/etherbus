using System.Text;

namespace EtherBus.Core;

/// <summary>
/// The Windows privileges the EtherBus service registers with the Service Control Manager
/// (SERVICE_CONFIG_REQUIRED_PRIVILEGES_INFO). The service token holds exactly these privileges
/// instead of the full LocalSystem set.
/// </summary>
public static class ServicePrivilegePolicy
{
    // Each entry is exercised by the service:
    //   SeChangeNotify          traverse checking and file change notifications
    //   SeCreateGlobal          Global\ named objects
    //   SeImpersonate           NamedPipeServerStream.RunAsClient for peer identity
    //   SeLoadDriver            PnP driver staging and device creation
    //   SeBackup, SeRestore     reading and rewriting protected state with administrator-only ACLs
    //   SeTakeOwnership         repairing ownership of the machine state directory
    //   SeSecurity              applying protected DACLs and SACL-inclusive security descriptors
    //   SeIncreaseQuota         creating helper processes
    //   SeIncreaseBasePriority  raising the priority of the input-forwarding threads
    //   SeIncreaseWorkingSet    default working set adjustments
    public static IReadOnlyList<string> RequiredPrivileges { get; } =
    [
        "SeChangeNotifyPrivilege",
        "SeCreateGlobalPrivilege",
        "SeImpersonatePrivilege",
        "SeLoadDriverPrivilege",
        "SeBackupPrivilege",
        "SeRestorePrivilege",
        "SeTakeOwnershipPrivilege",
        "SeSecurityPrivilege",
        "SeIncreaseQuotaPrivilege",
        "SeIncreaseBasePriorityPrivilege",
        "SeIncreaseWorkingSetPrivilege"
    ];

    /// <summary>Privileges that allow token forgery, cross-process memory access, or arbitrary identity changes.</summary>
    public static IReadOnlyList<string> ExcludedPrivileges { get; } =
    [
        "SeTcbPrivilege",
        "SeDebugPrivilege",
        "SeAssignPrimaryTokenPrivilege",
        "SeCreateTokenPrivilege",
        "SeSystemEnvironmentPrivilege",
        "SeSyncAgentPrivilege",
        "SeEnableDelegationPrivilege",
        "SeRelabelPrivilege"
    ];

    /// <summary>Encodes names as the double-null-terminated UTF-16 multi-string the SCM expects.</summary>
    public static string ToMultiSz(IEnumerable<string> privileges)
    {
        var builder = new StringBuilder();
        foreach (string privilege in privileges)
        {
            builder.Append(privilege).Append('\0');
        }

        return builder.Append('\0').ToString();
    }
}
