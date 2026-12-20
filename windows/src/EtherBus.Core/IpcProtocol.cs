using System.Buffers.Binary;
using System.Text.Json;

namespace EtherBus.Core;

public static class IpcConstants
{
    public const string PipeName = "EtherBus.Control.v1";
    public const int ProtocolVersion = 1;
    public const int MaxFrameBytes = 256 * 1024;
}

public static class IpcCommands
{
    public const string GetHealth = "GetHealth";
    public const string GetSnapshot = "GetSnapshot";
    public const string QueryHost = "QueryHost";
    public const string RemoveHost = "RemoveHost";
    public const string AttachDevice = "AttachDevice";
    public const string DetachPort = "DetachPort";
    public const string DetachAll = "DetachAll";
    public const string SaveFavorite = "SaveFavorite";
    public const string RemoveFavorite = "RemoveFavorite";
    public const string GetConfig = "GetConfig";
    public const string UpdateConfig = "UpdateConfig";
    public const string ScanLan = "ScanLan";
    public const string GetDriverStatus = "GetDriverStatus";
    public const string GetGamepadSlots = "GetGamepadSlots";
    public const string ConfigureGamepadSlots = "ConfigureGamepadSlots";
    public const string NeutralizeSlot = "NeutralizeSlot";
    public const string GetGamepadLiveStates = "GetGamepadLiveStates";
    public const string TestGamepadRumble = "TestGamepadRumble";
    public const string InspectControlIdentity = "InspectControlIdentity";
    public const string PairHost = "PairHost";
    public const string ForgetHost = "ForgetHost";
    public const string ListPairedHosts = "ListPairedHosts";
    public const string VerifyPairedHosts = "VerifyPairedHosts";
    public const string SetHostNickname = "SetHostNickname";
    public const string MigrateHostAddress = "MigrateHostAddress";
    public const string GetHubStatus = "GetHubStatus";
    public const string ListHubDevices = "ListHubDevices";
    public const string ListHubPeers = "ListHubPeers";
    public const string ValidateHubConfig = "ValidateHubConfig";
    public const string CreateHubPairingCode = "CreateHubPairingCode";
    public const string RevokeHubPeer = "RevokeHubPeer";
    public const string ForceDetachHubDevice = "ForceDetachHubDevice";
    public const string GetMetrics = "GetMetrics";
    public const string QueryRemoteMetrics = "QueryRemoteMetrics";

    private static readonly HashSet<string> KnownCommands = new(StringComparer.Ordinal)
    {
        GetHealth,
        GetSnapshot,
        QueryHost,
        RemoveHost,
        AttachDevice,
        DetachPort,
        DetachAll,
        SaveFavorite,
        RemoveFavorite,
        GetConfig,
        UpdateConfig,
        ScanLan,
        GetDriverStatus,
        GetGamepadSlots,
        ConfigureGamepadSlots,
        NeutralizeSlot,
        GetGamepadLiveStates,
        TestGamepadRumble,
        InspectControlIdentity,
        PairHost,
        ForgetHost,
        ListPairedHosts,
        VerifyPairedHosts,
        SetHostNickname,
        MigrateHostAddress,
        GetHubStatus,
        ListHubDevices,
        ListHubPeers,
        ValidateHubConfig,
        CreateHubPairingCode,
        RevokeHubPeer,
        ForceDetachHubDevice,
        GetMetrics,
        QueryRemoteMetrics
    };

    public static bool IsKnownCommand(string? command) =>
        !string.IsNullOrEmpty(command) && KnownCommands.Contains(command);
}

public sealed record IpcRequest(
    string RequestId,
    string Command,
    string? PayloadJson = null,
    int ProtocolVersion = IpcConstants.ProtocolVersion);

public sealed record IpcResponse(
    string RequestId,
    bool Ok,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    string? PayloadJson = null,
    int ProtocolVersion = IpcConstants.ProtocolVersion);

public sealed record ServiceHealth(
    int Pid,
    string ServiceAccount,
    string Version,
    bool IsElevated,
    int AttachedPortCount,
    DateTimeOffset StartedAtUtc,
    bool IsWindowsService = false,
    string? ConfigurationError = null);

