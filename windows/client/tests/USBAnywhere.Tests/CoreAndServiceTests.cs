using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using EtherBus.Core;
using EtherBus.Service;
using Xunit;

namespace USBAnywhere.Tests;

public class CoreAndServiceTests
{
    [Fact]
    public void Result_MapAndBind_PropagateFailureWithoutThrowing()
    {
        var ok = Result<int>.Ok(21).Map(x => x * 2);
        Assert.True(ok.IsSuccess);
        Assert.Equal(42, ok.Value);

        var fail = Result<int>.Fail("E_TEST", "boom").Map(x => x * 2).Bind(x => Result<string>.Ok(x.ToString()));
        Assert.False(fail.IsSuccess);
        Assert.Equal("E_TEST", fail.ErrorCode);
        Assert.Equal("boom", fail.ErrorMessage);
    }

    [Theory]
    [InlineData("1-64", true)]
    [InlineData("2-1.3", true)]
    [InlineData("1-64; calc.exe", false)]
    [InlineData("", false)]
    public void ValidateBusId_EnforcesStrictFormat(string busId, bool expectedOk)
    {
        var res = DeviceLifecycleEngine.ValidateBusId(busId);
        Assert.Equal(expectedOk, res.IsSuccess);
    }

    [Theory]
    [InlineData("10.10.30.175", true)]
    [InlineData("shield-tv.local", true)]
    [InlineData("10.10.30.175 && whoami", false)]
    [InlineData("", false)]
    public void ValidateHostAddress_EnforcesStrictFormat(string host, bool expectedOk)
    {
        var res = DeviceLifecycleEngine.ValidateHostAddress(host);
        Assert.Equal(expectedOk, res.IsSuccess);
    }

    [Fact]
    public void ResolveFavoriteTarget_SurvivesAndroidBusIdIncrement_AndFailsClosedOnRecycledBusId()
    {
        var fav = new SavedFavorite("10.10.30.175", "1-47", "8BitDo Ultimate 2", "2dc8:310b", FavoriteAttachPolicy.OnlyDuringStream);

        // BusId bumped from 1-47 -> 1-65 after dongle sleep/wake, same HardwareId
        var bumpedList = new[]
        {
            new RemoteUsbDevice("10.10.30.175", "1-64", "Ultimate Wireless", "2dc8", "3109"),
            new RemoteUsbDevice("10.10.30.175", "1-65", "Ultimate 2", "2dc8", "310b")
        };
        var resolved = DeviceLifecycleEngine.ResolveFavoriteTarget(fav, bumpedList);
        Assert.True(resolved.IsSuccess);
        Assert.Equal("1-65", resolved.Value!.BusId);

        // BusId 1-47 recycled by a completely different device, original HardwareId offline -> must fail closed!
        var recycledList = new[]
        {
            new RemoteUsbDevice("10.10.30.175", "1-47", "Portable SSD T5", "04e8", "61f5")
        };
        var failClosed = DeviceLifecycleEngine.ResolveFavoriteTarget(fav, recycledList);
        Assert.False(failClosed.IsSuccess);
        Assert.Equal("FAVORITE_NOT_FOUND", failClosed.ErrorCode);
    }

    [Fact]
    public void Reconcile_HandlesStreamTransitionsAndPowerSuspend()
    {
        var favStream = new SavedFavorite("10.10.30.175", "1-65", "Ultimate 2", "2dc8:310b", FavoriteAttachPolicy.OnlyDuringStream);
        var favAlways = new SavedFavorite("10.10.30.175", "1-64", "Ultimate Wireless", "2dc8:3109", FavoriteAttachPolicy.Always);
        var favManual = new SavedFavorite("10.10.30.175", "1-66", "Manual Pad", "045e:028e", FavoriteAttachPolicy.Manual);
        var favs = new[] { favStream, favAlways, favManual };

        // Stream starts: attach both Always and OnlyDuringStream, ignore Manual
        var onStart = DeviceLifecycleEngine.Reconcile(Array.Empty<AttachedUsbDevice>(), favs, isStreamActive: true, isPowerSuspended: false);
        Assert.Empty(onStart.PortsToDetach);
        Assert.Equal(2, onStart.FavoritesToAttach.Count);

        // Stream stops: detach OnlyDuringStream port (1), keep Always port (0)
        var attached = new[]
        {
            new AttachedUsbDevice(0, "10.10.30.175", "1-64", "Ultimate Wireless", "2dc8:3109", DateTimeOffset.UtcNow),
            new AttachedUsbDevice(1, "10.10.30.175", "1-65", "Ultimate 2", "2dc8:310b", DateTimeOffset.UtcNow)
        };
        var onStop = DeviceLifecycleEngine.Reconcile(attached, favs, isStreamActive: false, isPowerSuspended: false);
        Assert.Equal(new[] { 1 }, onStop.PortsToDetach);
        Assert.Empty(onStop.FavoritesToAttach);

        // Power suspend: detach ALL active ports
        var onSuspend = DeviceLifecycleEngine.Reconcile(attached, favs, isStreamActive: true, isPowerSuspended: true);
        Assert.Equal(new[] { 0, 1 }, onSuspend.PortsToDetach);
        Assert.Empty(onSuspend.FavoritesToAttach);
    }

