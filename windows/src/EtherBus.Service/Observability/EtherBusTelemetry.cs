using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using EtherBus.Core;

namespace EtherBus.Service.Observability;

/// <summary>
/// Singleton BCL observability hub owning EtherBus's Meter ("EtherBus.Service") and
/// ActivitySource ("EtherBus.Service") with strictly bounded tag vocabularies.
/// Zero external NuGet dependencies; streams natively to dotnet-counters, ETW/EventPipe,
/// LocalMetricsCollector, and optional Phase 2 OpenTelemetry exporters.
/// </summary>
public sealed class EtherBusTelemetry : IDisposable
{
    private readonly Meter _meter;
    private readonly ActivitySource _activitySource;

    // Virtual gamepad & UDP 3245 instruments
    private readonly Counter<long> _gamepadPackets;
    private readonly Counter<long> _gamepadDeadmanTriggers;
    private readonly Counter<long> _gamepadRumblePackets;
    private readonly Counter<long> _gamepadLeaseRenewals;
    private Func<int> _mountedSlotsProvider = static () => 0;

    // Linux USB/IP host & netlink instruments
    private readonly Counter<long> _hubAttaches;
    private readonly Histogram<double> _hubAttachDurationMs;
    private readonly Histogram<double> _hubSessionDurationMs;
    private readonly Histogram<double> _hubReclaimDurationMs;
    private readonly Counter<long> _hubQuarantines;
    private readonly Histogram<double> _hubHotplugReconcileDurationMs;
    private readonly Counter<long> _hubNetlinkOverflows;
    private readonly Counter<long> _hubPolicyEvaluations;
    private Func<(int Bound, int Active)> _hubCountsProvider = static () => (0, 0);

    // IPC, TLS control & client USB/IP instruments
    private readonly Counter<long> _ipcRequests;
    private readonly Histogram<double> _ipcRequestDurationMs;
    private readonly Counter<long> _controlTlsRequests;
    private readonly Counter<long> _usbIpClientOps;

    public ActivitySource ActivitySource => _activitySource;

