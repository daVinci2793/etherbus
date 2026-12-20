using EtherBus.Core;
using Xunit;

namespace EtherBus.Tests;

public sealed class HubKernelStateEngineTests
{
    [Fact]
    public void ReconcileStartup_HandlesAvailableOrphanedUsedAndKernelError()
    {
        var avail = HubKernelStateEngine.ReconcileStartup("1-1.3", LinuxUsbIpKernelStatus.Available, 1000);
        Assert.Equal(KernelDeviceStatus.Available, avail.Status);
        Assert.Null(avail.ActiveRemoteIp);

        var orphan = HubKernelStateEngine.ReconcileStartup("1-1.3", LinuxUsbIpKernelStatus.Used, 1000);
        Assert.Equal(KernelDeviceStatus.Reclaiming, orphan.Status);
        Assert.Equal("orphaned-kernel-session", orphan.ActiveRemoteIp);

        var err = HubKernelStateEngine.ReconcileStartup("1-1.3", LinuxUsbIpKernelStatus.Error, 1000);
        Assert.Equal(KernelDeviceStatus.Error, err.Status);
        Assert.NotNull(err.LastError);
    }

    [Fact]
    public void Attach_RejectsNonAvailableDeviceAndTransitionsCleanlyWhenAvailable()
    {
        var available = new KernelExportState("1-1.3", KernelDeviceStatus.Available, null, 1000);

        var attaching = HubKernelStateEngine.BeginAttach(available, "10.100.0.5", 1100);
        Assert.True(attaching.IsSuccess);
        Assert.Equal(KernelDeviceStatus.Attaching, attaching.Value!.Status);
        Assert.Equal("10.100.0.5", attaching.Value.ActiveRemoteIp);

        var concurrentReject = HubKernelStateEngine.BeginAttach(attaching.Value, "10.100.0.6", 1150);
        Assert.False(concurrentReject.IsSuccess);
        Assert.Equal("DEVICE_NOT_AVAILABLE", concurrentReject.ErrorCode);

        var active = HubKernelStateEngine.CompleteAttach(attaching.Value, 1200);
        Assert.True(active.IsSuccess);
        Assert.Equal(KernelDeviceStatus.Active, active.Value!.Status);
    }

    [Fact]
    public void ReconcileKernelStatus_WaitsForKernelAvailableAndQuarantinesOnMonotonicTimeout()
    {
        var active = new KernelExportState("1-1.3", KernelDeviceStatus.Active, "10.100.0.5", 1000);
        var reclaiming = HubKernelStateEngine.BeginReclaim(active, nowMonotonicMs: 5000);

        // Still Used before timeout -> remains Reclaiming (cannot grant next attach)
        var stillUsed = HubKernelStateEngine.ReconcileKernelStatus(
            reclaiming, LinuxUsbIpKernelStatus.Used, nowMonotonicMs: 19_000, reclaimTimeoutSeconds: 15);
        Assert.Equal(KernelDeviceStatus.Reclaiming, stillUsed.Status);
        Assert.False(HubKernelStateEngine.BeginAttach(stillUsed, "10.100.0.9", 19_100).IsSuccess);

        // Timeout exceeded while still Used -> Error quarantine
        var timedOut = HubKernelStateEngine.ReconcileKernelStatus(
            reclaiming, LinuxUsbIpKernelStatus.Used, nowMonotonicMs: 20_000, reclaimTimeoutSeconds: 15);
        Assert.Equal(KernelDeviceStatus.Error, timedOut.Status);

        // Kernel finishes reset and reports Available -> cleanly Available
        var recovered = HubKernelStateEngine.ReconcileKernelStatus(
            reclaiming, LinuxUsbIpKernelStatus.Available, nowMonotonicMs: 8000, reclaimTimeoutSeconds: 15);
        Assert.Equal(KernelDeviceStatus.Available, recovered.Status);
        Assert.Null(recovered.ActiveRemoteIp);
    }

    [Fact]
    public void PlanMatchBusIdCleanup_RemovesUnallowedOwnedEntriesWhilePreservingExternalEntries()
    {
        string[] kernelMatches = ["1-1.2", "1-1.3", "2-4"];
        var owned = new HashSet<string>(StringComparer.Ordinal) { "1-1.2", "1-1.3" };
        var allowedNow = new HashSet<string>(StringComparer.Ordinal) { "1-1.3" };

        var plan = HubKernelStateEngine.PlanMatchBusIdCleanup(kernelMatches, owned, allowedNow);

        Assert.Equal(["1-1.2"], plan.BusIdsToRemove);
        Assert.Equal(["2-4"], plan.ExternalBusIdsPreserved);
    }

