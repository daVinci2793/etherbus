using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using EtherBus.Core;
using EtherBus.Service.Observability;
using Microsoft.Win32.SafeHandles;

namespace EtherBus.Service.Gamepads;

/// <summary>
/// Pure managed .NET 10 Linux /dev/uinput virtual Xbox 360 gamepad adapter.
/// Zero C++ build dependencies; compiles cleanly for linux-x64 and linux-arm64.
/// </summary>
public sealed partial class LinuxUinputBackend : IVirtualGamepadBackend
{
    private const int O_RDWR = 2;
    private const int O_NONBLOCK = 0x800;
    private const int O_CLOEXEC = 0x80000;

    private const uint UI_SET_EVBIT = 0x40045564;
    private const uint UI_SET_KEYBIT = 0x40045565;
    private const uint UI_SET_ABSBIT = 0x40045567;
    private const uint UI_SET_FFBIT = 0x4004556b;
    private const uint UI_DEV_SETUP = 0x405c5503;
    private const uint UI_ABS_SETUP = 0x401c5504;
    private const uint UI_DEV_CREATE = 0x5501;
    private const uint UI_DEV_DESTROY = 0x5502;
    private const uint UI_BEGIN_FF_UPLOAD = 0xc06855c8;
    private const uint UI_END_FF_UPLOAD = 0x406855c9;
    private const uint UI_BEGIN_FF_ERASE = 0xc00c55ca;
    private const uint UI_END_FF_ERASE = 0x400c55cb;

    private const int EV_SYN = 0x00;
    private const int EV_KEY = 0x01;
    private const int EV_ABS = 0x03;
    private const int EV_FF = 0x15;
    private const ushort EV_UINPUT = 0x0101;
    private const ushort UI_FF_UPLOAD = 1;
    private const ushort UI_FF_ERASE = 2;
    private const int FF_RUMBLE = 0x50;
    private const ushort BUS_USB = 0x03;
    private const short POLLIN = 0x0001;
    private const int EAGAIN = 11;
    private const int EINTR = 4;

    private const ushort ABS_X = 0x00;
    private const ushort ABS_Y = 0x01;
    private const ushort ABS_Z = 0x02;
    private const ushort ABS_RX = 0x03;
    private const ushort ABS_RY = 0x04;
    private const ushort ABS_RZ = 0x05;
    private const ushort ABS_HAT0X = 0x10;
    private const ushort ABS_HAT0Y = 0x11;

