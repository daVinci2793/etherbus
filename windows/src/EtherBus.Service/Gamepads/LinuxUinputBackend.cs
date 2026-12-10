using System.Runtime.InteropServices;
using System.Text;
using EtherBus.Core;
using Microsoft.Extensions.Logging;

namespace EtherBus.Service.Gamepads;

/// <summary>
/// Pure managed .NET 10 Linux /dev/uinput virtual Xbox 360 gamepad adapter.
/// Zero C++ build dependencies; compiles cleanly for linux-x64 and linux-arm64.
/// </summary>
public sealed class LinuxUinputBackend : IVirtualGamepadBackend
{
    private const int O_WRONLY = 1;
    private const int O_NONBLOCK = 0x800;

    private const uint UI_SET_EVBIT = 0x40045564;
    private const uint UI_SET_KEYBIT = 0x40045565;
    private const uint UI_SET_ABSBIT = 0x40045567;
    private const uint UI_SET_FFBIT = 0x4004556b;
    private const uint UI_DEV_SETUP = 0x405c5503;
    private const uint UI_ABS_SETUP = 0x401c5504;
    private const uint UI_DEV_CREATE = 0x5501;
    private const uint UI_DEV_DESTROY = 0x5502;

    private const int EV_SYN = 0x00;
    private const int EV_KEY = 0x01;
    private const int EV_ABS = 0x03;
    private const int EV_FF = 0x15;
    private const int FF_RUMBLE = 0x50;
    private const ushort BUS_USB = 0x03;

    private const ushort ABS_X = 0x00;
    private const ushort ABS_Y = 0x01;
    private const ushort ABS_Z = 0x02;
    private const ushort ABS_RX = 0x03;
    private const ushort ABS_RY = 0x04;
    private const ushort ABS_RZ = 0x05;
    private const ushort ABS_HAT0X = 0x10;
    private const ushort ABS_HAT0Y = 0x11;

    private static readonly (uint Mask, ushort KeyCode)[] XboxButtonMap =
    [
        (0x0001, 0x130), // BTN_SOUTH (A)
        (0x0002, 0x131), // BTN_EAST (B)
        (0x0004, 0x134), // BTN_WEST (X)
        (0x0008, 0x133), // BTN_NORTH (Y)
        (0x0010, 0x136), // BTN_TL (LB)
        (0x0020, 0x137), // BTN_TR (RB)
        (0x0040, 0x13a), // BTN_SELECT (Back)
        (0x0080, 0x13b), // BTN_START (Start)
        (0x0100, 0x13c), // BTN_MODE (Guide)
        (0x0200, 0x13d), // BTN_THUMBL (LS)
        (0x0400, 0x13e)  // BTN_THUMBR (RS)
    ];

    private const uint DPAD_UP = 0x1000;
    private const uint DPAD_DOWN = 0x2000;
    private const uint DPAD_LEFT = 0x4000;
    private const uint DPAD_RIGHT = 0x8000;

    private readonly ILogger<LinuxUinputBackend> _logger;
    private readonly Dictionary<int, int> _slotFds = new();

    public string BackendName => "Linux uinput (/dev/uinput)";
    public event Action<GamepadRumbleState>? RumbleReceived;