    [Fact]
    public void CanBindAnotherDevice_EnforcesMainlineKernelMaxBusId16()
    {
        string[] sixteen = [.. Enumerable.Range(1, 16).Select(i => $"1-{i}")];
        string[] fifteen = [.. Enumerable.Range(1, 15).Select(i => $"1-{i}")];

        Assert.False(HubKernelStateEngine.CanBindAnotherDevice(sixteen, maxBoundDevices: 16));
        Assert.True(HubKernelStateEngine.CanBindAnotherDevice(fifteen, maxBoundDevices: 16));
    }

    [Fact]
    public void ClassifyCapacity_SeparatesExternalInUseAndRetainedEntries()
    {
        string[] table = [.. Enumerable.Range(1, 4).Select(i => $"1-{i}"), "2-1", "3-1"];
        var owned = new HashSet<string> { "1-1", "1-2", "1-3", "1-4" };
        var present = new HashSet<string> { "1-1", "1-2" };

        var report = HubKernelStateEngine.ClassifyCapacity(table, owned, present, maxBoundDevices: 16);

        Assert.True(report.IsKnown);
        Assert.Equal(["2-1", "3-1"], report.External);
        Assert.Equal(["1-1", "1-2"], report.EtherBusInUse);
        Assert.Equal(["1-3", "1-4"], report.EtherBusRetained);
        Assert.Equal(10, report.Free);
        Assert.False(report.IsExhausted);
    }

    [Fact]
    public void ClassifyCapacity_ExhaustedByRetainedEntriesNamesTheModuleReload()
    {
        string[] table = [.. Enumerable.Range(1, 16).Select(i => $"1-{i}")];
        var owned = table.ToHashSet(StringComparer.Ordinal);

        var report = HubKernelStateEngine.ClassifyCapacity(table, owned, new HashSet<string>(), maxBoundDevices: 16);

        Assert.True(report.IsExhausted);
        Assert.Equal(16, report.EtherBusRetained.Count);
        Assert.Contains("modprobe -r usbip-host", report.Describe());
        var recovered = HubKernelStateEngine.ClassifyCapacity([], owned, new HashSet<string>(), maxBoundDevices: 16);
        Assert.False(recovered.IsExhausted);
        Assert.NotEqual(report.Signature, recovered.Signature);
    }

    [Fact]
    public void ClassifyCapacity_UnreadableTableIsUnknownNotExhausted()
    {
        var report = HubKernelStateEngine.ClassifyCapacity(null, new HashSet<string>(), new HashSet<string>(), maxBoundDevices: 16);

        Assert.False(report.IsKnown);
        Assert.False(report.IsExhausted);
        Assert.Contains("unknown", report.Describe());
    }

    [Fact]
    public void ClassifyCapacity_ExternalOnlyExhaustionReportsOtherSoftware()
    {
        string[] table = [.. Enumerable.Range(1, 16).Select(i => $"9-{i}")];

        var report = HubKernelStateEngine.ClassifyCapacity(table, new HashSet<string>(), new HashSet<string>(), maxBoundDevices: 16);

        Assert.True(report.IsExhausted);
        Assert.Equal(16, report.External.Count);
        Assert.Contains("other software", report.Describe());
    }

    [Fact]
    public void PairingCode_EnforcesSingleUseMonotonicExpiryAndFiveAttemptLockout()
    {
        var created = HubPairingCodeEngine.CreateFromCode("482913", nowMonotonicMs: 10_000, ttlSeconds: 120);
        Assert.True(created.IsSuccess);

        // 4 bad guesses increment FailedAttempts, 5th locks out and invalidates code
        HubPairingCode? code = created.Value;
        for (int i = 1; i <= 4; i++)
        {
            var bad = HubPairingCodeEngine.VerifyAttempt(code, "000000", nowMonotonicMs: 10_000 + i * 1000);
            Assert.Equal(PairingVerificationOutcome.InvalidCode, bad.Outcome);
            Assert.NotNull(bad.UpdatedCode);
            Assert.Equal(i, bad.UpdatedCode.FailedAttempts);
            code = bad.UpdatedCode;
        }

        var fifthBad = HubPairingCodeEngine.VerifyAttempt(code, "000000", nowMonotonicMs: 15_000);
        Assert.Equal(PairingVerificationOutcome.LockedOut, fifthBad.Outcome);
        Assert.Null(fifthBad.UpdatedCode);

        // Fresh code succeeds once and is consumed immediately
        var fresh = HubPairingCodeEngine.CreateFromCode("123456", nowMonotonicMs: 20_000, ttlSeconds: 60).Value;
        var ok = HubPairingCodeEngine.VerifyAttempt(fresh, "123456", nowMonotonicMs: 50_000);
        Assert.Equal(PairingVerificationOutcome.Valid, ok.Outcome);
        Assert.Null(ok.UpdatedCode);

        // Expired code fails even with correct digits
        var expired = HubPairingCodeEngine.VerifyAttempt(fresh, "123456", nowMonotonicMs: 80_000);
        Assert.Equal(PairingVerificationOutcome.Expired, expired.Outcome);
    }
}