public sealed record QueryHostPayload(string ServerIp);
public sealed record AttachDevicePayload(string ServerIp, string BusId, string? Description = null, string? ReceiveMode = null);
public sealed record DetachPortPayload(int Port);
public sealed record RemoveFavoritePayload(string ServerIp, string BusId, string? HardwareId = null);
public sealed record GamepadSlotsResponse(string BackendName, bool BackendReady, string BackendStatus, IReadOnlyList<GamepadSlotStatus> Slots, bool SupportsRumble = false, IReadOnlyList<ControlHostStatus>? Hosts = null);
public sealed record ConfigureGamepadSlotsPayload(IReadOnlyList<GamepadSlotConfig> Slots);
public sealed record NeutralizeSlotPayload(int SlotIndex);
public sealed record CreateHubPairingCodePayload(int TtlSeconds = HubPairingCode.DefaultTtlSeconds);
public sealed record RevokeHubPeerPayload(string ClientId);
public sealed record ForceDetachHubDevicePayload(string BusId);
public sealed record ValidateHubConfigPayload(string? FilePath = null);

/// <summary>
/// Bounded 4-byte little-endian length-prefixed JSON framing over local Named Pipes.
/// </summary>
public static class IpcFraming
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private const int MaxEchoedRequestIdChars = 128;

    /// <summary>
    /// Pure encoder: length prefix plus JSON payload, or `FRAME_BOUNDS` when the payload exceeds
    /// <see cref="IpcConstants.MaxFrameBytes"/>.
    /// </summary>
    public static Result<byte[]> EncodeFrame<T>(T message)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
        if (payload.Length > IpcConstants.MaxFrameBytes)
        {
            return Result<byte[]>.Fail("FRAME_BOUNDS", $"IPC frame size {payload.Length} exceeds max {IpcConstants.MaxFrameBytes} bytes.");
        }

        byte[] frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, payload.Length);
        payload.CopyTo(frame.AsSpan(4));
        return Result<byte[]>.Ok(frame);
    }

    /// <summary>
    /// Total encoder for server replies: an oversized response is replaced by a small
    /// `RESPONSE_TOO_LARGE` error so the caller always receives a well-formed frame.
    /// </summary>
    public static byte[] EncodeResponseFrameBounded(IpcResponse response)
    {
        var encoded = EncodeFrame(response);
        if (encoded.IsSuccess)
        {
            return encoded.Value!;
        }

        string echoedId = response.RequestId is { Length: <= MaxEchoedRequestIdChars } id ? id : string.Empty;
        var fallback = new IpcResponse(
            echoedId,
            false,
            "RESPONSE_TOO_LARGE",
            $"The response exceeds the {IpcConstants.MaxFrameBytes}-byte IPC frame limit.");
        return EncodeFrame(fallback).Value!;
    }

    public static async Task WriteFrameAsync<T>(Stream stream, T message, CancellationToken ct)
    {
        var encoded = EncodeFrame(message);
        if (!encoded.IsSuccess)
        {
            throw new InvalidOperationException(encoded.ErrorMessage);
        }

        await WriteEncodedFrameAsync(stream, encoded.Value!, ct).ConfigureAwait(false);
    }

    public static async Task WriteEncodedFrameAsync(Stream stream, byte[] frame, CancellationToken ct)
    {
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<Result<T>> ReadFrameAsync<T>(Stream stream, CancellationToken ct)
    {
        byte[] header = new byte[4];
        if (!await ReadExactAsync(stream, header, ct).ConfigureAwait(false))
        {
            return Result<T>.Fail("EOF", "Pipe closed before frame header.");
        }

        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > IpcConstants.MaxFrameBytes)
        {
            return Result<T>.Fail("FRAME_BOUNDS", $"Invalid IPC frame length: {length}.");
        }

        byte[] buffer = new byte[length];
        if (!await ReadExactAsync(stream, buffer, ct).ConfigureAwait(false))
        {
            return Result<T>.Fail("EOF", "Pipe closed mid-frame.");
        }

        try
        {
            var value = JsonSerializer.Deserialize<T>(buffer, JsonOptions);
            return value is null
                ? Result<T>.Fail("DESERIALIZE_NULL", "IPC frame deserialized to null.")
                : Result<T>.Ok(value);
        }
        catch (JsonException ex)
        {
            return Result<T>.Fail("DESERIALIZE_ERROR", ex.Message);
        }
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            offset += read;
        }
        return true;
    }
}
