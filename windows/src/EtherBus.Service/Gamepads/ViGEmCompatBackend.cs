using EtherBus.Core;
using Microsoft.Win32;

namespace EtherBus.Service.Gamepads;

/// <summary>
/// Detect-only compatibility probe for legacy archived ViGEmBus v1.22 on Windows.
/// EtherBus never bundles EOL ViGEmBus binaries; HIDMaestro (UMDF2) is the primary Windows backend.
/// </summary>
public sealed class ViGEmCompatBackend : IVirtualGamepadBackend
{
    public string BackendName => "ViGEmBus (Detect-Only Compat)";
    public event Action<GamepadRumbleState>? RumbleReceived;

    public Result<string> ProbeAvailability()
    {
        if (!OperatingSystem.IsWindows())
            return Result<string>.Fail("UNSUPPORTED_OS", "ViGEmBus is Windows-only.");

        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\ViGEmBus");
        return key is not null
            ? Result<string>.Ok("Legacy ViGEmBus service detected (archived; HIDMaestro recommended).")
            : Result<string>.Fail("VIGEM_MISSING", "ViGEmBus driver is not installed.");
    }

    public Task<Result<int?>> MountSlotAsync(GamepadSlotConfig slot, CancellationToken ct) =>
        Task.FromResult(Result<int?>.Fail("VIGEM_COMPAT_STUB", "Install HIDMaestro.Core.dll for active UMDF2 virtual gamepad mounting."));

    public Task<Result<bool>> UnmountSlotAsync(int slotIndex, CancellationToken ct) =>
        Task.FromResult(Result<bool>.Ok(true));

    public ValueTask PushStateAsync(int slotIndex, GamepadInputState state, CancellationToken ct) =>
        ValueTask.CompletedTask;

    internal void RaiseRumble(GamepadRumbleState rumble) => RumbleReceived?.Invoke(rumble);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
