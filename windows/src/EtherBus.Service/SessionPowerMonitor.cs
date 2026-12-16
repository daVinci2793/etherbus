using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace EtherBus.Service;

/// <summary>
/// Session 0-safe power suspend/resume monitor using Win32 PowerRegisterSuspendResumeNotification.
/// Unlike SystemEvents.PowerModeChanged, this works without a desktop window message pump.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class SessionPowerMonitor : IDisposable
{
    private const uint DEVICE_NOTIFY_CALLBACK = 2;
    private const uint PBT_APMSUSPEND = 0x0004;
    private const uint PBT_APMRESUMESUSPEND = 0x0007;
    private const uint PBT_APMRESUMEAUTOMATIC = 0x0012;

    private readonly ILogger<SessionPowerMonitor> _logger;
    private readonly Action<bool> _onPowerSuspendedChanged;
    private readonly DeviceNotifyCallbackRoutine _callback;
    private IntPtr _registrationHandle;
    private bool _disposed;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint DeviceNotifyCallbackRoutine(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    [LibraryImport("powrprof.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint PowerRegisterSuspendResumeNotification(
        uint flags,
        ref DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS recipient,
        out IntPtr registrationHandle);

    [LibraryImport("powrprof.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint PowerUnregisterSuspendResumeNotification(IntPtr registrationHandle);

    public SessionPowerMonitor(ILogger<SessionPowerMonitor> logger, Action<bool> onPowerSuspendedChanged)
    {
        _logger = logger;
        _onPowerSuspendedChanged = onPowerSuspendedChanged;
        _callback = HandlePowerEvent;

        var parameters = new DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
        {
            Callback = Marshal.GetFunctionPointerForDelegate(_callback),
            Context = IntPtr.Zero
        };

        uint result = PowerRegisterSuspendResumeNotification(DEVICE_NOTIFY_CALLBACK, ref parameters, out _registrationHandle);
        if (result != 0)
        {
            _logger.LogWarning("PowerRegisterSuspendResumeNotification failed with Win32 error {ErrorCode}", result);
            _registrationHandle = IntPtr.Zero;
        }
    }

    private uint HandlePowerEvent(IntPtr context, uint type, IntPtr setting)
    {
        switch (type)
        {
            case PBT_APMSUSPEND:
                _logger.LogInformation("System power suspend detected in Session 0 monitor.");
                _onPowerSuspendedChanged(true);
                break;
            case PBT_APMRESUMESUSPEND:
            case PBT_APMRESUMEAUTOMATIC:
                _logger.LogInformation("System power resume detected in Session 0 monitor.");
                _onPowerSuspendedChanged(false);
                break;
        }
        return 0;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_registrationHandle != IntPtr.Zero)
        {
            _ = PowerUnregisterSuspendResumeNotification(_registrationHandle);
            _registrationHandle = IntPtr.Zero;
        }
    }
}