    public EtherBusTelemetry(IMeterFactory meterFactory)
    {
        string version = typeof(EtherBusTelemetry).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(EtherBusTelemetry).Assembly.GetName().Version?.ToString()
            ?? "0.0.0";

        _meter = meterFactory.Create(TelemetryConstants.MeterName, version);
        _activitySource = new ActivitySource(TelemetryConstants.ActivitySourceName, version);

        _gamepadPackets = _meter.CreateCounter<long>(
            "etherbus.gamepad.packets", "{packet}", "Inbound UDP 3245 gamepad frames by disposition.");
        _gamepadDeadmanTriggers = _meter.CreateCounter<long>(
            "etherbus.gamepad.deadman_triggers", "{trigger}", "100 ms dead-man neutralizations triggered per virtual slot.");
        _gamepadRumblePackets = _meter.CreateCounter<long>(
            "etherbus.gamepad.rumble_packets", "{packet}", "Reverse force-feedback rumble packet outcomes.");
        _gamepadLeaseRenewals = _meter.CreateCounter<long>(
            "etherbus.gamepad.lease_renewals", "{renewal}", "Remote gamepad transport lease renewal outcomes.");
        _meter.CreateObservableGauge(
            "etherbus.gamepad.slots_mounted", () => _mountedSlotsProvider(), "{slot}", "Currently mounted persistent virtual gamepad slots.");

        _meter.CreateObservableGauge(
            "etherbus.hub.devices_bound", () => _hubCountsProvider().Bound, "{device}", "Physical USB devices currently bound to usbip-host.");
        _meter.CreateObservableGauge(
            "etherbus.hub.sessions_active", () => _hubCountsProvider().Active, "{session}", "Active USB/IP client attachments (usbip_status = 2).");
        var latencyAdvice = new InstrumentAdvice<double>
        {
            HistogramBucketBoundaries = TelemetryConstants.DefaultHistogramBucketsMs
        };

        _hubAttaches = _meter.CreateCounter<long>(
            "etherbus.hub.attaches", "{attach}", "Incoming TCP 3240 OP_REQ_IMPORT handoff outcomes.");
        _hubAttachDurationMs = _meter.CreateHistogram(
            "etherbus.hub.attach.duration", "ms", "Time from OP_REQ_IMPORT accept to usbip_sockfd kernel handoff completion.", advice: latencyAdvice);
        _hubSessionDurationMs = _meter.CreateHistogram(
            "etherbus.hub.session.duration", "ms", "Lifetime of an active USB/IP client session from attach until release or kernel error.", advice: latencyAdvice);
        _hubReclaimDurationMs = _meter.CreateHistogram(
            "etherbus.hub.reclaim.duration", "ms", "Time spent reclaiming a device back to usbip_status = 1.", advice: latencyAdvice);
        _hubQuarantines = _meter.CreateCounter<long>(
            "etherbus.hub.quarantines", "{quarantine}", "Devices entering KernelDeviceStatus.Error quarantine.");
        _hubHotplugReconcileDurationMs = _meter.CreateHistogram(
            "etherbus.hub.hotplug.reconcile.duration", "ms", "Duration of each sysfs discovery and policy reconcile pass.", advice: latencyAdvice);
        _hubNetlinkOverflows = _meter.CreateCounter<long>(
            "etherbus.hub.netlink.overflows", "{overflow}", "NETLINK_KOBJECT_UEVENT ENOBUFS/POLLERR overflow recoveries.");
        _hubPolicyEvaluations = _meter.CreateCounter<long>(
            "etherbus.hub.policy_evaluations", "{evaluation}", "Physical device policy classification totals.");

        _ipcRequests = _meter.CreateCounter<long>(
            "etherbus.ipc.requests", "{request}", "Local Named Pipe / UDS control requests.");
        _ipcRequestDurationMs = _meter.CreateHistogram(
            "etherbus.ipc.request.duration", "ms", "Local IPC request execution latency.", advice: latencyAdvice);
        _controlTlsRequests = _meter.CreateCounter<long>(
            "etherbus.control.tls.requests", "{request}", "Authenticated TCP 3246 TLS control RPCs.");
        _usbIpClientOps = _meter.CreateCounter<long>(
            "etherbus.usbip.client.operations", "{operation}", "Client-side USB/IP attach/detach/query operations.");
    }

    public void RegisterGamepadSlotCountProvider(Func<int> provider) =>
        _mountedSlotsProvider = provider;

    public void RegisterHubGaugesProvider(Func<(int Bound, int Active)> provider) =>
        _hubCountsProvider = provider;

    public void RecordGamepadPacket(string outcome)
    {
        TagList tags = default;
        tags.Add("outcome", outcome);
        _gamepadPackets.Add(1, tags);
    }

    public void RecordGamepadDeadman(int slotIndex)
    {
        string boundedSlot = slotIndex is >= 1 and <= 4 ? slotIndex.ToString(System.Globalization.CultureInfo.InvariantCulture) : "other";
        TagList tags = default;
        tags.Add("slot", boundedSlot);
        _gamepadDeadmanTriggers.Add(1, tags);
        EtherBusEventSource.Log.GamepadDeadManTriggered(slotIndex);
    }

    public void RecordGamepadRumble(string outcome)
    {
        TagList tags = default;
        tags.Add("outcome", outcome);
        _gamepadRumblePackets.Add(1, tags);
    }

    public void RecordGamepadLeaseRenewal(bool ok)
    {
        TagList tags = default;
        tags.Add("outcome", ok ? "ok" : "error");
        _gamepadLeaseRenewals.Add(1, tags);
    }

    public void RecordHubAttach(string outcome, double durationMs)
    {
        TagList attachTags = default;
        attachTags.Add("outcome", outcome);
        _hubAttaches.Add(1, attachTags);

        TagList durationTags = default;
        durationTags.Add("outcome", string.Equals(outcome, "ok", StringComparison.Ordinal) ? "ok" : "error");
        _hubAttachDurationMs.Record(Math.Max(0.0, durationMs), durationTags);
    }

