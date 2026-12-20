namespace EtherBus.Core;

/// <summary>
/// Per-request policy for mounting a virtual gamepad. <see cref="AllowDriverInstall"/> permits the
/// backend to perform machine-wide driver and certificate installation when the driver is missing.
/// </summary>
public sealed record GamepadMountOptions(bool AllowDriverInstall = false)
{
    public const string DriverInstallAdminRequiredCode = "DRIVER_INSTALL_ADMIN_REQUIRED";

    /// <summary>Driver installation is granted to an administrator peer only.</summary>
    public static GamepadMountOptions ForPeer(IpcPeerIdentity? peer) => new(peer is { IsAdmin: true });
}

/// <summary>
/// Pluggable OS-native virtual gamepad backend contract (HIDMaestro UMDF2 on Windows,
/// /dev/uinput on Linux, optional detect-only ViGEmBus fallback, or NullVirtualGamepadBackend in tests).
/// </summary>
public interface IVirtualGamepadBackend : IAsyncDisposable
{
    string BackendName { get; }
    bool SupportsRumble => false;
    bool SupportsRumbleForProfile(VirtualGamepadProfile profile) => SupportsRumble;
    Result<string> ProbeAvailability();
    Task<Result<int?>> MountSlotAsync(GamepadSlotConfig slot, CancellationToken ct);
    Task<Result<int?>> MountSlotAsync(GamepadSlotConfig slot, GamepadMountOptions options, CancellationToken ct) =>
        MountSlotAsync(slot, ct);
    Task<Result<bool>> UnmountSlotAsync(int slotIndex, CancellationToken ct);
    ValueTask PushStateAsync(int slotIndex, GamepadInputState state, CancellationToken ct);
    event Action<GamepadRumbleState>? RumbleReceived;
}

/// <summary>
/// Deterministic in-memory test double for IVirtualGamepadBackend.
/// </summary>
public sealed class NullVirtualGamepadBackend : IVirtualGamepadBackend
{
    private readonly Dictionary<int, GamepadInputState> _lastStates = new();

    public string BackendName => "NullTestBackend";
    public bool SupportsRumble => true;
    public event Action<GamepadRumbleState>? RumbleReceived;

    public IReadOnlyDictionary<int, GamepadInputState> LastStates => _lastStates;

    public Result<string> ProbeAvailability() => Result<string>.Ok("Test backend ready.");

    public Task<Result<int?>> MountSlotAsync(GamepadSlotConfig slot, CancellationToken ct)
    {
        _lastStates[slot.SlotIndex] = GamepadInputState.Neutral;
        return Task.FromResult(Result<int?>.Ok(slot.SlotIndex - 1));
    }

    public Task<Result<bool>> UnmountSlotAsync(int slotIndex, CancellationToken ct)
    {
        _lastStates.Remove(slotIndex);
        return Task.FromResult(Result<bool>.Ok(true));
    }

    public ValueTask PushStateAsync(int slotIndex, GamepadInputState state, CancellationToken ct)
    {
        _lastStates[slotIndex] = state;
        return ValueTask.CompletedTask;
    }

    public void SimulateRumble(GamepadRumbleState rumble) => RumbleReceived?.Invoke(rumble);

    public ValueTask DisposeAsync()
    {
        _lastStates.Clear();
        return ValueTask.CompletedTask;
    }
}
