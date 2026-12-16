using System.Buffers.Binary;
using System.Security.Cryptography;

namespace EtherBus.Core;

public enum GamepadUdpMessageType : byte
{
    State = 0x01,
    Heartbeat = 0x02,
    Disconnect = 0x03,
    Rumble = 0x10
}

public sealed record GamepadUdpInputFrame(
    GamepadUdpMessageType MessageType,
    int SlotIndex,
    ulong SessionEpoch,
    uint SequenceNumber,
    GamepadInputState State);

public sealed record GamepadUdpRumbleFrame(
    int SlotIndex,
    byte LargeMotor,
    byte SmallMotor,
    ulong SessionEpoch,
    uint SequenceNumber);

/// <summary>
/// Pure binary codec for authenticated 56-byte input and 36-byte rumble UDP frames
/// using 128-bit truncated HMAC-SHA256 with constant-time verification.
/// </summary>
public static class GamepadUdpCodec
{
    public const int DefaultUdpPort = 3245;
    public const int InputFrameLength = 56;
    public const int RumbleFrameLength = 36;
    private const byte Magic0 = 0x45; // 'E'
    private const byte Magic1 = 0x42; // 'B'
    private const byte ProtocolVersion = 0x01;
    private const int TagLength = 16;

    public static Result<byte[]> EncodeInputFrame(GamepadUdpInputFrame frame, ReadOnlySpan<byte> sharedKey)
    {
        if (sharedKey.Length != 32)
        {
            return Result<byte[]>.Fail("INVALID_KEY", "Shared key must be 32 bytes (256-bit).");
        }

        if (frame.SlotIndex is < 1 or > 4)
        {
            return Result<byte[]>.Fail("INVALID_SLOT", "SlotIndex must be 1..4.");
        }

        byte[] buf = new byte[InputFrameLength];
        buf[0] = Magic0;
        buf[1] = Magic1;
        buf[2] = ProtocolVersion;
        buf[3] = (byte)frame.MessageType;
        buf[4] = (byte)frame.SlotIndex;
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), frame.SessionEpoch);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), frame.SequenceNumber);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), frame.State.Buttons);
        buf[24] = frame.State.LeftTrigger;
        buf[25] = frame.State.RightTrigger;
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(26, 2), frame.State.LeftStickX);
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(28, 2), frame.State.LeftStickY);
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(30, 2), frame.State.RightStickX);
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(32, 2), frame.State.RightStickY);

        Span<byte> fullTag = stackalloc byte[32];
        HMACSHA256.HashData(sharedKey, buf.AsSpan(0, InputFrameLength - TagLength), fullTag);
        fullTag[..TagLength].CopyTo(buf.AsSpan(InputFrameLength - TagLength, TagLength));
        return Result<byte[]>.Ok(buf);
    }

    public static Result<GamepadUdpInputFrame> DecodeInputFrame(ReadOnlySpan<byte> datagram, ReadOnlySpan<byte> sharedKey)
    {
        if (sharedKey.Length != 32)
        {
            return Result<GamepadUdpInputFrame>.Fail("INVALID_KEY", "Shared key must be 32 bytes.");
        }

        if (datagram.Length != InputFrameLength)
        {
            return Result<GamepadUdpInputFrame>.Fail("BAD_LENGTH", $"Expected {InputFrameLength} bytes, got {datagram.Length}.");
        }

        if (datagram[0] != Magic0 || datagram[1] != Magic1 || datagram[2] != ProtocolVersion)
        {
            return Result<GamepadUdpInputFrame>.Fail("BAD_HEADER", "Invalid EtherBus UDP header.");
        }

        Span<byte> expectedFull = stackalloc byte[32];
        HMACSHA256.HashData(sharedKey, datagram[..(InputFrameLength - TagLength)], expectedFull);
        if (!CryptographicOperations.FixedTimeEquals(expectedFull[..TagLength], datagram[(InputFrameLength - TagLength)..]))
        {
            return Result<GamepadUdpInputFrame>.Fail("AUTH_FAILED", "HMAC-SHA256 authentication failed.");
        }

        var msgType = (GamepadUdpMessageType)datagram[3];
        if (msgType is not (GamepadUdpMessageType.State or GamepadUdpMessageType.Heartbeat or GamepadUdpMessageType.Disconnect))
        {
            return Result<GamepadUdpInputFrame>.Fail("BAD_MSG_TYPE", $"Unexpected input message type 0x{datagram[3]:X2}.");
        }

        int slotIndex = datagram[4];
        if (slotIndex is < 1 or > 4)
        {
            return Result<GamepadUdpInputFrame>.Fail("INVALID_SLOT", $"SlotIndex {slotIndex} out of range 1..4.");
        }

        ulong epoch = BinaryPrimitives.ReadUInt64LittleEndian(datagram.Slice(8, 8));
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(datagram.Slice(16, 4));
        var state = msgType == GamepadUdpMessageType.Disconnect
            ? GamepadInputState.Neutral
            : new GamepadInputState(
                Buttons: BinaryPrimitives.ReadUInt32LittleEndian(datagram.Slice(20, 4)),
                LeftTrigger: datagram[24],
                RightTrigger: datagram[25],
                LeftStickX: BinaryPrimitives.ReadInt16LittleEndian(datagram.Slice(26, 2)),
                LeftStickY: BinaryPrimitives.ReadInt16LittleEndian(datagram.Slice(28, 2)),
                RightStickX: BinaryPrimitives.ReadInt16LittleEndian(datagram.Slice(30, 2)),
                RightStickY: BinaryPrimitives.ReadInt16LittleEndian(datagram.Slice(32, 2)));

        return Result<GamepadUdpInputFrame>.Ok(new GamepadUdpInputFrame(msgType, slotIndex, epoch, seq, state));
    }

    public static Result<byte[]> EncodeRumbleFrame(GamepadUdpRumbleFrame frame, ReadOnlySpan<byte> sharedKey)
    {
        if (sharedKey.Length != 32)
        {
            return Result<byte[]>.Fail("INVALID_KEY", "Shared key must be 32 bytes.");
        }

        if (frame.SlotIndex is < 1 or > 4)
        {
            return Result<byte[]>.Fail("INVALID_SLOT", "SlotIndex must be 1..4.");
        }

        byte[] buf = new byte[RumbleFrameLength];
        buf[0] = Magic0;
        buf[1] = Magic1;
        buf[2] = ProtocolVersion;
        buf[3] = (byte)GamepadUdpMessageType.Rumble;
        buf[4] = (byte)frame.SlotIndex;
        buf[5] = frame.LargeMotor;
        buf[6] = frame.SmallMotor;
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(8, 8), frame.SessionEpoch);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), frame.SequenceNumber);

        Span<byte> fullTag = stackalloc byte[32];
        HMACSHA256.HashData(sharedKey, buf.AsSpan(0, RumbleFrameLength - TagLength), fullTag);
        fullTag[..TagLength].CopyTo(buf.AsSpan(RumbleFrameLength - TagLength, TagLength));
        return Result<byte[]>.Ok(buf);
    }

    public static Result<GamepadUdpRumbleFrame> DecodeRumbleFrame(ReadOnlySpan<byte> datagram, ReadOnlySpan<byte> sharedKey)
    {
        if (sharedKey.Length != 32)
        {
            return Result<GamepadUdpRumbleFrame>.Fail("INVALID_KEY", "Shared key must be 32 bytes.");
        }

        if (datagram.Length != RumbleFrameLength)
        {
            return Result<GamepadUdpRumbleFrame>.Fail("BAD_LENGTH", $"Expected {RumbleFrameLength} bytes, got {datagram.Length}.");
        }

        if (datagram[0] != Magic0 || datagram[1] != Magic1 || datagram[2] != ProtocolVersion || datagram[3] != (byte)GamepadUdpMessageType.Rumble)
        {
            return Result<GamepadUdpRumbleFrame>.Fail("BAD_HEADER", "Invalid EtherBus rumble header.");
        }

        Span<byte> expectedFull = stackalloc byte[32];
        HMACSHA256.HashData(sharedKey, datagram[..(RumbleFrameLength - TagLength)], expectedFull);
        if (!CryptographicOperations.FixedTimeEquals(expectedFull[..TagLength], datagram[(RumbleFrameLength - TagLength)..]))
        {
            return Result<GamepadUdpRumbleFrame>.Fail("AUTH_FAILED", "HMAC-SHA256 authentication failed.");
        }

        int slotIndex = datagram[4];
        if (slotIndex is < 1 or > 4)
        {
            return Result<GamepadUdpRumbleFrame>.Fail("INVALID_SLOT", $"SlotIndex {slotIndex} out of range 1..4.");
        }

        return Result<GamepadUdpRumbleFrame>.Ok(new GamepadUdpRumbleFrame(
            SlotIndex: slotIndex,
            LargeMotor: datagram[5],
            SmallMotor: datagram[6],
            SessionEpoch: BinaryPrimitives.ReadUInt64LittleEndian(datagram.Slice(8, 8)),
            SequenceNumber: BinaryPrimitives.ReadUInt32LittleEndian(datagram.Slice(16, 4))));
    }
}