    // Virtual device identifies as Xbox 360 Wired (045e:028e:0110); SDL2 and Linux xpad map
    // ascending key codes 0x130=A, 0x131=B, 0x133(BTN_X)=X, 0x134(BTN_Y)=Y.
    private static readonly (uint Mask, ushort KeyCode)[] XboxButtonMap =
    [
        (0x0001, 0x130), // BTN_A / BTN_SOUTH (A)
        (0x0002, 0x131), // BTN_B / BTN_EAST (B)
        (0x0004, 0x133), // BTN_X (Xbox X)
        (0x0008, 0x134), // BTN_Y (Xbox Y)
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

    private sealed record MountedSlot(
        UinputDeviceHandle Fd,
        CancellationTokenSource? FfCts,
        Thread? FfThread,
        UinputForceFeedbackState FfState);

    private const int EventsPerStateFrame = 20;

    internal delegate void InputEventBatchWriter(UinputDeviceHandle fd, ReadOnlySpan<InputEvent> events);

    private readonly ILogger<LinuxUinputBackend> _logger;
    private readonly Dictionary<int, MountedSlot> _slots = new();
    private readonly InputEventBatchWriter _emitBatch;
    private readonly Lock _gate = new();
    private bool _disposed;
    private long? _lastSubmitWarning;

    public string BackendName => "Linux uinput (/dev/uinput)";
    public bool SupportsRumble => true;
    public bool SupportsRumbleForProfile(VirtualGamepadProfile profile) => true;
    public event Action<GamepadRumbleState>? RumbleReceived;

    public LinuxUinputBackend(ILogger<LinuxUinputBackend> logger) : this(logger, EmitBatch)
    {
    }

    internal LinuxUinputBackend(ILogger<LinuxUinputBackend> logger, Action<UinputDeviceHandle, ushort, ushort, int> emit)
        : this(logger, (fd, events) =>
        {
            foreach (var ev in events)
            {
                emit(fd, ev.Type, ev.Code, ev.Value);
            }
        })
    {
    }

    internal LinuxUinputBackend(ILogger<LinuxUinputBackend> logger, InputEventBatchWriter emitBatch)
    {
        _logger = logger;
        _emitBatch = emitBatch;
    }

    internal sealed class UinputDeviceHandle : SafeHandleMinusOneIsInvalid
    {
        private readonly Func<int, bool> _release;

        internal UinputDeviceHandle(int fd, Func<int, bool> release) : base(ownsHandle: true)
        {
            _release = release;
            SetHandle(fd);
        }

        protected override bool ReleaseHandle() => _release((int)handle);
    }

    private static bool ReleaseDevice(int fd)
    {
        _ = destroy(fd, UI_DEV_DESTROY);
        return close(fd) == 0;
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
    internal struct InputEvent
    {
        public CLong TvSec;
        public CLong TvUsec;
        public ushort Type;
        public ushort Code;
        public int Value;
    }

    // Verified against Linux UAPI <linux/uinput.h> and <linux/input.h> on 64-bit x86_64 and aarch64:
    // sizeof(struct ff_effect) = 48 (type@0, id@2, replay.length@10, replay.delay@12, u.rumble.strong@16, u.rumble.weak@18),
    // sizeof(struct uinput_ff_upload) = 104 (request_id@0, retval@4, effect@8, old@56).
    [StructLayout(LayoutKind.Explicit, Size = 104)]
    private struct UinputFfUpload
    {
        [FieldOffset(0)] public uint RequestId;
        [FieldOffset(4)] public int RetVal;
        [FieldOffset(8)] public ushort EffectType;
        [FieldOffset(10)] public short EffectId;
        [FieldOffset(18)] public ushort ReplayLengthMs;
        [FieldOffset(20)] public ushort ReplayDelayMs;
        [FieldOffset(24)] public ushort StrongMagnitude;
        [FieldOffset(26)] public ushort WeakMagnitude;
    }

    // Verified sizeof(struct uinput_ff_erase) = 12 (request_id@0, retval@4, effect_id@8).
    [StructLayout(LayoutKind.Explicit, Size = 12)]
    private struct UinputFfErase
    {
        [FieldOffset(0)] public uint RequestId;
        [FieldOffset(4)] public int RetVal;
        [FieldOffset(8)] public uint EffectId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int open(string pathname, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int close(int fd);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int ioctl(UinputDeviceHandle fd, nuint request, int arg);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int ioctl(UinputDeviceHandle fd, nuint request, ref UinputSetup setup);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int ioctl(UinputDeviceHandle fd, nuint request, ref UinputAbsSetup setup);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int ioctl(UinputDeviceHandle fd, nuint request, ref UinputFfUpload upload);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int ioctl(UinputDeviceHandle fd, nuint request, ref UinputFfErase erase);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int ioctl(UinputDeviceHandle fd, nuint request);

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int destroy(int fd, nuint request);

    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial nint write(UinputDeviceHandle fd, InputEvent* events, nuint count);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint read(UinputDeviceHandle fd, out InputEvent ev, nuint count);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int poll(ref PollFd fds, nuint nfds, int timeout);

    public Result<string> ProbeAvailability()
    {
        if (!OperatingSystem.IsLinux())
        {
            return Result<string>.Fail("UNSUPPORTED_OS", "Linux uinput is Linux-only.");
        }

        return File.Exists("/dev/uinput")
            ? Result<string>.Ok("/dev/uinput ready (input and EV_FF rumble supported).")
            : Result<string>.Fail("UINPUT_MISSING", "/dev/uinput not found (run: modprobe uinput).");
    }

    public unsafe Task<Result<int?>> MountSlotAsync(GamepadSlotConfig slot, CancellationToken ct)
    {
        using var operation = _gate.EnterScope();
        ct.ThrowIfCancellationRequested();
        if (_disposed)
        {
            return Task.FromResult(Result<int?>.Fail("BACKEND_DISPOSED", "The gamepad backend is closed."));
        }

        if (_slots.ContainsKey(slot.SlotIndex))
        {
            return Task.FromResult(Result<int?>.Fail("SLOT_ALREADY_MOUNTED", "The gamepad slot is already mounted."));
        }

        if (!OperatingSystem.IsLinux())
        {
            return Task.FromResult(Result<int?>.Fail("UNSUPPORTED_OS", "Linux uinput is Linux-only."));
        }

        int rawFd = open("/dev/uinput", O_RDWR | O_NONBLOCK | O_CLOEXEC);
        if (rawFd < 0)
        {
            return Task.FromResult(Result<int?>.Fail("UINPUT_OPEN_FAILED", $"Failed to open /dev/uinput (errno {Marshal.GetLastPInvokeError()})."));
        }

        var fd = new UinputDeviceHandle(rawFd, ReleaseDevice);
        try
        {
            CheckIoctl(ioctl(fd, UI_SET_EVBIT, EV_KEY));
            CheckIoctl(ioctl(fd, UI_SET_EVBIT, EV_ABS));
            CheckIoctl(ioctl(fd, UI_SET_EVBIT, EV_FF));
            CheckIoctl(ioctl(fd, UI_SET_FFBIT, FF_RUMBLE));
            foreach (var (_, btn) in XboxButtonMap)
            {
                CheckIoctl(ioctl(fd, UI_SET_KEYBIT, btn));
            }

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
                FfEffectsMax = 16
            };
            byte[] nameBytes = Encoding.UTF8.GetBytes($"EtherBus Virtual Pad {slot.SlotIndex}");
            for (int i = 0; i < Math.Min(nameBytes.Length, 79); i++)
            {
                setup.Name[i] = nameBytes[i];
            }

            if (ioctl(fd, UI_DEV_SETUP, ref setup) < 0 || ioctl(fd, UI_DEV_CREATE) < 0)
            {
                int err = Marshal.GetLastPInvokeError();
                fd.Dispose();
                return Task.FromResult(Result<int?>.Fail("UINPUT_CREATE_FAILED", $"Failed to create uinput virtual gamepad (errno {err})."));
            }

            var ffState = new UinputForceFeedbackState();
            var ffCts = new CancellationTokenSource();
            var ffToken = ffCts.Token;
            var ffThread = new Thread(() => RunForceFeedbackLoop(slot.SlotIndex, fd, ffState, ffToken))
            {
                IsBackground = true,
                Name = $"uinput-ff-slot-{slot.SlotIndex}"
            };
            _slots.Add(slot.SlotIndex, new MountedSlot(fd, ffCts, ffThread, ffState));
            ffThread.Start();

            EtherBusLog.UinputMounted(_logger, slot.SlotIndex, slot.Label);
            return Task.FromResult(Result<int?>.Ok(slot.SlotIndex - 1));
        }
        catch (Exception ex)
        {
            fd.Dispose();
            return Task.FromResult(Result<int?>.Fail("UINPUT_ERROR", ex.Message));
        }
    }

    private void RunForceFeedbackLoop(int slotIndex, UinputDeviceHandle fd, UinputForceFeedbackState ffState, CancellationToken ct)
    {
        bool addedRef = false;
        try
        {
            fd.DangerousAddRef(ref addedRef);
            nuint evSize = (nuint)Marshal.SizeOf<InputEvent>();
            int rawFd = (int)fd.DangerousGetHandle();
            long startedAt = TimeProvider.System.GetTimestamp();

            while (!ct.IsCancellationRequested)
            {
                var nowBeforePoll = TimeProvider.System.GetElapsedTime(startedAt);
                int pollTimeoutMs = ffState.GetNextPollTimeoutMs(nowBeforePoll, maxWaitMs: 50);
                var pfd = new PollFd { Fd = rawFd, Events = POLLIN };
                int ready = poll(ref pfd, 1, pollTimeoutMs);
                var now = TimeProvider.System.GetElapsedTime(startedAt);

                if (ready < 0)
                {
                    int err = Marshal.GetLastPInvokeError();
                    if (err == EINTR)
                    {
                        continue;
                    }

                    if (!ct.IsCancellationRequested)
                    {
                        EtherBusLog.UinputFfPollExited(_logger, slotIndex, err);
                    }

                    break;
                }

                if (ready > 0 && (pfd.Revents & POLLIN) != 0)
                {
                    while (!ct.IsCancellationRequested)
                    {
                        nint n = read(fd, out var ev, evSize);
                        if (n != (nint)evSize)
                        {
                            if (n < 0)
                            {
                                int err = Marshal.GetLastPInvokeError();
                                if (err is EAGAIN or EINTR)
                                {
                                    break;
                                }
                            }
                            return;
                        }

                        now = TimeProvider.System.GetElapsedTime(startedAt);
                        RumbleLevels? delta = null;
                        if (ev.Type == EV_UINPUT && ev.Code == UI_FF_UPLOAD)
                        {
                            var upload = new UinputFfUpload { RequestId = unchecked((uint)ev.Value) };
                            if (ioctl(fd, UI_BEGIN_FF_UPLOAD, ref upload) == 0)
                            {
                                try
                                {
                                    delta = ffState.UploadEffect(
                                        upload.EffectId,
                                        upload.EffectType,
                                        upload.StrongMagnitude,
                                        upload.WeakMagnitude,
                                        upload.ReplayLengthMs,
                                        upload.ReplayDelayMs,
                                        now);
                                    upload.RetVal = 0;
                                }
                                finally
                                {
                                    _ = ioctl(fd, UI_END_FF_UPLOAD, ref upload);
                                }
                            }
                        }
                        else if (ev.Type == EV_UINPUT && ev.Code == UI_FF_ERASE)
                        {
                            var erase = new UinputFfErase { RequestId = unchecked((uint)ev.Value) };
                            if (ioctl(fd, UI_BEGIN_FF_ERASE, ref erase) == 0)
                            {
                                try
                                {
                                    delta = ffState.EraseEffect((int)erase.EffectId, now);
                                    erase.RetVal = 0;
                                }
                                finally
                                {
                                    _ = ioctl(fd, UI_END_FF_ERASE, ref erase);
                                }
                            }
                        }
                        else if (ev.Type == EV_FF)
                        {
                            delta = ffState.HandlePlay(ev.Code, ev.Value, now);
                        }

                        if (delta is { } levels)
                        {
                            RaiseRumble(new GamepadRumbleState(slotIndex, levels.LargeMotor, levels.SmallMotor, DateTimeOffset.UtcNow));
                        }
                    }
                }

                if (ffState.Tick(now) is { } tickLevels)
                {
                    RaiseRumble(new GamepadRumbleState(slotIndex, tickLevels.LargeMotor, tickLevels.SmallMotor, DateTimeOffset.UtcNow));
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // Expected if handle closed before the FF thread acquired its ref.
        }
        finally
        {
            ffState.Reset();
            if (addedRef)
            {
                fd.DangerousRelease();
            }
        }
    }

    private static void ConfigureAbs(UinputDeviceHandle fd, ushort code, int min, int max, int fuzz, int flat)
    {
        CheckIoctl(ioctl(fd, UI_SET_ABSBIT, code));
        var abs = new UinputAbsSetup
        {
            Code = code,
            AbsInfo = new InputAbsInfo { Minimum = min, Maximum = max, Fuzz = fuzz, Flat = flat }
        };
        CheckIoctl(ioctl(fd, UI_ABS_SETUP, ref abs));
    }

    private static void CheckIoctl(int result)
    {
        if (result < 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    public Task<Result<bool>> UnmountSlotAsync(int slotIndex, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        MountedSlot? removed;
        using (_gate.EnterScope())
        {
            _slots.Remove(slotIndex, out removed);
        }
        if (removed is not null)
        {
            ReleaseMountedSlot(removed);
        }

        return Task.FromResult(Result<bool>.Ok(true));
    }

    public ValueTask PushStateAsync(int slotIndex, GamepadInputState state, CancellationToken ct)
    {
        using var operation = _gate.EnterScope();
        ct.ThrowIfCancellationRequested();
        if (_disposed || !_slots.TryGetValue(slotIndex, out var slot))
        {
            return ValueTask.CompletedTask;
        }

        var fd = slot.Fd;

        try
        {
            Span<InputEvent> batch = stackalloc InputEvent[EventsPerStateFrame];
            FillStateEvents(batch, state);
            _emitBatch(fd, batch);
        }
        catch (IOException ex)
        {
            long now = TimeProvider.System.GetTimestamp();
            if (_lastSubmitWarning is not { } previous || TimeProvider.System.GetElapsedTime(previous, now) >= TimeSpan.FromSeconds(5))
            {
                _lastSubmitWarning = now;
                EtherBusLog.UinputSubmitFailed(_logger, ex, slotIndex);
            }
        }
        return ValueTask.CompletedTask;
    }

    internal static void FillStateEvents(Span<InputEvent> events, GamepadInputState state)
    {
        int idx = 0;
        foreach (var (mask, keyCode) in XboxButtonMap)
        {
            events[idx++] = new InputEvent { Type = EV_KEY, Code = keyCode, Value = (state.Buttons & mask) != 0 ? 1 : 0 };
        }

        int hatX = ((state.Buttons & DPAD_RIGHT) != 0 ? 1 : 0) - ((state.Buttons & DPAD_LEFT) != 0 ? 1 : 0);
        int hatY = ((state.Buttons & DPAD_DOWN) != 0 ? 1 : 0) - ((state.Buttons & DPAD_UP) != 0 ? 1 : 0);
        events[idx++] = new InputEvent { Type = EV_ABS, Code = ABS_HAT0X, Value = hatX };
        events[idx++] = new InputEvent { Type = EV_ABS, Code = ABS_HAT0Y, Value = hatY };

        // Linux evdev ABS_Y / ABS_RY use top-down polarity (negative = UP, positive = DOWN).
        events[idx++] = new InputEvent { Type = EV_ABS, Code = ABS_X, Value = state.LeftStickX };
        events[idx++] = new InputEvent { Type = EV_ABS, Code = ABS_Y, Value = Math.Clamp(-state.LeftStickY, -32768, 32767) };
        events[idx++] = new InputEvent { Type = EV_ABS, Code = ABS_Z, Value = state.LeftTrigger };
        events[idx++] = new InputEvent { Type = EV_ABS, Code = ABS_RX, Value = state.RightStickX };
        events[idx++] = new InputEvent { Type = EV_ABS, Code = ABS_RY, Value = Math.Clamp(-state.RightStickY, -32768, 32767) };
        events[idx++] = new InputEvent { Type = EV_ABS, Code = ABS_RZ, Value = state.RightTrigger };
        events[idx] = new InputEvent { Type = EV_SYN, Code = 0, Value = 0 };
    }

    internal void RegisterMountedDevice(int slotIndex, UinputDeviceHandle fd)
    {
        using var operation = _gate.EnterScope();
        ObjectDisposedException.ThrowIf(_disposed, this);
        _slots.Add(slotIndex, new MountedSlot(fd, null, null, new UinputForceFeedbackState()));
    }

    private static void ReleaseMountedSlot(MountedSlot slot)
    {
        try { slot.FfCts?.Cancel(); } catch { }
        try { slot.FfThread?.Join(TimeSpan.FromMilliseconds(500)); } catch { }
        slot.FfCts?.Dispose();
        // SafeHandle reference counting keeps fd open until FfThread exits its finally block.
        slot.Fd.Dispose();
    }

    private static unsafe void EmitBatch(UinputDeviceHandle fd, ReadOnlySpan<InputEvent> events)
    {
        if (events.IsEmpty)
        {
            return;
        }

        int totalBytes = events.Length * Marshal.SizeOf<InputEvent>();
        fixed (InputEvent* ptr = events)
        {
            // Mainline Linux drivers/input/misc/uinput.c uinput_write() loops over all input_event structs in one syscall.
            if (write(fd, ptr, (nuint)totalBytes) != totalBytes)
            {
                throw new IOException($"Incomplete uinput batch write (errno {Marshal.GetLastPInvokeError()}).");
            }
        }
    }

    internal void RaiseRumble(GamepadRumbleState rumble) => RumbleReceived?.Invoke(rumble);

    public ValueTask DisposeAsync()
    {
        List<MountedSlot> toRelease;
        using (_gate.EnterScope())
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            _disposed = true;
            toRelease = [.. _slots.Values];
            _slots.Clear();
        }
        foreach (var slot in toRelease)
        {
            ReleaseMountedSlot(slot);
        }

        return ValueTask.CompletedTask;
    }
}
