using EtherBus.Core;

namespace EtherBus.Service.Hub;

public readonly record struct EvdevRawEvent(ushort Type, ushort Code, int Value);

public sealed record EvdevKernelSnapshot(
    byte[] ActiveKeyBits,
    IReadOnlyDictionary<ushort, int> AxisValues);

public interface ILinuxEvdevStreamSession : IDisposable
{
    string DevicePath { get; }
    bool SupportsRumble { get; }
    EvdevKernelSnapshot ReadKernelSnapshot(IReadOnlyCollection<ushort> axisCodes);
    /// <summary>
    /// Polls for up to timeoutMs and reads available input events into destination.
    /// Returns number of events read (0 on timeout), or -1 on permanent disconnect/error.
    /// </summary>
    int PollAndReadEvents(Span<EvdevRawEvent> destination, int timeoutMs);
    bool ApplyRumble(byte largeMotor, byte smallMotor);
}

public interface ILinuxEvdevStreamAdapter
{
    Result<ILinuxEvdevStreamSession> Open(PhysicalGamepadDescriptor descriptor);
}
