using System.Diagnostics.Tracing;
using EtherBus.Core;

namespace EtherBus.Service.Observability;

/// <summary>
/// Native ETW (Windows) and EventPipe (Linux) EventSource provider ("EtherBus-Service")
/// enabling direct filtering in Windows Performance Recorder (wpr), logman, PerfView, and dotnet-trace
/// with a single IsEnabled() fast-path branch when no tracing session is attached.
/// </summary>
[EventSource(Name = TelemetryConstants.EventSourceName)]
public sealed class EtherBusEventSource : EventSource
{
    public static readonly EtherBusEventSource Log = new();

    private EtherBusEventSource()
    {
    }

    internal EtherBusEventSource(EventSourceSettings settings)
        : base(settings)
    {
    }

    [Event(1, Level = EventLevel.Informational, Message = "Service lifecycle stage={0} mode={1}")]
    public void ServiceLifecycle(string stage, string mode)
    {
        if (IsEnabled())
        {
            WriteEvent(1, stage ?? string.Empty, mode ?? string.Empty);
        }
    }

    [Event(2, Level = EventLevel.Informational, Message = "IPC command={1} ok={2} durationMs={3} correlationId={0}")]
    public void IpcCommandCompleted(string correlationId, string command, bool ok, double durationMs)
    {
        if (IsEnabled())
        {
            WriteEvent(2, correlationId ?? string.Empty, command ?? string.Empty, ok, durationMs);
        }
    }

    [Event(3, Level = EventLevel.Informational, Message = "USB/IP handoff outcome={1} durationMs={2} correlationId={0}")]
    public void UsbIpHandoff(string correlationId, string outcome, double durationMs)
    {
        if (IsEnabled())
        {
            WriteEvent(3, correlationId ?? string.Empty, outcome ?? string.Empty, durationMs);
        }
    }

    [Event(4, Level = EventLevel.Warning, Message = "Virtual gamepad dead-man triggered on slot={0}")]
    public void GamepadDeadManTriggered(int slotIndex)
    {
        if (IsEnabled())
        {
            WriteEvent(4, slotIndex);
        }
    }

    [Event(5, Level = EventLevel.Warning, Message = "Security rejection surface={0} reason={1}")]
    public void SecurityRejection(string surface, string reason)
    {
        if (IsEnabled())
        {
            WriteEvent(5, surface ?? string.Empty, reason ?? string.Empty);
        }
    }

    [Event(6, Level = EventLevel.Informational, Message = "USB/IP reclaim completed outcome={1} durationMs={2} correlationId={0}")]
    public void HubReclaimCompleted(string correlationId, string outcome, double durationMs)
    {
        if (IsEnabled())
        {
            WriteEvent(6, correlationId ?? string.Empty, outcome ?? string.Empty, durationMs);
        }
    }
}
