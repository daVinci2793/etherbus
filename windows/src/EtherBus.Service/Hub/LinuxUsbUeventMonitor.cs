using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using EtherBus.Core;
using EtherBus.Service.Observability;
using Microsoft.Win32.SafeHandles;

namespace EtherBus.Service.Hub;

/// <summary>
/// Event-driven Linux `AF_NETLINK` (`NETLINK_KOBJECT_UEVENT`) monitor listening for physical USB
/// device lifecycle uevents so `HubHostWorker` reconciles hotplug transitions in milliseconds
/// instead of waiting for periodic sysfs polling. Degrades gracefully to polling if netlink is unavailable.
/// </summary>
internal sealed partial class LinuxUsbUeventMonitor(
    ILogger<LinuxUsbUeventMonitor> logger,
    EtherBusTelemetry? telemetry = null)
{
    private const int AfNetlink = 16;
    private const int SockDgram = 2;
    private const int SockCloexec = 0x80000;
    private const int NetlinkKobjectUevent = 15;
    private const int SolSocket = 1;
    private const int SoRcvBuf = 8;
    private const uint KernelUeventGroup = 1;
    private const short PollIn = 0x0001;
    private const short PollErr = 0x0008;
    private const short PollHup = 0x0010;
    private const short PollNval = 0x0020;
    private const int MsgDontWait = 0x40;
    private const int Eintr = 4;
    private const int Eagain = 11;
    private const int Enobufs = 105;

    private readonly ILogger<LinuxUsbUeventMonitor> _logger = logger;
    private volatile bool _isActive;

    public bool IsActive => _isActive;

    public Task RunAsync(Action onPhysicalUsbChange, CancellationToken ct, Action? onPhysicalInputChange = null)
    {
        if (!OperatingSystem.IsLinux())
        {
            return Task.CompletedTask;
        }

        return Task.Factory.StartNew(
            () =>
            {
                if (OperatingSystem.IsLinux())
                {
                    RunLinuxLoop(onPhysicalUsbChange, onPhysicalInputChange, ct);
                }
            },
            ct,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    [SupportedOSPlatform("linux")]
    private void RunLinuxLoop(Action onPhysicalUsbChange, Action? onPhysicalInputChange, CancellationToken ct)
    {
        int rawFd = NativeSocket(AfNetlink, SockDgram | SockCloexec, NetlinkKobjectUevent);
        if (rawFd < 0)
        {
            EtherBusLog.NetlinkSocketOpenFailed(_logger, Marshal.GetLastPInvokeError());
            return;
        }

        using var handle = new NetlinkSafeHandle(rawFd);
        int rcvBuf = 128 * 1024;
        _ = NativeSetSockOpt(handle, SolSocket, SoRcvBuf, ref rcvBuf, sizeof(int));

        var addr = new SockAddrNl
        {
            NlFamily = AfNetlink,
            NlPad = 0,
            NlPid = 0,
            NlGroups = KernelUeventGroup
        };

        if (NativeBind(handle, ref addr, (uint)Marshal.SizeOf<SockAddrNl>()) != 0)
        {
            EtherBusLog.NetlinkSocketBindFailed(_logger, Marshal.GetLastPInvokeError());
            return;
        }

        _isActive = true;
        EtherBusLog.NetlinkMonitorActive(_logger);
        // Trigger one reconciliation after bind so any hotplug between startup and bind is never missed.
        onPhysicalUsbChange();

        byte[] buffer = new byte[8192];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var pfd = new PollFd { Fd = rawFd, Events = PollIn, Revents = 0 };
                int ready = NativePoll(ref pfd, 1, 250);
                if (ready == 0)
                {
                    continue;
                }

                if (ready < 0)
                {
                    int err = Marshal.GetLastPInvokeError();
                    if (err == Eintr)
                    {
                        continue;
                    }

                    EtherBusLog.NetlinkPollFailed(_logger, err);
                    break;
                }

                if ((pfd.Revents & (PollHup | PollNval)) != 0)
                {
                    EtherBusLog.NetlinkSocketClosed(_logger, pfd.Revents);
                    break;
                }

                if ((pfd.Revents & PollErr) != 0)
                {
                    // Drain kernel socket error (typically ENOBUFS overflow) and force full sysfs reconciliation.
                    _ = NativeRecv(handle, buffer, (nuint)buffer.Length, MsgDontWait);
                    int err = Marshal.GetLastPInvokeError();
                    telemetry?.RecordHubNetlinkOverflow();
                    EtherBusLog.NetlinkSocketOverflow(_logger, err);
                    onPhysicalUsbChange();
                    if (err is not (Enobufs or Eagain or Eintr or 0))
                    {
                        break;
                    }

                    continue;
                }

                if ((pfd.Revents & PollIn) == 0)
                {
                    continue;
                }

                nint received = NativeRecv(handle, buffer, (nuint)buffer.Length, MsgDontWait);
                if (received < 0)
                {
                    int err = Marshal.GetLastPInvokeError();
                    if (err == Enobufs)
                    {
                        telemetry?.RecordHubNetlinkOverflow();
                        EtherBusLog.NetlinkEnobufsOverflow(_logger);
                        onPhysicalUsbChange();
                        continue;
                    }
                    if (err is Eagain or Eintr)
                    {
                        continue;
                    }

                    EtherBusLog.NetlinkRecvFailed(_logger, err);
                    break;
                }

                if (received > 0)
                {
                    var datagram = buffer.AsSpan(0, (int)received);
                    if (LinuxUeventParser.IsRelevantPhysicalUsbEvent(datagram))
                    {
                        onPhysicalUsbChange();
                    }
                    else if (onPhysicalInputChange is not null && LinuxUeventParser.IsRelevantPhysicalInputEvent(datagram))
                    {
                        onPhysicalInputChange();
                    }
                }
            }
        }
        finally
        {
            _isActive = false;
            if (!ct.IsCancellationRequested)
            {
                onPhysicalUsbChange();
            }
        }
    }

    private sealed class NetlinkSafeHandle : SafeHandleMinusOneIsInvalid
    {
        public NetlinkSafeHandle(int fd) : base(ownsHandle: true) => SetHandle(fd);
        protected override bool ReleaseHandle() => NativeClose((int)handle) == 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SockAddrNl
    {
        public ushort NlFamily;
        public ushort NlPad;
        public uint NlPid;
        public uint NlGroups;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [LibraryImport("libc", EntryPoint = "socket", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int NativeSocket(int domain, int type, int protocol);

    [LibraryImport("libc", EntryPoint = "bind", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int NativeBind(NetlinkSafeHandle sockfd, ref SockAddrNl addr, uint addrlen);

    [LibraryImport("libc", EntryPoint = "setsockopt", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int NativeSetSockOpt(NetlinkSafeHandle sockfd, int level, int optname, ref int optval, int optlen);

    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int NativePoll(ref PollFd fds, nuint nfds, int timeoutMs);

    [LibraryImport("libc", EntryPoint = "recv", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial nint NativeRecv(NetlinkSafeHandle sockfd, byte[] buf, nuint len, int flags);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int NativeClose(int fd);
}
