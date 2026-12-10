using System.Reflection;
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

    public string BackendName => "HIDMaestro (UMDF2)";
    public event Action<GamepadRumbleState>? RumbleReceived;

    public HidMaestroBackend(ILogger<HidMaestroBackend> logger)
    {
        _logger = logger;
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

            var createMethod = ctxType.GetMethod("CreateController", [profile.GetType()]);
            var controller = createMethod?.Invoke(_context, [profile]);
            if (controller is null)
                return Task.FromResult(Result<int?>.Fail("CREATE_FAILED", $"Failed to create HIDMaestro controller for slot {slot.SlotIndex}."));

            _controllers[slot.SlotIndex] = controller;
            _logger.LogInformation("Mounted HIDMaestro slot {Slot} ({Label}) using profile '{Profile}'.", slot.SlotIndex, slot.Label, profileId);
            return Task.FromResult(Result<int?>.Ok(slot.SlotIndex - 1));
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

                SetAxis("LeftStickX", state.LeftStickX / 32767f);
                SetAxis("LeftStickY", state.LeftStickY / 32767f);
                SetAxis("RightStickX", state.RightStickX / 32767f);
                SetAxis("RightStickY", state.RightStickY / 32767f);
                SetAxis("LeftTrigger", state.LeftTrigger / 255f);
                SetAxis("RightTrigger", state.RightTrigger / 255f);
                stateType.GetField("Axes")?.SetValue(hmState, axes);
            }

            stateType.GetField("Buttons")?.SetValue(hmState, Enum.ToObject(buttonType, state.Buttons));
            controller.GetType().GetMethod("SubmitState", [stateType])?.Invoke(controller, [hmState]);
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