    public void RecordHubSessionDuration(string outcome, double durationMs)
    {
        TagList tags = default;
        tags.Add("outcome", outcome);
        _hubSessionDurationMs.Record(Math.Max(0.0, durationMs), tags);
    }

    public void RecordHubReclaim(string outcome, double durationMs)
    {
        TagList tags = default;
        tags.Add("outcome", outcome);
        _hubReclaimDurationMs.Record(Math.Max(0.0, durationMs), tags);
    }

    public void RecordHubQuarantine(string reason)
    {
        TagList tags = default;
        tags.Add("reason", reason);
        _hubQuarantines.Add(1, tags);
    }

    public void RecordHubReconcileDuration(string trigger, double durationMs)
    {
        TagList tags = default;
        tags.Add("trigger", trigger);
        _hubHotplugReconcileDurationMs.Record(Math.Max(0.0, durationMs), tags);
    }

    public void RecordHubNetlinkOverflow() => _hubNetlinkOverflows.Add(1);

    public void RecordHubPolicyEvaluation(string outcome)
    {
        TagList tags = default;
        tags.Add("outcome", outcome);
        _hubPolicyEvaluations.Add(1, tags);
    }

    public void RecordIpcRequest(string commandTag, string outcome, double durationMs)
    {
        TagList reqTags = default;
        reqTags.Add("command", commandTag);
        reqTags.Add("outcome", outcome);
        _ipcRequests.Add(1, reqTags);

        TagList durTags = default;
        durTags.Add("command", commandTag);
        _ipcRequestDurationMs.Record(Math.Max(0.0, durationMs), durTags);
    }

    public void RecordControlTlsRequest(string direction, string outcome)
    {
        TagList tags = default;
        tags.Add("direction", direction);
        tags.Add("outcome", outcome);
        _controlTlsRequests.Add(1, tags);
    }

    public void RecordUsbIpClientOperation(string op, bool ok)
    {
        TagList tags = default;
        tags.Add("op", op);
        tags.Add("outcome", ok ? "ok" : "error");
        _usbIpClientOps.Add(1, tags);
    }

    public Activity? StartIpcDispatch(string commandTag, string correlationId)
    {
        var activity = _activitySource.StartActivity("etherbus.ipc.dispatch", ActivityKind.Server);
        if (activity is not null)
        {
            activity.SetTag("etherbus.ipc.command", commandTag);
            activity.SetTag("etherbus.correlation_id", correlationId);
        }

        return activity;
    }

    public Activity? StartControlTlsRpc(string verb, ActivityKind kind)
    {
        var activity = _activitySource.StartActivity("etherbus.control.tls.rpc", kind);
        activity?.SetTag("etherbus.control.verb", verb);
        return activity;
    }

    public Activity? StartUsbIpClientOp(string op)
    {
        var activity = _activitySource.StartActivity("etherbus.usbip.client.op", ActivityKind.Client);
        activity?.SetTag("etherbus.usbip.op", op);
        return activity;
    }

    public Activity? StartHubImport() =>
        _activitySource.StartActivity("etherbus.hub.import", ActivityKind.Server);

    public Activity? StartHubReconcile(string trigger)
    {
        var activity = _activitySource.StartActivity("etherbus.hub.reconcile", ActivityKind.Internal);
        activity?.SetTag("etherbus.trigger", trigger);
        return activity;
    }

    public Activity? StartReconcilerTick() =>
        _activitySource.StartActivity("etherbus.reconciler.tick", ActivityKind.Internal);

    public Activity? StartGamepadLeaseRenew(int slotCount)
    {
        var activity = _activitySource.StartActivity("etherbus.gamepad.lease_renew", ActivityKind.Client);
        activity?.SetTag("etherbus.slot_count", slotCount);
        return activity;
    }

    public void Dispose()
    {
        _activitySource.Dispose();
        _meter.Dispose();
    }
}
