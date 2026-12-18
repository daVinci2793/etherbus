using System.Runtime.InteropServices;
using EtherBus.Core;
using Microsoft.Win32.SafeHandles;

namespace EtherBus.Service.Hub;

/// <summary>
/// Pure managed Linux evdev event reader and FF_RUMBLE force-feedback actuator using LibraryImport P/Invoke.
/// </summary>
public sealed partial class LinuxEvdevStreamAdapter : ILinuxEvdevStreamAdapter
{
    private const int O_RDONLY = 0;
    private const int O_RDWR = 2;
    private const int O_NONBLOCK = 0x800;
    private const int O_CLOEXEC = 0x80000;

    private const short POLLIN = 0x0001;
    private const short POLLERR = 0x0008;
    private const short POLLHUP = 0x0010;
    private const short POLLNVAL = 0x0020;

    private const int EAGAIN = 11;
    private const int EINTR = 4;

    private const nuint EVIOCGKEY_96 = 0x80604518;
    private const nuint EVIOCGABS_BASE = 0x80184540;
    private const nuint EVIOCSFF = 0x40304580;
    private const nuint EVIOCRMFF = 0x40044581;

    private const ushort EV_FF = 0x15;
    private const ushort FF_RUMBLE = 0x50;

    [StructLayout(LayoutKind.Sequential)]
    private struct InputEvent
    {
        public CLong TvSec;
        public CLong TvUsec;
        public ushort Type;
        public ushort Code;
        public int Value;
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

