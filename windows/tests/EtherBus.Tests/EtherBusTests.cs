using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using EtherBus.Core;
using EtherBus.Service;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EtherBus.Tests;

public class EtherBusTests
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
        Assert.Equal(expectedOk, DeviceLifecycleEngine.ValidateBusId(busId).IsSuccess);
    }

    [Theory]
    [InlineData("10.10.30.175", true)]
    [InlineData("shield-tv.local", true)]
    [InlineData("10.10.30.175 && whoami", false)]
    [InlineData("", false)]
    public void ValidateHostAddress_EnforcesStrictFormat(string host, bool expectedOk)
    {
        Assert.Equal(expectedOk, DeviceLifecycleEngine.ValidateHostAddress(host).IsSuccess);
    }

    [Fact]
    public void ResolveFavoriteTarget_SurvivesAndroidBusIdIncrement_AndFailsClosedOnRecycledBusId()
    {
        var fav = new SavedFavorite("10.10.30.175", "1-47", "8BitDo Ultimate 2", "2dc8:310b", FavoriteAttachPolicy.OnlyDuringStream);

        var bumpedList = new[]
        {
            new RemoteUsbDevice("10.10.30.175", "1-64", "Ultimate Wireless", "2dc8", "3109"),
            new RemoteUsbDevice("10.10.30.175", "1-65", "Ultimate 2", "2dc8", "310b")
        };
        var resolved = DeviceLifecycleEngine.ResolveFavoriteTarget(fav, bumpedList);
        Assert.True(resolved.IsSuccess);
        Assert.Equal("1-65", resolved.Value!.BusId);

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

        var onStart = DeviceLifecycleEngine.Reconcile(Array.Empty<AttachedUsbDevice>(), favs, isStreamActive: true, isPowerSuspended: false);
        Assert.Empty(onStart.PortsToDetach);
        Assert.Equal(2, onStart.FavoritesToAttach.Count);

        var attached = new[]
        {
            new AttachedUsbDevice(0, "10.10.30.175", "1-64", "Ultimate Wireless", "2dc8:3109", DateTimeOffset.UtcNow),
            new AttachedUsbDevice(1, "10.10.30.175", "1-65", "Ultimate 2", "2dc8:310b", DateTimeOffset.UtcNow)
        };
        var onStop = DeviceLifecycleEngine.Reconcile(attached, favs, isStreamActive: false, isPowerSuspended: false);
        Assert.Equal(new[] { 1 }, onStop.PortsToDetach);
        Assert.Empty(onStop.FavoritesToAttach);

        var onSuspend = DeviceLifecycleEngine.Reconcile(attached, favs, isStreamActive: true, isPowerSuspended: true);
        Assert.Equal(new[] { 0, 1 }, onSuspend.PortsToDetach);
        Assert.Empty(onSuspend.FavoritesToAttach);
    }

    [Fact]
    public void StreamDetection_DistinguishesActiveStreamFromIdleDaemon()
    {
        // Idle Sunshine service (no UDP media ports bound) -> not streaming
        Assert.Null(StreamDetection.DetectActiveStreamingProvider(["sunshine"], Array.Empty<int>(), 47989));

        // Active Sunshine session (UDP 47998 bound) -> streaming
        Assert.Equal("sunshine", StreamDetection.DetectActiveStreamingProvider(["sunshine"], [47998], 47989));

        // Custom base port (48010 -> 48019..48021)
        Assert.Equal("apollo", StreamDetection.DetectActiveStreamingProvider(["apollo"], [48019], 48010));
    }

    [Fact]
    public void UsbIdsCatalog_ParsesAndResolvesVendorAndProductNames()
    {
        const string sample = """
            # Comment line
            2dc8  8BitDo
            	310b  Ultimate 2 Wireless Controller
            046d  Logitech, Inc.
            	c52b  Unifying Receiver
            C 00  (Defined at Interface level)
            """;

        using var reader = new StringReader(sample);
        var catalog = UsbIdsCatalog.Parse(reader);
        Assert.Equal(2, catalog.VendorCount);
        Assert.Equal(2, catalog.ProductCount);
        Assert.Equal("8BitDo Ultimate 2 Wireless Controller", catalog.LookupDisplayName("2dc8", "310b"));
        Assert.Equal("Logitech, Inc. Unifying Receiver", catalog.LookupDisplayName("046d", "c52b"));
    }

    [Fact]
    public void DeviceQuirks_DetectsLogitechAndValidatesSerials()
    {
        Assert.True(DeviceQuirks.IsLogitechWirelessReceiver("046d:c52b"));
        Assert.False(DeviceQuirks.IsLogitechWirelessReceiver("2dc8:310b"));

        Assert.True(DeviceQuirks.ValidateCustomSerial("8BITDO-01").IsSuccess);
        Assert.False(DeviceQuirks.ValidateCustomSerial("").IsSuccess);
        Assert.False(DeviceQuirks.ValidateCustomSerial("1234567890123456").IsSuccess);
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
            """;

        var parsed = DeviceLifecycleEngine.ParseAttachedPorts(sample, DateTimeOffset.UtcNow);
        Assert.Single(parsed);
        Assert.Equal(0, parsed[0].Port);
        Assert.Equal("10.10.30.175", parsed[0].ServerIp);
        Assert.Equal("1-65", parsed[0].BusId);
        Assert.Equal("2dc8:310b", parsed[0].HardwareId);
    }

    [Fact]
    public async Task IpcFraming_RoundTripsAndRejectsOversizedHeader()
    {
        using var ms = new MemoryStream();
        await IpcFraming.WriteFrameAsync(ms, new IpcRequest("req-1", IpcCommands.GetHealth), CancellationToken.None);

        ms.Position = 0;
        var decoded = await IpcFraming.ReadFrameAsync<IpcRequest>(ms, CancellationToken.None);
        Assert.True(decoded.IsSuccess);
        Assert.Equal("req-1", decoded.Value!.RequestId);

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
        Assert.False(interactiveRule.PipeAccessRights.HasFlag(PipeAccessRights.CreateNewInstance));

        var networkDeny = rules.Single(r => r.IdentityReference.Equals(networkSid) && r.AccessControlType == AccessControlType.Deny);
        Assert.Equal(PipeAccessRights.FullControl, networkDeny.PipeAccessRights);
    }

    [Fact]
    public void ServiceStateStore_PersistsFavoritesAndConfigAtomically()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"etherbus-state-test-{Guid.NewGuid():N}", "state.json");
        try
        {
            var store = new ServiceStateStore(NullLogger<ServiceStateStore>.Instance, tempPath);
            var fav = new SavedFavorite("10.10.30.175", "1-65", "Ultimate 2", "2dc8:310b", FavoriteAttachPolicy.OnlyDuringStream);
            var cfg = new ServiceConfig(AutoScanOnStart: false, AutoConnectFavorites: true, SunshineHandoff: true, AutoDetachOnSleep: true, DefaultHostIp: "10.10.30.175", SunshinePort: 47990);

            Assert.True(store.Save(new PersistedServiceState([fav], cfg)).IsSuccess);
            var reloaded = store.Load();
            Assert.Single(reloaded.Favorites);
            Assert.NotNull(reloaded.Config);
            Assert.Equal(47990, reloaded.Config!.SunshinePort);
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
