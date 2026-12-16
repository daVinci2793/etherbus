namespace EtherBus.Core;

public static class UnixPeerPolicy
{
    public static bool IsAllowed(uint serviceUid, uint peerUid, uint peerGid, uint? controlGroup,
        ReadOnlySpan<uint> supplementaryGroups)
    {
        if (serviceUid != 0)
        {
            return peerUid == serviceUid;
        }

        return peerUid == 0 || controlGroup is uint group &&
            (peerGid == group || supplementaryGroups.Contains(group));
    }
}