    [Fact]
    public async Task IpcFraming_RoundTripsAndRejectsOversizedHeader()
    {
        using var ms = new MemoryStream();
        var req = new IpcRequest("req-1", IpcCommands.GetHealth);
        await IpcFraming.WriteFrameAsync(ms, req, CancellationToken.None);

        ms.Position = 0;
        var decoded = await IpcFraming.ReadFrameAsync<IpcRequest>(ms, CancellationToken.None);
        Assert.True(decoded.IsSuccess);
        Assert.Equal("req-1", decoded.Value!.RequestId);
        Assert.Equal(IpcCommands.GetHealth, decoded.Value.Command);

        // Oversized frame header (> MaxFrameBytes) must be rejected without allocating
        using var badMs = new MemoryStream(BitConverter.GetBytes(IpcConstants.MaxFrameBytes + 1));
        var badRes = await IpcFraming.ReadFrameAsync<IpcRequest>(badMs, CancellationToken.None);
        Assert.False(badRes.IsSuccess);
        Assert.Equal("FRAME_BOUNDS", badRes.ErrorCode);
    }

    [Fact]
    public void PipeSecurityFactory_EnforcesLeastPrivilegeAcls()
    {
        var security = PipeSecurityFactory.BuildPipeSecurity();
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .OfType<PipeAccessRule>()
            .ToList();

        var interactiveSid = new SecurityIdentifier(WellKnownSidType.InteractiveSid, null);
        var networkSid = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);

        var interactiveRule = rules.Single(r => r.IdentityReference.Equals(interactiveSid) && r.AccessControlType == AccessControlType.Allow);
        Assert.True(interactiveRule.PipeAccessRights.HasFlag(PipeAccessRights.ReadData));
        Assert.True(interactiveRule.PipeAccessRights.HasFlag(PipeAccessRights.WriteData));
        Assert.True(interactiveRule.PipeAccessRights.HasFlag(PipeAccessRights.ReadAttributes));
        Assert.True(interactiveRule.PipeAccessRights.HasFlag(PipeAccessRights.WriteAttributes));
        Assert.False(interactiveRule.PipeAccessRights.HasFlag(PipeAccessRights.CreateNewInstance));

        var networkDeny = rules.Single(r => r.IdentityReference.Equals(networkSid) && r.AccessControlType == AccessControlType.Deny);
        Assert.Equal(PipeAccessRights.FullControl, networkDeny.PipeAccessRights);
    }

    [Fact]
    public void ParseAttachedPorts_ExtractsWindowsAndLinuxUsbIpPortOutput()
    {
        const string sample = """
            Imported USB devices
            ====================
            Port 00: <Port in Use> at Full Speed(12Mbps)
                   8BitDo : Ultimate 2 (2dc8:310b)
                   1-1 -> usbip://10.10.30.175:3240/1-65
                       -> remote bus/dev 001/065
            Port 01: <Port in Use> at Full Speed(12Mbps)
                   8BitDo : Ultimate Wireless Controller (2dc8:3109)
                   1-2 -> usbip://10.10.30.175:3240/1-64
                       -> remote bus/dev 001/064
            """;

        var parsed = DeviceLifecycleEngine.ParseAttachedPorts(sample, DateTimeOffset.UtcNow);
        Assert.Equal(2, parsed.Count);
        Assert.Equal(0, parsed[0].Port);
        Assert.Equal("10.10.30.175", parsed[0].ServerIp);
        Assert.Equal("1-65", parsed[0].BusId);
        Assert.Equal("2dc8:310b", parsed[0].HardwareId);
        Assert.Equal(1, parsed[1].Port);
        Assert.Equal("1-64", parsed[1].BusId);
    }

    [Fact]
    public void ServiceStateStore_PersistsAndReloadsAtomically()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"etherbus-state-test-{Guid.NewGuid():N}", "state.json");
        try
        {
            var store = new ServiceStateStore(Microsoft.Extensions.Logging.Abstractions.NullLogger<ServiceStateStore>.Instance, tempPath);
            Assert.Empty(store.Load().Favorites);

            var fav = new SavedFavorite("10.10.30.175", "1-65", "Ultimate 2", "2dc8:310b", FavoriteAttachPolicy.OnlyDuringStream);
            var cfg = new ServiceConfig(AutoScanOnStart: false, AutoConnectFavorites: true, SunshineHandoff: true, AutoDetachOnSleep: true, DefaultHostIp: "10.10.30.175", SunshinePort: 47990);
            var saveRes = store.Save(new PersistedServiceState([fav], cfg));
            Assert.True(saveRes.IsSuccess);

            var reloaded = store.Load();
            Assert.Single(reloaded.Favorites);
            Assert.Equal("2dc8:310b", reloaded.Favorites[0].HardwareId);
            Assert.NotNull(reloaded.Config);
            Assert.False(reloaded.Config!.AutoScanOnStart);
            Assert.Equal(47990, reloaded.Config.SunshinePort);
            Assert.False(File.Exists(tempPath + ".tmp"));
        }
        finally
        {
            var dir = Path.GetDirectoryName(tempPath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }
}
