using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Diagnostics.Tracing;
using System.Text.Json;
using EtherBus.Core;
using EtherBus.Service;
using EtherBus.Service.Gamepads;
using EtherBus.Service.Observability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EtherBus.Tests;

[CollectionDefinition("ProcessGlobalObservability", DisableParallelization = true)]
public sealed class ProcessGlobalObservabilityCollection;

[Collection("ProcessGlobalObservability")]
public sealed class ObservabilityInstrumentationTests
{
    private sealed class TestMeterFactory : IMeterFactory
    {
        private readonly List<Meter> _meters = [];
        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options);
            _meters.Add(meter);
            return meter;
        }
        public void Dispose()
        {
            foreach (var m in _meters)
            {
                m.Dispose();
            }
        }
    }

    private sealed class CapturingEventListener(EventSource target) : EventListener
    {
        public List<EventWrittenEventArgs> Events { get; } = [];

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (!ReferenceEquals(eventData.EventSource, target))
            {
                return;
            }

            lock (Events)
            {
                Events.Add(eventData);
            }
        }
    }

    [Fact]
    public async Task LocalMetricsCollector_CapturesCountersGaugesAndHistogramBuckets_AccuratelyUnder1000HzLoad()
    {
        using var collector = new LocalMetricsCollector();
        using var factory = new TestMeterFactory();
        using var telemetry = new EtherBusTelemetry(factory);

        int mounted = 2;
        telemetry.RegisterGamepadSlotCountProvider(() => mounted);
        telemetry.RegisterHubGaugesProvider(() => (Bound: 3, Active: 1));

        // Simulate 1,000 UDP frames + rejections + rumble + hub attach/reclaim histograms
        for (int i = 0; i < 1000; i++)
        {
            telemetry.RecordGamepadPacket("accepted");
        }
        telemetry.RecordGamepadPacket("invalid_hmac");
        telemetry.RecordGamepadPacket("malformed");
        telemetry.RecordGamepadDeadman(1);
        telemetry.RecordGamepadRumble("sent");
        telemetry.RecordGamepadRumble("coalesced");
        telemetry.RecordHubAttach("ok", 1.5);
        telemetry.RecordHubAttach("policy_denied", 12.0);
        telemetry.RecordHubReclaim("available", 250.0);
        telemetry.RecordHubQuarantine("reclaim_timeout");
        telemetry.RecordHubNetlinkOverflow();
        telemetry.RecordHubPolicyEvaluation("denied_mass_storage");
        telemetry.RecordIpcRequest(IpcCommands.GetMetrics, "ok", 0.4);
        telemetry.RecordControlTlsRequest("inbound", "unauthorized");

        // Concurrent snapshot polling while recording must never throw or lose counts
        var snapshot = collector.CaptureSnapshot(otlpExportActive: false);
        Assert.False(snapshot.OtlpExportActive);
        Assert.False(snapshot.Truncated);

        var accepted = snapshot.Counters.Single(c => c.Name == "etherbus.gamepad.packets" && c.Tags["outcome"] == "accepted");
        Assert.Equal(1000, accepted.Value);

        var hmac = snapshot.Counters.Single(c => c.Name == "etherbus.gamepad.packets" && c.Tags["outcome"] == "invalid_hmac");
        Assert.Equal(1, hmac.Value);

        var mountedGauge = snapshot.Gauges.Single(g => g.Name == "etherbus.gamepad.slots_mounted");
        Assert.Equal(2.0, mountedGauge.Value);

        var boundGauge = snapshot.Gauges.Single(g => g.Name == "etherbus.hub.devices_bound");
        Assert.Equal(3.0, boundGauge.Value);

        var attachHist = snapshot.Histograms.Single(h => h.Name == "etherbus.hub.attach.duration" && h.Tags["outcome"] == "ok");
        Assert.Equal(1, attachHist.Count);
        Assert.Equal(1.5, attachHist.Min);
        Assert.Equal(1.5, attachHist.Max);
        Assert.Equal(TelemetryConstants.DefaultHistogramBucketsMs.Length + 1, attachHist.BucketCounts.Count);
        // 1.5 ms lands in bucket <= 2.0 ms (index 2: [0.5, 1.0, 2.0, ...])
        Assert.Equal(1, attachHist.BucketCounts[2]);

        // Verify concurrent histogram recording + JSON snapshot serialization never produces Infinity/NaN errors
        using var cts = new CancellationTokenSource();
        var writer = Task.Run(() =>
        {
            for (int i = 0; i < 2000; i++)
            {
                telemetry.RecordIpcRequest(IpcCommands.GetHealth, "ok", (i % 50) * 0.25);
            }
        });
        for (int i = 0; i < 100; i++)
        {
            var snap = collector.CaptureSnapshot(otlpExportActive: false);
            string json = JsonSerializer.Serialize(snap, IpcFraming.JsonOptions);
            Assert.NotEmpty(json);
        }
        await writer;
    }

    [Fact]
    public void EtherBusEventSource_PassesStrictSchemaValidation_AndEmitsDecodedPayloads()
    {
        var source = EtherBusEventSource.Log;
        Assert.Null(source.ConstructionException);

        using var listener = new CapturingEventListener(source);
        listener.EnableEvents(source, EventLevel.Verbose);

        source.ServiceLifecycle("started", "daemon");
        source.IpcCommandCompleted("req-42", IpcCommands.GetMetrics, true, 1.25);
        source.UsbIpHandoff("eb-0123456789abcdef", "ok", 3.5);
        source.GamepadDeadManTriggered(2);
        source.SecurityRejection("ipc", "IPC_ADMIN_REQUIRED");
        source.HubReclaimCompleted("eb-fedcba9876543210", "available", 42.0);

        Assert.Equal(6, listener.Events.Count);
        Assert.Contains(listener.Events, e => e.EventId == 1 && e.EventName == "ServiceLifecycle" && (string?)e.Payload?[0] == "started");
        Assert.Contains(listener.Events, e => e.EventId == 2 && e.EventName == "IpcCommandCompleted" && (string?)e.Payload?[1] == IpcCommands.GetMetrics);
        Assert.Contains(listener.Events, e => e.EventId == 3 && e.EventName == "UsbIpHandoff" && (string?)e.Payload?[1] == "ok");
        Assert.Contains(listener.Events, e => e.EventId == 4 && e.EventName == "GamepadDeadManTriggered" && (int?)e.Payload?[0] == 2);
        Assert.Contains(listener.Events, e => e.EventId == 5 && e.EventName == "SecurityRejection" && (string?)e.Payload?[0] == "ipc");
        Assert.Contains(listener.Events, e => e.EventId == 6 && e.EventName == "HubReclaimCompleted" && (string?)e.Payload?[1] == "available");
    }

    [Fact]
    public async Task NamedPipeIpcServer_GetMetrics_EmitsCorrelatedSpan_AndSanitizesUntrustedRequestId()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"etherbus-obs-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var recordedSpans = new List<Activity>();
            using var activityListener = new ActivityListener
            {
                ShouldListenTo = source => string.Equals(source.Name, TelemetryConstants.ActivitySourceName, StringComparison.Ordinal),
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    lock (recordedSpans)
                    {
                        recordedSpans.Add(activity);
                    }
                }
            };
            ActivitySource.AddActivityListener(activityListener);

            using var collector = new LocalMetricsCollector();
            using var factory = new TestMeterFactory();
            using var telemetry = new EtherBusTelemetry(factory);

            var stateStore = new ServiceStateStore(NullLogger<ServiceStateStore>.Instance, Path.Combine(tempDir, "state.json"));
            var backend = new UsbIpBackend(NullLogger<UsbIpBackend>.Instance, () => null, (_, _, _) => Task.FromResult(Result<string>.Fail("NO", "no")));
            var discovery = new LanHostDiscovery(NullLogger<LanHostDiscovery>.Instance);
            var health = new DriverHealthChecker();
            var gamepad = new GamepadSlotWorker(
                NullLogger<GamepadSlotWorker>.Instance,
                stateStore,
                new LinuxUinputBackend(NullLogger<LinuxUinputBackend>.Instance),
                telemetry: telemetry);

            var ipc = new NamedPipeIpcServer(
                NullLogger<NamedPipeIpcServer>.Instance,
                backend,
                stateStore,
                discovery,
                health,
                gamepad,
                telemetry: telemetry,
                metricsCollector: collector);

            // Send an injected RequestId containing CRLF and verify wire compatibility + sanitized span correlation_id
            string evilReqId = "req-1\r\nFAKE_ENTRY";
            var response = await ipc.DispatchAsync(new IpcRequest(evilReqId, IpcCommands.GetMetrics), CancellationToken.None);
            Assert.True(response.Ok);
            Assert.Equal(evilReqId, response.RequestId);

            var snap = JsonSerializer.Deserialize<LocalMetricsSnapshot>(response.PayloadJson!, IpcFraming.JsonOptions);
            Assert.NotNull(snap);
            Assert.False(snap.OtlpExportActive);

            // Unknown command is normalized to "unknown" tag instead of unbounded client string
            var badCmd = await ipc.DispatchAsync(new IpcRequest("valid-req-2", "ArbitraryClientCommand\nInjected"), CancellationToken.None);
            Assert.False(badCmd.Ok);

            // Real non-admin IPC_ADMIN_REQUIRED denial classifies strictly as auth_denied
            var nonAdminPeer = new IpcPeerIdentity(IsAdmin: false, Uid: 1000, Gid: 1000);
            var denied = await ipc.DispatchAsync(new IpcRequest("valid-req-3", IpcCommands.CreateHubPairingCode), nonAdminPeer, CancellationToken.None);
            Assert.False(denied.Ok);
            Assert.Equal("IPC_ADMIN_REQUIRED", denied.ErrorCode);

            var ipcSpans = recordedSpans.Where(a => a.OperationName == "etherbus.ipc.dispatch").ToList();
            Assert.Equal(3, ipcSpans.Count);

            var metricsSpan = ipcSpans[0];
            string? corrId = metricsSpan.GetTagItem("etherbus.correlation_id") as string;
            Assert.NotNull(corrId);
            Assert.StartsWith("eb-", corrId, StringComparison.Ordinal);
            Assert.DoesNotContain("\r", corrId, StringComparison.Ordinal);
            Assert.DoesNotContain("\n", corrId, StringComparison.Ordinal);
            Assert.Equal(IpcCommands.GetMetrics, metricsSpan.GetTagItem("etherbus.ipc.command"));
            Assert.Equal("ok", metricsSpan.GetTagItem("etherbus.outcome"));

            var badSpan = ipcSpans[1];
            Assert.Equal("valid-req-2", badSpan.GetTagItem("etherbus.correlation_id"));
            Assert.Equal(CorrelationIdPolicy.UnknownCommandTag, badSpan.GetTagItem("etherbus.ipc.command"));
            Assert.Equal("error", badSpan.GetTagItem("etherbus.outcome"));

            var deniedSpan = ipcSpans[2];
            Assert.Equal("auth_denied", deniedSpan.GetTagItem("etherbus.outcome"));

            // Verify unknown command and auth_denied metrics were recorded with accurate tags
            var afterSnap = collector.CaptureSnapshot(otlpExportActive: false);
            Assert.Contains(afterSnap.Counters, c =>
                c.Name == "etherbus.ipc.requests" &&
                c.Tags["command"] == CorrelationIdPolicy.UnknownCommandTag &&
                c.Tags["outcome"] == "error");
            Assert.Contains(afterSnap.Counters, c =>
                c.Name == "etherbus.ipc.requests" &&
                c.Tags["command"] == IpcCommands.CreateHubPairingCode &&
                c.Tags["outcome"] == "auth_denied");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