    public LinuxUinputBackend(ILogger<LinuxUinputBackend> logger)
    {
        _logger = logger;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InputId
    {
        public ushort BusType;
        public ushort Vendor;
        public ushort Product;
        public ushort Version;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InputAbsInfo
    {
        public int Value;
        public int Minimum;
        public int Maximum;
        public int Fuzz;
        public int Flat;
        public int Resolution;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UinputAbsSetup
    {
        public ushort Code;
        public ushort Padding;
        public InputAbsInfo AbsInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct UinputSetup
    {
        public InputId Id;
        public fixed byte Name[80];
        public uint FfEffectsMax;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InputEvent
    {
        public long TvSec;
        public long TvUsec;
        public ushort Type;
        public ushort Code;
        public int Value;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string pathname, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);

    [DllImport("libc", SetLastError = true)]
    private static extern int ioctl(int fd, uint request, int arg);

    [DllImport("libc", SetLastError = true)]
    private static extern int ioctl(int fd, uint request, ref UinputSetup setup);

    [DllImport("libc", SetLastError = true)]
    private static extern int ioctl(int fd, uint request, ref UinputAbsSetup setup);

    [DllImport("libc", SetLastError = true)]
    private static extern int ioctl(int fd, uint request);

    [DllImport("libc", SetLastError = true)]
    private static extern nint write(int fd, ref InputEvent ev, nuint count);

    public Result<string> ProbeAvailability()
    {
        if (!OperatingSystem.IsLinux())
            return Result<string>.Fail("UNSUPPORTED_OS", "Linux uinput is Linux-only.");

        return File.Exists("/dev/uinput")
            ? Result<string>.Ok("/dev/uinput available.")
            : Result<string>.Fail("UINPUT_MISSING", "/dev/uinput not found (run: modprobe uinput).");
    }

    public unsafe Task<Result<int?>> MountSlotAsync(GamepadSlotConfig slot, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            return Task.FromResult(Result<int?>.Fail("UNSUPPORTED_OS", "Linux uinput is Linux-only."));

        int fd = open("/dev/uinput", O_WRONLY | O_NONBLOCK);
        if (fd < 0)
            return Task.FromResult(Result<int?>.Fail("UINPUT_OPEN_FAILED", $"Failed to open /dev/uinput (errno {Marshal.GetLastPInvokeError()})."));

        try
        {
            _ = ioctl(fd, UI_SET_EVBIT, EV_KEY);
            _ = ioctl(fd, UI_SET_EVBIT, EV_ABS);
            foreach (var (_, btn) in XboxButtonMap)
                _ = ioctl(fd, UI_SET_KEYBIT, btn);

            ConfigureAbs(fd, ABS_X, -32768, 32767, 16, 128);
            ConfigureAbs(fd, ABS_Y, -32768, 32767, 16, 128);
            ConfigureAbs(fd, ABS_RX, -32768, 32767, 16, 128);
            ConfigureAbs(fd, ABS_RY, -32768, 32767, 16, 128);
            ConfigureAbs(fd, ABS_Z, 0, 255, 0, 0);
            ConfigureAbs(fd, ABS_RZ, 0, 255, 0, 0);
            ConfigureAbs(fd, ABS_HAT0X, -1, 1, 0, 0);
            ConfigureAbs(fd, ABS_HAT0Y, -1, 1, 0, 0);

            var setup = new UinputSetup
            {
                Id = new InputId { BusType = BUS_USB, Vendor = 0x045E, Product = 0x028E, Version = 0x0110 },
                FfEffectsMax = 0
            };
            var nameBytes = Encoding.UTF8.GetBytes($"EtherBus Virtual Pad {slot.SlotIndex}");
            for (int i = 0; i < Math.Min(nameBytes.Length, 79); i++)
                setup.Name[i] = nameBytes[i];

            if (ioctl(fd, UI_DEV_SETUP, ref setup) < 0 || ioctl(fd, UI_DEV_CREATE) < 0)
            {
                int err = Marshal.GetLastPInvokeError();
                close(fd);
                return Task.FromResult(Result<int?>.Fail("UINPUT_CREATE_FAILED", $"Failed to create uinput virtual gamepad (errno {err})."));
            }

            _slotFds[slot.SlotIndex] = fd;
            _logger.LogInformation("Mounted Linux uinput virtual gamepad for slot {Slot} ({Label}).", slot.SlotIndex, slot.Label);
            return Task.FromResult(Result<int?>.Ok(slot.SlotIndex - 1));
        }
        catch (Exception ex)
        {
            close(fd);
            return Task.FromResult(Result<int?>.Fail("UINPUT_ERROR", ex.Message));
        }
    }

    private static void ConfigureAbs(int fd, ushort code, int min, int max, int fuzz, int flat)
    {
        _ = ioctl(fd, UI_SET_ABSBIT, code);
        var abs = new UinputAbsSetup
        {
            Code = code,
            AbsInfo = new InputAbsInfo { Minimum = min, Maximum = max, Fuzz = fuzz, Flat = flat }
        };
        _ = ioctl(fd, UI_ABS_SETUP, ref abs);
    }

    public Task<Result<bool>> UnmountSlotAsync(int slotIndex, CancellationToken ct)
    {
        if (OperatingSystem.IsLinux() && _slotFds.Remove(slotIndex, out var fd))
        {
            _ = ioctl(fd, UI_DEV_DESTROY);
            close(fd);
        }
        return Task.FromResult(Result<bool>.Ok(true));
    }

    public ValueTask PushStateAsync(int slotIndex, GamepadInputState state, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux() || !_slotFds.TryGetValue(slotIndex, out var fd))
            return ValueTask.CompletedTask;

        foreach (var (mask, keyCode) in XboxButtonMap)
            Emit(fd, EV_KEY, keyCode, (state.Buttons & mask) != 0 ? 1 : 0);

        int hatX = ((state.Buttons & DPAD_RIGHT) != 0 ? 1 : 0) - ((state.Buttons & DPAD_LEFT) != 0 ? 1 : 0);
        int hatY = ((state.Buttons & DPAD_DOWN) != 0 ? 1 : 0) - ((state.Buttons & DPAD_UP) != 0 ? 1 : 0);
        Emit(fd, EV_ABS, ABS_HAT0X, hatX);
        Emit(fd, EV_ABS, ABS_HAT0Y, hatY);

        // Linux evdev ABS_Y / ABS_RY use top-down polarity (negative = UP, positive = DOWN)
        Emit(fd, EV_ABS, ABS_X, state.LeftStickX);
        Emit(fd, EV_ABS, ABS_Y, Math.Clamp(-state.LeftStickY, -32768, 32767));
        Emit(fd, EV_ABS, ABS_Z, state.LeftTrigger);
        Emit(fd, EV_ABS, ABS_RX, state.RightStickX);
        Emit(fd, EV_ABS, ABS_RY, Math.Clamp(-state.RightStickY, -32768, 32767));
        Emit(fd, EV_ABS, ABS_RZ, state.RightTrigger);
        Emit(fd, EV_SYN, 0, 0);
        return ValueTask.CompletedTask;
    }

    private static void Emit(int fd, ushort type, ushort code, int value)
    {
        var ev = new InputEvent { Type = type, Code = code, Value = value };
        _ = write(fd, ref ev, (nuint)Marshal.SizeOf<InputEvent>());
    }

    internal void RaiseRumble(GamepadRumbleState rumble) => RumbleReceived?.Invoke(rumble);

    public ValueTask DisposeAsync()
    {
        if (OperatingSystem.IsLinux())
        {
            foreach (var fd in _slotFds.Values)
            {
                _ = ioctl(fd, UI_DEV_DESTROY);
                close(fd);
            }
        }
        _slotFds.Clear();
        return ValueTask.CompletedTask;
    }
}
