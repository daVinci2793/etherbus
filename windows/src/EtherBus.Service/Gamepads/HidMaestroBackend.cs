using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using EtherBus.Core;
using Microsoft.Extensions.Logging;

namespace EtherBus.Service.Gamepads;

/// <summary>
/// Windows primary virtual gamepad adapter using HIDMaestro v2+ (MIT, UMDF2 user-mode).
/// Loads HIDMaestro.Core.dll dynamically from trusted install paths so cross-platform Linux
/// builds and machines without HIDMaestro installed continue compiling and running cleanly.
/// </summary>
public sealed class HidMaestroBackend : IVirtualGamepadBackend
{
    private readonly ILogger<HidMaestroBackend> _logger;
    private readonly Dictionary<int, object> _controllers = new();
    private object? _context;
    private Assembly? _assembly;
    private bool _disposed;

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputGamepad
    {
        public ushort Buttons;
        public byte LeftTrigger;
        public byte RightTrigger;
        public short ThumbLX;
        public short ThumbLY;
        public short ThumbRX;
        public short ThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputState
    {
        public uint PacketNumber;
        public XInputGamepad Gamepad;
    }

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInputGetState(uint dwUserIndex, out XInputState pState);

    public string BackendName => "HIDMaestro (UMDF2)";
    public event Action<GamepadRumbleState>? RumbleReceived;

    public HidMaestroBackend(ILogger<HidMaestroBackend> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Parses a standard 8-byte XInput rumble output report ([0x00, 0x08, 0x00, large, small, ...]).
    /// </summary>
    public static bool TryParseXInputRumbleReport(ReadOnlySpan<byte> data, out byte largeMotor, out byte smallMotor)
    {
        largeMotor = 0;
        smallMotor = 0;
        if (data.Length < 5) return false;
        if (data[0] == 0x00 && data[1] == 0x08)
        {
            largeMotor = data[3];
            smallMotor = data[4];
            return true;
        }
        return false;
    }

    /// <summary>
    /// Probes Windows XInput user indices 0..3 to identify already-occupied OS player slots (FR-005).
    /// </summary>
    public static IReadOnlyList<int> ProbeOccupiedXInputSlots()
    {
        if (!OperatingSystem.IsWindows()) return Array.Empty<int>();
        var occupied = new List<int>();
        try
        {
            for (uint i = 0; i < 4; i++)
            {
                if (XInputGetState(i, out _) == 0)
                    occupied.Add((int)i);
            }
        }
        catch
        {
            // xinput1_4.dll unavailable on this host
        }
        return occupied;
    }

    public static string? ResolveTrustedDllPath()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "HIDMaestro.Core.dll"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EtherBus", "HIDMaestro.Core.dll"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\..\vendor\hidmaestro\HIDMaestro.Core.dll")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\..\..\.tools\hidmaestro\HIDMaestro.Core.dll"))
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    public Result<string> ProbeAvailability()
    {
        if (!OperatingSystem.IsWindows())
            return Result<string>.Fail("UNSUPPORTED_OS", "HIDMaestro is Windows-only.");

        var dllPath = ResolveTrustedDllPath();
        if (dllPath is null)
            return Result<string>.Fail("HIDMAESTRO_MISSING", "HIDMaestro.Core.dll not found in trusted paths.");

        using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
        var principal = new System.Security.Principal.WindowsPrincipal(id);
        if (!principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
            return Result<string>.Fail("ELEVATION_REQUIRED", "Mounting virtual controllers requires Windows Service mode (or running as Administrator).");

        return Result<string>.Ok($"HIDMaestro.Core.dll ready at {dllPath}.");
    }

    public Task<Result<int?>> MountSlotAsync(GamepadSlotConfig slot, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return Task.FromResult(Result<int?>.Fail("UNSUPPORTED_OS", "HIDMaestro is Windows-only."));

        try
        {
            EnsureContextInitialized();
            if (_context is null || _assembly is null)
                return Task.FromResult(Result<int?>.Fail("HIDMAESTRO_INIT", "Failed to initialize HMContext."));

            var profileId = slot.Profile switch
            {
                VirtualGamepadProfile.Xbox360 => "xbox-360-wired",
                VirtualGamepadProfile.XboxOne => "xbox-series-xs-bt",
                VirtualGamepadProfile.DualSense => "dualsense",
                VirtualGamepadProfile.SwitchPro => "switch-pro",
                _ => "xbox-360-wired"
            };

            var ctxType = _context.GetType();
            var profile = ctxType.GetMethod("GetProfile", [typeof(string)])?.Invoke(_context, [profileId]);
            if (profile is null)
                return Task.FromResult(Result<int?>.Fail("PROFILE_NOT_FOUND", $"HIDMaestro profile '{profileId}' not found."));

            var isInstalled = ctxType.GetProperty("IsDriverInstalled")?.GetValue(_context) as bool? ?? false;
            if (!isInstalled)
                ctxType.GetMethod("InstallDriver", Type.EmptyTypes)?.Invoke(_context, null);

            var expectedOsIndex = slot.SlotIndex - 1;
            var occupiedNow = ProbeOccupiedXInputSlots();
            var ownedOsIndices = _controllers.Keys.Select(k => k - 1).ToHashSet();
            int actualOsIndex = expectedOsIndex;
            if (occupiedNow.Contains(expectedOsIndex) && !ownedOsIndices.Contains(expectedOsIndex))
            {
                actualOsIndex = Enumerable.Range(0, 4).FirstOrDefault(i => !occupiedNow.Contains(i), expectedOsIndex);
                _logger.LogWarning("External XInput controller occupies OS slot {Expected}; mounting EtherBus slot {Slot} at next available OS slot {Actual}.",
                    expectedOsIndex, slot.SlotIndex, actualOsIndex);
            }

            var createMethod = ctxType.GetMethod("CreateController", [profile.GetType()]);
            var controller = createMethod?.Invoke(_context, [profile]);
            if (controller is null)
                return Task.FromResult(Result<int?>.Fail("CREATE_FAILED", $"Failed to create HIDMaestro controller for slot {slot.SlotIndex}."));

            AttachRumbleCallback(controller, slot.SlotIndex);
            _controllers[slot.SlotIndex] = controller;
            _ = PushStateAsync(slot.SlotIndex, GamepadInputState.Neutral, ct);

            _logger.LogInformation("Mounted HIDMaestro slot {Slot} ({Label}) using profile '{Profile}' (OS slot {OsSlot}).",
                slot.SlotIndex, slot.Label, profileId, actualOsIndex);
            return Task.FromResult(Result<int?>.Ok(actualOsIndex));
        }
        catch (Exception ex)
        {
            var root = ex is TargetInvocationException tie && tie.InnerException is not null ? tie.InnerException : ex;
            _logger.LogError(root, "Error mounting HIDMaestro slot {Slot}", slot.SlotIndex);
            return Task.FromResult(Result<int?>.Fail("HIDMAESTRO_ERROR", root.Message));
        }
    }

    public Task<Result<bool>> UnmountSlotAsync(int slotIndex, CancellationToken ct)
    {
        if (_controllers.Remove(slotIndex, out var controller) && controller is IDisposable d)
            d.Dispose();
        return Task.FromResult(Result<bool>.Ok(true));
    }

    public ValueTask PushStateAsync(int slotIndex, GamepadInputState state, CancellationToken ct)
    {
        if (!_controllers.TryGetValue(slotIndex, out var controller) || _assembly is null)
            return ValueTask.CompletedTask;

        try
        {
            var stateType = _assembly.GetType("HIDMaestro.HMGamepadState");
            var axisType = _assembly.GetType("HIDMaestro.HMAxis");
            var buttonType = _assembly.GetType("HIDMaestro.HMButton");
            var hatType = _assembly.GetType("HIDMaestro.HMHat");
            if (stateType is null || axisType is null || buttonType is null) return ValueTask.CompletedTask;

            var hmState = Activator.CreateInstance(stateType);
            if (hmState is null) return ValueTask.CompletedTask;

            var axesDictType = typeof(Dictionary<,>).MakeGenericType(axisType, typeof(float));
            var axes = Activator.CreateInstance(axesDictType);
            var addMethod = axesDictType.GetMethod("Add");
            if (axes is not null && addMethod is not null)
            {
                void SetAxis(string name, float value)
                {
                    if (Enum.TryParse(axisType, name, out var enumVal) && enumVal is not null)
                        addMethod.Invoke(axes, [enumVal, value]);
                }

                // HIDMaestro HMAxis expects normalized [0.0..1.0] centered at 0.5f (with Y/Ry top-down HID polarity)
                SetAxis("X", Math.Clamp((state.LeftStickX + 32768f) / 65535f, 0f, 1f));
                SetAxis("Y", Math.Clamp((32767f - state.LeftStickY) / 65535f, 0f, 1f));
                SetAxis("Rx", Math.Clamp((state.RightStickX + 32768f) / 65535f, 0f, 1f));
                SetAxis("Ry", Math.Clamp((32767f - state.RightStickY) / 65535f, 0f, 1f));
                SetAxis("Z", Math.Clamp(state.LeftTrigger / 255f, 0f, 1f));
                SetAxis("Rz", Math.Clamp(state.RightTrigger / 255f, 0f, 1f));
                stateType.GetField("Axes")?.SetValue(hmState, axes);
            }

            // Map canonical EtherBus buttons -> HIDMaestro.HMButton
            uint hmButtons = state.Buttons & 0x00FFu; // A, B, X, Y, LB, RB, Back, Start match 1:1
            if ((state.Buttons & 0x0200u) != 0) hmButtons |= 256u;  // LeftStick
            if ((state.Buttons & 0x0400u) != 0) hmButtons |= 512u;  // RightStick
            if ((state.Buttons & 0x0100u) != 0) hmButtons |= 1024u; // Guide
            stateType.GetField("Buttons")?.SetValue(hmState, Enum.ToObject(buttonType, hmButtons));

            // Map canonical D-Pad bits (0x1000..0x8000) -> HIDMaestro.HMHat
            if (hatType is not null)
            {
                bool up = (state.Buttons & 0x1000u) != 0;
                bool down = (state.Buttons & 0x2000u) != 0;
                bool left = (state.Buttons & 0x4000u) != 0;
                bool right = (state.Buttons & 0x8000u) != 0;
                string hatName = (up, right, down, left) switch
                {
                    (true, false, false, false) => "North",
                    (true, true, false, false) => "NorthEast",
                    (false, true, false, false) => "East",
                    (false, true, true, false) => "SouthEast",
                    (false, false, true, false) => "South",
                    (false, false, true, true) => "SouthWest",
                    (false, false, false, true) => "West",
                    (true, false, false, true) => "NorthWest",
                    _ => "Centered"
                };
                if (Enum.TryParse(hatType, hatName, out var hatVal) && hatVal is not null)
                    stateType.GetField("Hat")?.SetValue(hmState, hatVal);
            }

            var submitMethod = controller.GetType().GetMethod("SubmitState", [stateType.MakeByRefType()]);
            submitMethod?.Invoke(controller, [hmState]);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to submit HIDMaestro state for slot {Slot}", slotIndex);
        }

        return ValueTask.CompletedTask;
    }

    private void EnsureContextInitialized()
    {
        if (_context is not null) return;
        var dllPath = ResolveTrustedDllPath() ?? throw new FileNotFoundException("HIDMaestro.Core.dll not found.");
        _assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(dllPath);
        var ctxType = _assembly.GetType("HIDMaestro.HMContext")
            ?? throw new InvalidOperationException("HIDMaestro.HMContext type not found in HIDMaestro.Core.dll.");
        _context = Activator.CreateInstance(ctxType);
        ctxType.GetMethod("LoadDefaultProfiles")?.Invoke(_context, null);
    }

    private void AttachRumbleCallback(object controller, int slotIndex)
    {
        try
        {
            var ev = controller.GetType().GetEvent("OutputReceived");
            if (ev?.EventHandlerType is null) return;
            var args = ev.EventHandlerType.GetGenericArguments();
            if (args.Length != 2) return;

            var helper = typeof(HidMaestroBackend)
                .GetMethod(nameof(CreateTypedOutputHandler), BindingFlags.NonPublic | BindingFlags.Instance)!
                .MakeGenericMethod(args[0], args[1]);
            var handler = helper.Invoke(this, [slotIndex]);
            if (handler is not null)
                ev.AddEventHandler(controller, (Delegate)handler);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not subscribe to HIDMaestro OutputReceived rumble event for slot {Slot}.", slotIndex);
        }
    }

    private Action<TCtrl, TPkt> CreateTypedOutputHandler<TCtrl, TPkt>(int slotIndex)
    {
        var dataField = typeof(TPkt).GetField("Data");
        return (_, packet) =>
        {
            if (dataField?.GetValue(packet) is ReadOnlyMemory<byte> mem &&
                TryParseXInputRumbleReport(mem.Span, out var large, out var small))
            {
                RaiseRumble(new GamepadRumbleState(slotIndex, large, small, DateTimeOffset.UtcNow));
            }
        };
    }

    internal void RaiseRumble(GamepadRumbleState rumble) => RumbleReceived?.Invoke(rumble);

    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;
        foreach (var ctrl in _controllers.Values)
            if (ctrl is IDisposable d) d.Dispose();
        _controllers.Clear();
        if (_context is IDisposable ctxDisp) ctxDisp.Dispose();
        _context = null;
        return ValueTask.CompletedTask;
    }
}
