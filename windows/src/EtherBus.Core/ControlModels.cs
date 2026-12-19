namespace EtherBus.Core;

public sealed record ControlIdentity(string Fingerprint);
public sealed record PairedHost(string Fingerprint, string ClientId, IReadOnlyList<string> Hosts, DateTimeOffset PairedAt);
public sealed record PairHostPayload(string Host, string Fingerprint, string Code)
{
    public override string ToString() => "PairHostPayload [private]";
}
public sealed record ForgetHostPayload(string Host, bool LocalOnly = false);
public sealed record SetHostNicknamePayload(string Fingerprint, string? Nickname);
public sealed record MigrateHostAddressPayload(string Fingerprint, string OldHost, string NewHost, bool KeepOldAlias = false);
public sealed record MigrateHostAddressResult(
    PairedHost UpdatedHost,
    int UpdatedFavorites,
    int UpdatedGamepadSlots,
    bool UpdatedDefaultHost,
    int ActiveAttachmentsOnOldHost);
public sealed record FavoriteSaveResponse(string? RemotePolicyError = null);
public sealed record ControlHostStatus(string Host, string? ErrorCode, string Message);
