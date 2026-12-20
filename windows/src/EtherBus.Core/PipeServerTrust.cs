namespace EtherBus.Core;

public enum PipeServerVerdict
{
    Trusted,
    Untrusted
}

/// <summary>
/// Decides whether the process behind a connected named pipe is an EtherBus service endpoint the client may
/// talk to. The well-known pipe name can be claimed by any local process, so identity comes from the process,
/// never from the name.
/// </summary>
public static class PipeServerTrustPolicy
{
    /// <param name="serverPid">Process serving the connected pipe instance.</param>
    /// <param name="servicePid">Process id the Service Control Manager reports for the running EtherBus service, or null when it is not running.</param>
    /// <param name="ownedSidecarPid">Ephemeral service process this client launched, or null.</param>
    /// <param name="serverRunsAsClientUser">True only when the server token is known to belong to the client's own user.</param>
    public static PipeServerVerdict Evaluate(uint serverPid, uint? servicePid, uint? ownedSidecarPid, bool serverRunsAsClientUser)
    {
        if (servicePid is { } service)
        {
            return serverPid == service || serverPid == ownedSidecarPid
                ? PipeServerVerdict.Trusted
                : PipeServerVerdict.Untrusted;
        }

        return ownedSidecarPid is { } sidecar
            ? serverPid == sidecar ? PipeServerVerdict.Trusted : PipeServerVerdict.Untrusted
            : serverRunsAsClientUser ? PipeServerVerdict.Trusted : PipeServerVerdict.Untrusted;
    }
}
