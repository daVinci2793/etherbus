using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using EtherBus.Core;
using EtherBus.Service.Observability;

namespace EtherBus.Service.Gamepads;

/// <summary>
/// Windows primary virtual gamepad adapter using HIDMaestro v2+ (MIT, UMDF2 user-mode).
/// Loads HIDMaestro.Core.dll dynamically from trusted install paths so cross-platform Linux
/// builds and machines without HIDMaestro installed continue compiling and running cleanly.
/// </summary>
public sealed partial class HidMaestroBackend(ILogger<HidMaestroBackend> logger) : IVirtualGamepadBackend
{
    public bool SupportsRumble => true;
    public bool SupportsRumbleForProfile(VirtualGamepadProfile profile) =>
        Enum.IsDefined(profile);
    private Result<string>? _availability;
    private long _availabilityCheckedAt;
    private readonly ILogger<HidMaestroBackend> _logger = logger;
    private sealed record MountedController(object Controller, Action<GamepadInputState> Submit);
    private readonly Dictionary<int, MountedController> _controllers = new();
    private readonly Lock _gate = new();
    private long? _lastSubmitWarning;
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

    [LibraryImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint XInputGetState(uint dwUserIndex, out XInputState pState);

    public string BackendName => "HIDMaestro (UMDF2)";
    public event Action<GamepadRumbleState>? RumbleReceived;

    public static bool TryParseRumble(byte source, ReadOnlySpan<byte> data, out byte largeMotor, out byte smallMotor) =>
        HidMaestroRumbleDecoder.TryDecodeOutputPacket(VirtualGamepadProfile.Xbox360, source, 0, data, 0, 0, out largeMotor, out smallMotor);

    public static bool TryParseRumble(
        VirtualGamepadProfile profile,
        byte source,
        byte reportId,
        ReadOnlySpan<byte> data,
        byte currentLarge,
        byte currentSmall,
        out byte largeMotor,
        out byte smallMotor) =>
        HidMaestroRumbleDecoder.TryDecodeOutputPacket(profile, source, reportId, data, currentLarge, currentSmall, out largeMotor, out smallMotor);

    /// <summary>
    /// Probes Windows XInput user indices 0..3 to identify already-occupied OS player slots (FR-005).
    /// </summary>
    public static IReadOnlyList<int> ProbeOccupiedXInputSlots()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var occupied = new List<int>();
        try
        {
            for (uint i = 0; i < 4; i++)
            {
                if (XInputGetState(i, out _) == 0)
                {
                    occupied.Add((int)i);
                }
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
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "HIDMaestro.Core.dll"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EtherBus", "HIDMaestro.Core.dll"),
#if DEBUG
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\..\vendor\hidmaestro\HIDMaestro.Core.dll")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\..\..\.tools\hidmaestro\HIDMaestro.Core.dll"))
#endif
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    public Result<string> ProbeAvailability()
    {
        using var operation = _gate.EnterScope();
        if (_disposed)
        {
            return Result<string>.Fail("BACKEND_DISPOSED", "The gamepad backend is closed.");
        }

        if (_availability is { } cached &&
            System.Diagnostics.Stopwatch.GetElapsedTime(_availabilityCheckedAt) < TimeSpan.FromSeconds(10))
        {
            return cached;
        }

        var result = ProbeAvailabilityUncached();
        _availability = result;
        _availabilityCheckedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        return result;
    }

    private static Result<string> ProbeAvailabilityUncached()
    {
        if (!OperatingSystem.IsWindows())
        {
            return Result<string>.Fail("UNSUPPORTED_OS", "HIDMaestro is Windows-only.");
        }

        string? dllPath = ResolveTrustedDllPath();
        if (dllPath is null)
        {
            return Result<string>.Fail("HIDMAESTRO_MISSING", "HIDMaestro.Core.dll not found in trusted paths.");
        }

        try
        {
            using var library = File.OpenRead(dllPath);
            if (!HasTrustedHash(library))
            {
                return Result<string>.Fail("HIDMAESTRO_UNTRUSTED", "HIDMaestro.Core.dll does not match the pinned release hash.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result<string>.Fail("HIDMAESTRO_UNREADABLE", ex.Message);
        }

        using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
        var principal = new System.Security.Principal.WindowsPrincipal(id);
        if (!principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
        {
            return Result<string>.Fail("ELEVATION_REQUIRED", "Mounting virtual controllers requires Windows Service mode (or running as Administrator).");
        }

        return Result<string>.Ok($"HIDMaestro.Core.dll ready at {dllPath}.");
    }

    public Task<Result<int?>> MountSlotAsync(GamepadSlotConfig slot, CancellationToken ct) =>
        MountSlotAsync(slot, new GamepadMountOptions(), ct);

    /// <summary>
    /// Installs (or refreshes) the HIDMaestro driver. Callers must hold administrator rights:
    /// the Windows installer, or the service acting on an administrator IPC request.
    /// </summary>
    public Result<bool> InstallDriver()
    {
        using var operation = _gate.EnterScope();
        if (_disposed)
        {
            return Result<bool>.Fail("BACKEND_DISPOSED", "The gamepad backend is closed.");
        }

        var probe = ProbeAvailability();
        if (!probe.IsSuccess)
        {
            return Result<bool>.Fail(probe.ErrorCode, probe.ErrorMessage);
        }

        try
        {
            EnsureContextInitialized();
            _context!.GetType().GetMethod("InstallDriver", Type.EmptyTypes)?.Invoke(_context, null);
            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            var root = ex is TargetInvocationException tie && tie.InnerException is not null ? tie.InnerException : ex;
            return Result<bool>.Fail("HIDMAESTRO_INSTALL_FAILED", root.Message);
        }
    }

    public Task<Result<int?>> MountSlotAsync(GamepadSlotConfig slot, GamepadMountOptions options, CancellationToken ct)
    {
        using var operation = _gate.EnterScope();
        ct.ThrowIfCancellationRequested();
        if (_disposed)
        {
            return Task.FromResult(Result<int?>.Fail("BACKEND_DISPOSED", "The gamepad backend is closed."));
        }

        if (_controllers.ContainsKey(slot.SlotIndex))
        {
            return Task.FromResult(Result<int?>.Fail("SLOT_ALREADY_MOUNTED", "The gamepad slot is already mounted."));
        }

        if (!OperatingSystem.IsWindows())
        {
            return Task.FromResult(Result<int?>.Fail("UNSUPPORTED_OS", "HIDMaestro is Windows-only."));
        }

        object? createdController = null;
        try
        {
            EnsureContextInitialized();
            if (_context is null || _assembly is null)
            {
                return Task.FromResult(Result<int?>.Fail("HIDMAESTRO_INIT", "Failed to initialize HMContext."));
            }

            string profileId = slot.Profile switch
            {
                VirtualGamepadProfile.Xbox360 => "xbox-360-wired",
                VirtualGamepadProfile.XboxOne => "xbox-series-xs-bt",
                VirtualGamepadProfile.DualSense => "dualsense",
                VirtualGamepadProfile.SwitchPro => "switch-pro",
                _ => "xbox-360-wired"
            };

            var ctxType = _context.GetType();
            object? profile = ctxType.GetMethod("GetProfile", [typeof(string)])?.Invoke(_context, [profileId]);
            if (profile is null)
            {
                return Task.FromResult(Result<int?>.Fail("PROFILE_NOT_FOUND", $"HIDMaestro profile '{profileId}' not found."));
            }

            bool isInstalled = ctxType.GetProperty("IsDriverInstalled")?.GetValue(_context) as bool? ?? false;
            if (!isInstalled)
            {
                if (!options.AllowDriverInstall)
                {
                    return Task.FromResult(Result<int?>.Fail(GamepadMountOptions.DriverInstallAdminRequiredCode,
                        "The virtual gamepad driver is not installed. Reinstall EtherBus, or apply gamepad settings from an EtherBus window started as administrator."));
                }

                ctxType.GetMethod("InstallDriver", Type.EmptyTypes)?.Invoke(_context, null);
            }

            int expectedOsIndex = slot.SlotIndex - 1;
            var occupiedNow = ProbeOccupiedXInputSlots();
            var ownedOsIndices = _controllers.Keys.Select(k => k - 1).ToHashSet();
            int actualOsIndex = expectedOsIndex;
            if (occupiedNow.Contains(expectedOsIndex) && !ownedOsIndices.Contains(expectedOsIndex))
            {
                actualOsIndex = Enumerable.Range(0, 4).FirstOrDefault(i => !occupiedNow.Contains(i), expectedOsIndex);
                EtherBusLog.HidMaestroSlotConflict(_logger, expectedOsIndex, slot.SlotIndex, actualOsIndex);
            }

            var createMethod = ctxType.GetMethod("CreateController", [profile.GetType()]);
            object? controller = createMethod?.Invoke(_context, [profile]);
            if (controller is null)
            {
                return Task.FromResult(Result<int?>.Fail("CREATE_FAILED", $"Failed to create HIDMaestro controller for slot {slot.SlotIndex}."));
            }

            createdController = controller;
            var submit = HidMaestroStateWriter.Create(controller,
                _assembly.GetType("HIDMaestro.HMGamepadState", throwOnError: true)!,
                _assembly.GetType("HIDMaestro.HMAxis", throwOnError: true)!,
                _assembly.GetType("HIDMaestro.HMButton", throwOnError: true)!,
                _assembly.GetType("HIDMaestro.HMHat", throwOnError: true)!);
            submit(GamepadInputState.Neutral);
            if (SupportsRumbleForProfile(slot.Profile))
            {
                AttachRumbleCallback(controller, slot.SlotIndex, slot.Profile);
            }

            RegisterMountedController(slot.SlotIndex, controller, submit);
            createdController = null;

            EtherBusLog.HidMaestroMounted(_logger, slot.SlotIndex, slot.Label, slot.Profile, actualOsIndex);
            return Task.FromResult(Result<int?>.Ok(actualOsIndex));
        }
        catch (Exception ex)
        {
            if (createdController is IDisposable failedController)
            {
                try { failedController.Dispose(); }
                catch (Exception cleanupError) { EtherBusLog.HidMaestroCleanupReleaseFailed(_logger, cleanupError); }
            }
            var root = ex is TargetInvocationException tie && tie.InnerException is not null ? tie.InnerException : ex;
            EtherBusLog.HidMaestroMountError(_logger, root, slot.SlotIndex);
            return Task.FromResult(Result<int?>.Fail("HIDMAESTRO_ERROR", root.Message));
        }
    }

    public Task<Result<bool>> UnmountSlotAsync(int slotIndex, CancellationToken ct)
    {
        using var operation = _gate.EnterScope();
        ct.ThrowIfCancellationRequested();
        try
        {
            if (_controllers.Remove(slotIndex, out var controller) && controller.Controller is IDisposable d)
            {
                d.Dispose();
            }
        }
        catch (Exception ex)
        {
            EtherBusLog.HidMaestroUnmountFailed(_logger, ex, slotIndex);
            return Task.FromResult(Result<bool>.Fail("HIDMAESTRO_UNMOUNT_FAILED", ex.Message));
        }
        return Task.FromResult(Result<bool>.Ok(true));
    }

    public ValueTask PushStateAsync(int slotIndex, GamepadInputState state, CancellationToken ct)
    {
        using var operation = _gate.EnterScope();
        ct.ThrowIfCancellationRequested();
        if (_disposed || !_controllers.TryGetValue(slotIndex, out var controller))
        {
            return ValueTask.CompletedTask;
        }

        try
        {
            controller.Submit(state);
        }
        catch (Exception ex)
        {
            long now = TimeProvider.System.GetTimestamp();
            if (_lastSubmitWarning is not { } previous || TimeProvider.System.GetElapsedTime(previous, now) >= TimeSpan.FromSeconds(5))
            {
                _lastSubmitWarning = now;
                EtherBusLog.HidMaestroSubmitFailed(_logger, ex, slotIndex);
            }
        }

        return ValueTask.CompletedTask;
    }

    internal void RegisterMountedController(int slotIndex, object controller, Action<GamepadInputState> submit)
    {
        using var operation = _gate.EnterScope();
        ObjectDisposedException.ThrowIf(_disposed, this);
        _controllers.Add(slotIndex, new MountedController(controller, submit));
    }

    internal static bool HasTrustedHash(Stream library) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(library),
            Convert.FromHexString("ad4ca788f37a29cc4ef23e4d43e71f7352712cf7593afeee69580c2ead6072b0"));

    private void EnsureContextInitialized()
    {
        if (_context is not null)
        {
            return;
        }

        string dllPath = ResolveTrustedDllPath() ?? throw new FileNotFoundException("HIDMaestro.Core.dll not found.");
        using var library = File.Open(dllPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!HasTrustedHash(library))
        {
            throw new InvalidDataException("HIDMaestro.Core.dll does not match the pinned release hash.");
        }

        _assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(dllPath);
        var ctxType = _assembly.GetType("HIDMaestro.HMContext")
            ?? throw new InvalidOperationException("HIDMaestro.HMContext type not found in HIDMaestro.Core.dll.");
        _context = Activator.CreateInstance(ctxType);
        ctxType.GetMethod("LoadDefaultProfiles")?.Invoke(_context, null);
    }

    private void AttachRumbleCallback(object controller, int slotIndex, VirtualGamepadProfile profile)
    {
        try
        {
            if (HidMaestroRumbleDecoder.UsesDecodedOutputEvent(profile))
            {
                var decodedEv = controller.GetType().GetEvent("OutputDecoded");
                if (decodedEv?.EventHandlerType is not null)
                {
                    var decodedArgs = decodedEv.EventHandlerType.GetGenericArguments();
                    if (decodedArgs.Length == 1)
                    {
                        var decodedHelper = typeof(HidMaestroBackend)
                            .GetMethod(nameof(CreateTypedDecodedOutputHandler), BindingFlags.NonPublic | BindingFlags.Instance)!
                            .MakeGenericMethod(decodedArgs[0]);
                        object? decodedHandler = decodedHelper.Invoke(this, [slotIndex]);
                        if (decodedHandler is not null)
                        {
                            decodedEv.AddEventHandler(controller, (Delegate)decodedHandler);
                            return;
                        }
                    }
                }
            }

            var ev = controller.GetType().GetEvent("OutputReceived");
            if (ev?.EventHandlerType is null)
            {
                return;
            }

            var args = ev.EventHandlerType.GetGenericArguments();
            if (args.Length != 2)
            {
                return;
            }

            var helper = typeof(HidMaestroBackend)
                .GetMethod(nameof(CreateTypedOutputHandler), BindingFlags.NonPublic | BindingFlags.Instance)!
                .MakeGenericMethod(args[0], args[1]);
            object? handler = helper.Invoke(this, [slotIndex, profile]);
            if (handler is not null)
            {
                ev.AddEventHandler(controller, (Delegate)handler);
            }
        }
        catch (Exception ex)
        {
            EtherBusLog.HidMaestroRumbleSubscribeFailed(_logger, ex, slotIndex, profile);
        }
    }

    private EventHandler<TArgs> CreateTypedDecodedOutputHandler<TArgs>(int slotIndex)
    {
        var fieldsProp = typeof(TArgs).GetProperty("Fields");
        var crcValidProp = typeof(TArgs).GetProperty("CrcValid");
        return (_, eventArgs) =>
        {
            if (crcValidProp?.GetValue(eventArgs) is false)
            {
                return;
            }

            if (fieldsProp?.GetValue(eventArgs) is not IReadOnlyDictionary<string, object> fields)
            {
                return;
            }

            if (HidMaestroRumbleDecoder.TryDecodeNamedFields(fields, out byte large, out byte small))
            {
                RaiseRumble(new GamepadRumbleState(slotIndex, large, small, DateTimeOffset.UtcNow));
            }
        };
    }

    private Action<TCtrl, TPkt> CreateTypedOutputHandler<TCtrl, TPkt>(int slotIndex, VirtualGamepadProfile profile)
    {
        var dataField = typeof(TPkt).GetField("Data");
        var sourceField = typeof(TPkt).GetField("Source");
        var reportIdField = typeof(TPkt).GetField("ReportId");
        int reportedUnknown = 0;
        byte lastLarge = 0;
        byte lastSmall = 0;
        return (_, packet) =>
        {
            if (dataField?.GetValue(packet) is not ReadOnlyMemory<byte> mem || sourceField?.GetValue(packet) is not { } sourceValue)
            {
                return;
            }

            byte source = Convert.ToByte(sourceValue);
            byte reportId = reportIdField?.GetValue(packet) is { } rid ? Convert.ToByte(rid) : (byte)0;
            if (TryParseRumble(profile, source, reportId, mem.Span, lastLarge, lastSmall, out byte large, out byte small))
            {
                lastLarge = large;
                lastSmall = small;
                RaiseRumble(new GamepadRumbleState(slotIndex, large, small, DateTimeOffset.UtcNow));
            }
            else if (!HidMaestroRumbleDecoder.IsKnownNonRumbleOutput(profile, source, reportId, mem.Span) &&
                     Interlocked.Exchange(ref reportedUnknown, 1) == 0)
            {
                EtherBusLog.HidMaestroUnrecognizedOutput(_logger, slotIndex, profile, source, reportId, mem.Length);
            }
        };
    }

    internal void RaiseRumble(GamepadRumbleState rumble) => RumbleReceived?.Invoke(rumble);

    public ValueTask DisposeAsync()
    {
        using var operation = _gate.EnterScope();
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        foreach (var ctrl in _controllers.Values)
        {
            if (ctrl.Controller is not IDisposable d)
            {
                continue;
            }

            try { d.Dispose(); }
            catch (Exception ex) { EtherBusLog.HidMaestroShutdownControllerReleaseFailed(_logger, ex); }
        }
        _controllers.Clear();
        if (_context is IDisposable ctxDisp)
        {
            try { ctxDisp.Dispose(); }
            catch (Exception ex) { EtherBusLog.HidMaestroShutdownContextReleaseFailed(_logger, ex); }
        }
        _context = null;
        return ValueTask.CompletedTask;
    }
}