    // Verified against Linux UAPI <linux/input.h> on 64-bit x86_64 and aarch64:
    // sizeof(struct ff_effect) == 48 (type@0, id@2, replay.length@10, replay.delay@12, u.rumble.strong@16, weak@18).
    [StructLayout(LayoutKind.Explicit, Size = 48)]
    private struct FfRumbleEffect
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(2)] public short Id;
        [FieldOffset(4)] public ushort Direction;
        [FieldOffset(10)] public ushort ReplayLengthMs;
        [FieldOffset(12)] public ushort ReplayDelayMs;
        [FieldOffset(16)] public ushort StrongMagnitude;
        [FieldOffset(18)] public ushort WeakMagnitude;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    private sealed class EvdevSessionHandle : SafeHandleMinusOneIsInvalid
    {
        public EvdevSessionHandle(int fd) : base(ownsHandle: true) => SetHandle(fd);
        protected override bool ReleaseHandle() => close((int)handle) == 0;
    }

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int open(string pathname, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int close(int fd);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int poll(ref PollFd fds, nuint nfds, int timeout);

    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial nint read(EvdevSessionHandle fd, InputEvent* buffer, nuint count);

    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial nint write(EvdevSessionHandle fd, InputEvent* ev, nuint count);

    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial int ioctl(EvdevSessionHandle fd, nuint request, byte* buffer);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int ioctl(EvdevSessionHandle fd, nuint request, out InputAbsInfo absInfo);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int ioctl(EvdevSessionHandle fd, nuint request, ref FfRumbleEffect effect);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int ioctl(EvdevSessionHandle fd, nuint request, int arg);

    public Result<ILinuxEvdevStreamSession> Open(PhysicalGamepadDescriptor descriptor)
    {
        if (!OperatingSystem.IsLinux())
        {
            return Result<ILinuxEvdevStreamSession>.Fail("UNSUPPORTED_OS", "Linux evdev requires Linux.");
        }

        bool writable = descriptor.SupportsRumble;
        int rawFd = writable
            ? open(descriptor.DevicePath, O_RDWR | O_NONBLOCK | O_CLOEXEC)
            : -1;

        if (rawFd < 0)
        {
            writable = false;
            rawFd = open(descriptor.DevicePath, O_RDONLY | O_NONBLOCK | O_CLOEXEC);
        }

        if (rawFd < 0)
        {
            int err = Marshal.GetLastPInvokeError();
            return Result<ILinuxEvdevStreamSession>.Fail("EVDEV_OPEN_FAILED", $"Failed to open '{descriptor.DevicePath}' (errno {err}).");
        }

        return Result<ILinuxEvdevStreamSession>.Ok(
            new LinuxEvdevStreamSession(descriptor.DevicePath, new EvdevSessionHandle(rawFd), writable));
    }

    private sealed class LinuxEvdevStreamSession(
        string devicePath,
        EvdevSessionHandle fd,
        bool supportsRumble) : ILinuxEvdevStreamSession
    {
        private readonly EvdevSessionHandle _fd = fd;
        private readonly Lock _rumbleLock = new();
        private short _effectId = -1;
        private bool _disposed;

        public string DevicePath { get; } = devicePath;
        public bool SupportsRumble { get; } = supportsRumble;

        public unsafe EvdevKernelSnapshot ReadKernelSnapshot(IReadOnlyCollection<ushort> axisCodes)
        {
            byte[] keyBits = new byte[96];
            if (!_disposed && !_fd.IsInvalid)
            {
                fixed (byte* pKey = keyBits)
                {
                    _ = ioctl(_fd, EVIOCGKEY_96, pKey);
                }
            }

            var axisValues = new Dictionary<ushort, int>(axisCodes.Count);
            if (!_disposed && !_fd.IsInvalid)
            {
                foreach (ushort code in axisCodes)
                {
                    if (ioctl(_fd, EVIOCGABS_BASE + code, out var info) >= 0)
                    {
                        axisValues[code] = info.Value;
                    }
                }
            }

            return new EvdevKernelSnapshot(keyBits, axisValues);
        }

        public unsafe int PollAndReadEvents(Span<EvdevRawEvent> destination, int timeoutMs)
        {
            if (_disposed || _fd.IsInvalid || destination.IsEmpty)
            {
                return -1;
            }

            bool addedRef = false;
            try
            {
                _fd.DangerousAddRef(ref addedRef);
                var pfd = new PollFd { Fd = (int)_fd.DangerousGetHandle(), Events = POLLIN };
                int ready = poll(ref pfd, 1, timeoutMs);
                if (ready < 0)
                {
                    int err = Marshal.GetLastPInvokeError();
                    return err == EINTR ? 0 : -1;
                }

                if (ready == 0)
                {
                    return 0;
                }

                if ((pfd.Revents & (POLLERR | POLLHUP | POLLNVAL)) != 0 && (pfd.Revents & POLLIN) == 0)
                {
                    return -1;
                }

                int maxCount = Math.Min(destination.Length, 64);
                InputEvent* rawBuf = stackalloc InputEvent[maxCount];
                nuint evSize = (nuint)sizeof(InputEvent);
                nint bytesRead = read(_fd, rawBuf, evSize * (nuint)maxCount);
                if (bytesRead < 0)
                {
                    int err = Marshal.GetLastPInvokeError();
                    return err is EAGAIN or EINTR ? 0 : -1;
                }

                if (bytesRead == 0)
                {
                    return -1;
                }

                int count = (int)((nuint)bytesRead / evSize);
                for (int i = 0; i < count; i++)
                {
                    destination[i] = new EvdevRawEvent(rawBuf[i].Type, rawBuf[i].Code, rawBuf[i].Value);
                }

                return count;
            }
            catch (ObjectDisposedException)
            {
                return -1;
            }
            finally
            {
                if (addedRef)
                {
                    _fd.DangerousRelease();
                }
            }
        }

        public unsafe bool ApplyRumble(byte largeMotor, byte smallMotor)
        {
            if (!SupportsRumble)
            {
                return false;
            }

            using var guard = _rumbleLock.EnterScope();
            if (_disposed || _fd.IsInvalid)
            {
                return false;
            }

            bool stop = largeMotor == 0 && smallMotor == 0;
            if (stop)
            {
                if (_effectId >= 0)
                {
                    var stopEv = new InputEvent { Type = EV_FF, Code = (ushort)_effectId, Value = 0 };
                    return WriteEventRetryEintr(_fd, &stopEv);
                }

                return true;
            }

            // 15s hardware fail-safe ceiling prevents indefinite vibration if a UDP (0,0) stop packet is lost,
            // while normal stop packets, stream Dispose, and kernel fd close still terminate immediately.
            var effect = new FfRumbleEffect
            {
                Type = FF_RUMBLE,
                Id = _effectId,
                ReplayLengthMs = 15_000,
                ReplayDelayMs = 0,
                StrongMagnitude = (ushort)(largeMotor * 257),
                WeakMagnitude = (ushort)(smallMotor * 257)
            };

            int ioctlRc;
            do
            {
                ioctlRc = ioctl(_fd, EVIOCSFF, ref effect);
            }
            while (ioctlRc < 0 && Marshal.GetLastPInvokeError() == EINTR);

            if (ioctlRc < 0)
            {
                return false;
            }

            _effectId = effect.Id;
            var playEv = new InputEvent { Type = EV_FF, Code = (ushort)_effectId, Value = 1 };
            return WriteEventRetryEintr(_fd, &playEv);
        }

        private static unsafe bool WriteEventRetryEintr(EvdevSessionHandle fd, InputEvent* ev)
        {
            nuint size = (nuint)sizeof(InputEvent);
            for (int attempt = 0; attempt < 5; attempt++)
            {
                nint written = write(fd, ev, size);
                if (written == (nint)size)
                {
                    return true;
                }

                if (written < 0 && Marshal.GetLastPInvokeError() == EINTR)
                {
                    continue;
                }

                return false;
            }

            return false;
        }

        public unsafe void Dispose()
        {
            using var guard = _rumbleLock.EnterScope();
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (SupportsRumble && _effectId >= 0 && !_fd.IsInvalid)
            {
                try
                {
                    var stopEv = new InputEvent { Type = EV_FF, Code = (ushort)_effectId, Value = 0 };
                    _ = write(_fd, &stopEv, (nuint)sizeof(InputEvent));
                    _ = ioctl(_fd, EVIOCRMFF, _effectId);
                }
                catch
                {
                    // Best-effort motor stop; kernel also auto-erases effects when fd closes.
                }
            }

            _fd.Dispose();
        }
    }
}
