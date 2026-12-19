using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using EtherBus.Core;
using EtherBus.Service;
using EtherBus.Service.Gamepads;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EtherBus.Tests;

public sealed class RemoteControlTests
{
    [Fact]
    public async Task PairingRequiresConfirmedPin_ProtectsCredentials_AndReportsRevocation()
    {
        await using var host = new TlsHost();
        var inspected = await host.Client.InspectAsync("127.0.0.1", CancellationToken.None);
        Assert.True(inspected.IsSuccess, $"{inspected.ErrorCode}; TLS test handshake: {host.HandshakeFailure}");
        Assert.Equal(host.Fingerprint, inspected.Value!.Fingerprint);
        Assert.Equal(0, host.RequestCount);
        var unpaired = await host.Client.SendAsync("127.0.0.1", _ => "SET_POLICY 1234:abcd always", CancellationToken.None);
        Assert.Equal("NOT_PAIRED", unpaired.ErrorCode);
        Assert.Equal(0, host.RequestCount);
        var wrongPin = await host.Client.PairAsync(new("127.0.0.1", new string('0', 64), "123456"), CancellationToken.None);
        Assert.Equal("HOST_IDENTITY_CHANGED", wrongPin.ErrorCode);
        Assert.Equal(0, host.RequestCount);

        Assert.True((await host.Pair()).IsSuccess);
        string publicState = JsonSerializer.Serialize(host.Store.List().Value, IpcFraming.JsonOptions);
        Assert.False(publicState.Contains(host.Token, StringComparison.Ordinal));
        Assert.False(host.State.Load().Value!.ToString().Contains(host.Token, StringComparison.Ordinal));
        Assert.True((await host.Client.SendAsync("127.0.0.1", _ => "SET_POLICY 1234:abcd always", CancellationToken.None)).IsSuccess);
        host.Revoked = true;
        Assert.Equal("UNAUTHORIZED", (await host.Client.SendAsync("127.0.0.1", _ => "SET_POLICY 1234:abcd always", CancellationToken.None)).ErrorCode);
        Assert.True((await host.Client.ForgetAsync(new("127.0.0.1"), CancellationToken.None)).IsSuccess);
        Assert.Empty(host.Store.List().Value!);
    }

    [Fact]
    public async Task ChangedIdentityAndCorruptPrivateStateFailBeforeSendingCredentials()
    {
        await using var host = new TlsHost();
        Assert.True(host.Store.Save(new(new string('a', 64), Guid.NewGuid().ToString(), host.Token, [], DateTimeOffset.UtcNow), "127.0.0.1").IsSuccess);
        var changed = await host.Client.SendAsync("127.0.0.1", _ => "UNPAIR", CancellationToken.None);
        Assert.Equal("HOST_IDENTITY_CHANGED", changed.ErrorCode);
        Assert.Equal(0, host.RequestCount);
        string path = Path.Combine(Path.GetDirectoryName(host.State.StatePath)!, "controllers.json");
        await File.WriteAllTextAsync(path, "{");
        var corrupt = await host.Client.SendAsync("127.0.0.1", _ => "UNPAIR", CancellationToken.None);
        Assert.Equal("PAIRING_STORE_ERROR", corrupt.ErrorCode);
        Assert.Equal(0, host.RequestCount);
        Assert.False(host.Store.Forget("127.0.0.1").IsSuccess);
        Assert.Equal("{", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task GamepadKeysAreProvisionedOverTls_AndRotateOnReconfigurationAndRestart()
    {
        await using var host = new TlsHost();
        Assert.True((await host.Pair()).IsSuccess);
        var slots = new[] { new GamepadSlotConfig(1, "Player 1", BoundHostIp: "127.0.0.1", BoundHardwareId: "045e:028e") };
        byte[] masterBefore = GamepadSlotWorker.LoadOrCreateSharedKey(host.State.StatePath);
        await using (var backend = new NullVirtualGamepadBackend())
        using (var worker = new GamepadSlotWorker(NullLogger<GamepadSlotWorker>.Instance, host.State, backend, host.Client))
        {
            Assert.True((await worker.ConfigureSlotsAsync(slots, CancellationToken.None)).IsSuccess);
            byte[] firstKey = host.ProvisionedKeys.Last();
            var replay = GamepadUdpCodec.EncodeInputFrame(new(GamepadUdpMessageType.State, 1, 7, 1, GamepadInputState.Neutral), firstKey);
            Assert.True(worker.DecodeAuthenticatedFrame(replay.Value).IsSuccess);
            Assert.True((await worker.ConfigureSlotsAsync(slots, CancellationToken.None)).IsSuccess);
            Assert.False(worker.DecodeAuthenticatedFrame(replay.Value).IsSuccess);
        }
        await using (var backend = new NullVirtualGamepadBackend())
        using (var worker = new GamepadSlotWorker(NullLogger<GamepadSlotWorker>.Instance, host.State, backend, host.Client))
        {
            Assert.True((await worker.ConfigureSlotsAsync(slots, CancellationToken.None)).IsSuccess);
        }

        byte[][] keys = [.. host.ProvisionedKeys];
        Assert.Equal(3, keys.Length);
        var frame = GamepadUdpCodec.EncodeInputFrame(new(GamepadUdpMessageType.State, 1, 7, 1, GamepadInputState.Neutral), keys[0]);
        Assert.True(GamepadUdpCodec.DecodeInputFrame(frame.Value, keys[0]).IsSuccess);
        Assert.False(GamepadUdpCodec.DecodeInputFrame(frame.Value, keys[1]).IsSuccess);
        Assert.False(GamepadUdpCodec.DecodeInputFrame(frame.Value, keys[2]).IsSuccess);
        Assert.True(masterBefore.SequenceEqual(GamepadSlotWorker.LoadOrCreateSharedKey(host.State.StatePath)));
    }

    [Fact]
    public async Task GamepadLeaseExpiresMonotonically_AndRevocationDropsItsKey()
    {
        await using var host = new TlsHost();
        Assert.True((await host.Pair()).IsSuccess);
        var clock = new ManualClock();
        await using var backend = new NullVirtualGamepadBackend();
        using var worker = new GamepadSlotWorker(NullLogger<GamepadSlotWorker>.Instance, host.State, backend, host.Client, clock);
        Assert.True((await worker.ConfigureSlotsAsync(
            [new(1, "Player", BoundHostIp: "127.0.0.1", BoundHardwareId: "045e:028e")], CancellationToken.None)).IsSuccess);
        byte[] key = host.ProvisionedKeys.Last();
        byte[] packet = GamepadUdpCodec.EncodeInputFrame(new(GamepadUdpMessageType.State, 1, 9, 1, GamepadInputState.Neutral), key).Value!;
        Assert.True(worker.DecodeAuthenticatedFrame(packet).IsSuccess);
        clock.Timestamp = 35_001;
        Assert.Equal("LEASE_REQUIRED", worker.DecodeAuthenticatedFrame(packet).ErrorCode);
        host.Revoked = true;
        await worker.RefreshControlAuthorizationAsync(CancellationToken.None);
        Assert.Equal("UNAUTHORIZED", worker.GetSlotsResponse().Hosts!.Single().ErrorCode);
        Assert.False(worker.DecodeAuthenticatedFrame(packet).IsSuccess);
        Assert.Equal(GamepadInputState.Neutral, backend.LastStates[1]);
    }

    [Fact]
    public async Task PairingRecognizesAliases_AndPreservesThemWhenRepaired()
    {
        await using var host = new TlsHost();
        Assert.True((await host.Pair()).IsSuccess);
        Assert.True((await host.Client.SendAsync("localhost", _ => "SET_POLICY 1234:abcd always", CancellationToken.None)).IsSuccess);
        Assert.True((await host.Pair()).IsSuccess);
        Assert.Equal(2, host.Store.List().Value!.Single().Hosts.Count);
    }

    [Fact]
    public async Task OneHostsKeyCannotAuthenticateAnotherHostsSlot()
    {
        await using var first = new TlsHost();
        await using var second = new TlsHost(IPAddress.Parse("127.0.0.2"), first.Client.Port, first.Store);
        Assert.True((await first.Pair()).IsSuccess);
        Assert.True((await second.Pair()).IsSuccess);
        await using var backend = new NullVirtualGamepadBackend();
        using var worker = new GamepadSlotWorker(NullLogger<GamepadSlotWorker>.Instance, first.State, backend, first.Client);
        var configured = await worker.ConfigureSlotsAsync([
            new(1, "First", BoundHostIp: "127.0.0.1", BoundHardwareId: "045e:028e"),
            new(2, "Second", BoundHostIp: "127.0.0.2", BoundHardwareId: "045e:028e")
        ], CancellationToken.None);
        Assert.True(configured.IsSuccess);
        Assert.All(configured.Value!.Hosts!, h => Assert.Null(h.ErrorCode));
        byte[] key = first.ProvisionedKeys.Last();
        byte[] own = GamepadUdpCodec.EncodeInputFrame(new(GamepadUdpMessageType.State, 1, 4, 1, GamepadInputState.Neutral), key).Value!;
        byte[] other = GamepadUdpCodec.EncodeInputFrame(new(GamepadUdpMessageType.State, 2, 4, 1, GamepadInputState.Neutral), key).Value!;
        Assert.True(worker.DecodeAuthenticatedFrame(own).IsSuccess);
        Assert.Equal("AUTH_FAILED", worker.DecodeAuthenticatedFrame(other).ErrorCode);
    }

    [Fact]
    public async Task TryAddHostAlias_DoesNotResurrectForgottenCredential_OrOverwriteRotatedToken()
    {
        await using var host = new TlsHost();
        string originalToken = new string('a', 32);
        string rotatedToken = new string('b', 32);
        string clientId = Guid.NewGuid().ToString();

        // Save initial credential, then forget it; late alias write must no-op without resurrection.
        Assert.True(host.Store.Save(new(host.Fingerprint, clientId, originalToken, [], DateTimeOffset.UtcNow), "127.0.0.1").IsSuccess);
        Assert.True(host.Store.Forget("127.0.0.1").IsSuccess);
        var afterForget = host.Store.TryAddHostAlias(host.Fingerprint, originalToken, "localhost");
        Assert.True(afterForget.IsSuccess);
        Assert.Null(afterForget.Value);
        Assert.Empty(host.Store.List().Value!);

        // Save initial credential, rotate token via Save, then run late alias write with old token.
        Assert.True(host.Store.Save(new(host.Fingerprint, clientId, originalToken, [], DateTimeOffset.UtcNow), "127.0.0.1").IsSuccess);
        Assert.True(host.Store.Save(new(host.Fingerprint, clientId, rotatedToken, [], DateTimeOffset.UtcNow), "127.0.0.1").IsSuccess);
        var staleAlias = host.Store.TryAddHostAlias(host.Fingerprint, originalToken, "localhost");
        Assert.True(staleAlias.IsSuccess);
        Assert.Null(staleAlias.Value);

        var current = host.Store.Find("127.0.0.1", host.Fingerprint);
        Assert.True(current.IsSuccess);
        Assert.Equal(rotatedToken, current.Value!.Token);
        Assert.Equal(["127.0.0.1"], current.Value.Hosts);

        // Matching current token appends alias atomically.
        var freshAlias = host.Store.TryAddHostAlias(host.Fingerprint, rotatedToken, "localhost");
        Assert.True(freshAlias.IsSuccess);
        Assert.NotNull(freshAlias.Value);
        Assert.Equal(2, freshAlias.Value!.Hosts.Count);
        Assert.Equal(rotatedToken, host.Store.Find("localhost", host.Fingerprint).Value!.Token);
    }

    [Fact]
    public async Task HostAliasesSharingPairedFingerprint_ProduceOneCombinedLeaseAndRuntimeKey()
    {
        await using var host = new TlsHost();
        var paired = await host.Pair();
        Assert.True(paired.IsSuccess, $"{paired.ErrorCode}: {paired.ErrorMessage}; TLS={host.HandshakeFailure}");
        var aliased = await host.Client.SendAsync("localhost", _ => "SET_POLICY 1234:abcd always", CancellationToken.None);
        Assert.True(aliased.IsSuccess, $"{aliased.ErrorCode}: {aliased.ErrorMessage}; TLS={host.HandshakeFailure}");
        Assert.Equal(2, host.Store.List().Value!.Single().Hosts.Count);

        await using var backend = new NullVirtualGamepadBackend();
        using var worker = new GamepadSlotWorker(NullLogger<GamepadSlotWorker>.Instance, host.State, backend, host.Client);

        var configured = await worker.ConfigureSlotsAsync([
            new GamepadSlotConfig(1, "Player 1", BoundHostIp: "127.0.0.1", BoundHardwareId: "045e:028e"),
            new GamepadSlotConfig(2, "Player 2", BoundHostIp: "localhost", BoundHardwareId: "2dc8:310b")
        ], CancellationToken.None);

        Assert.True(configured.IsSuccess);
        Assert.Single(host.ProvisionedKeys);
        Assert.Single(host.ProvisionedBindings);
        Assert.Equal([1, 2], host.ProvisionedBindings.Single());

        byte[] sharedKey = host.ProvisionedKeys.Single();
        byte[] frame1 = GamepadUdpCodec.EncodeInputFrame(new(GamepadUdpMessageType.State, 1, 11, 1, GamepadInputState.Neutral), sharedKey).Value!;
        byte[] frame2 = GamepadUdpCodec.EncodeInputFrame(new(GamepadUdpMessageType.State, 2, 12, 1, GamepadInputState.Neutral), sharedKey).Value!;
        Assert.True(worker.DecodeAuthenticatedFrame(frame1).IsSuccess);
        Assert.True(worker.DecodeAuthenticatedFrame(frame2).IsSuccess);

        // Removing all slots sends exactly one empty clearing lease for the paired identity.
        var cleared = await worker.ConfigureSlotsAsync([], CancellationToken.None);
        Assert.True(cleared.IsSuccess);
        Assert.Equal(2, host.ProvisionedBindings.Count);
        Assert.Empty(host.ProvisionedBindings.Last());
    }

    [Fact]
    public async Task UnauthorizedResponseOverPinnedTls_AutomaticallyForgetsMatchingCredentialAndPreservesRotatedToken()
    {
        await using var host = new TlsHost();
        Assert.True((await host.Pair()).IsSuccess);
        Assert.Single(host.Store.List().Value!);

        host.Revoked = true;
        var rejected = await host.Client.SendAsync("127.0.0.1", _ => "LIST", CancellationToken.None);
        Assert.False(rejected.IsSuccess);
        Assert.Equal("UNAUTHORIZED", rejected.ErrorCode);
        Assert.Empty(host.Store.List().Value!);

        // Re-pair with a fresh token and verify ForgetIfTokenMatches ignores a stale token.
        host.Revoked = false;
        Assert.True((await host.Pair()).IsSuccess);
        var staleForget = host.Store.ForgetIfTokenMatches(host.Fingerprint, new string('0', 32));
        Assert.True(staleForget.IsSuccess);
        Assert.False(staleForget.Value);
        Assert.Single(host.Store.List().Value!);

        // VerifyPairedHostsAsync clears a host when the peer reports UNAUTHORIZED, even with 0 gamepad slots.
        var stillValid = await host.Client.VerifyPairedHostsAsync(CancellationToken.None);
        Assert.True(stillValid.IsSuccess);
        Assert.Single(stillValid.Value!);

        host.Revoked = true;
        var afterRevoke = await host.Client.VerifyPairedHostsAsync(CancellationToken.None);
        Assert.True(afterRevoke.IsSuccess);
        Assert.Empty(afterRevoke.Value!);
    }

    [Fact]
    public void HostNicknamePolicy_AndSnapshotStore_ValidatePreserveAndCompareStructurally()
    {
        string fp = new('a', 64);
        Assert.True(HostNicknamePolicy.ValidateAndNormalize("  Living Room Pi  ").IsSuccess);
        Assert.Equal("Living Room Pi", HostNicknamePolicy.ValidateAndNormalize("  Living Room Pi  ").Value);
        Assert.Null(HostNicknamePolicy.ValidateAndNormalize("   ").Value);
        Assert.False(HostNicknamePolicy.ValidateAndNormalize(new string('x', HostNicknamePolicy.MaxLength + 1)).IsSuccess);
        Assert.False(HostNicknamePolicy.ValidateAndNormalize("bad\nname").IsSuccess);

        var cfg1 = new ServiceConfig(HostNicknames: new Dictionary<string, string> { [fp] = "Living Room Pi" });
        var cfg2 = new ServiceConfig(HostNicknames: new Dictionary<string, string> { [fp.ToUpperInvariant()] = "Living Room Pi" });
        var cfg3 = new ServiceConfig(HostNicknames: new Dictionary<string, string> { [fp] = "Office Hub" });
        Assert.True(SnapshotContent.SettingsEqual(cfg1, cfg2));
        Assert.False(SnapshotContent.SettingsEqual(cfg1, cfg3));

        var dir = Directory.CreateTempSubdirectory("etherbus-nick-");
        try
        {
            var stateStore = new ServiceStateStore(NullLogger<ServiceStateStore>.Instance, Path.Combine(dir.FullName, "state.json"));
            var snapshotStore = new ServiceSnapshotStore(stateStore);

            var setRes = snapshotStore.SetHostNickname(fp, "  AV Rack Pi  ");
            Assert.True(setRes.IsSuccess);
            Assert.Equal("AV Rack Pi", setRes.Value!.HostNicknames![fp]);

            // Unrelated UpdateConfig toggles must preserve persisted nicknames.
            var updated = snapshotStore.UpdateConfig(new ServiceConfig(AutoConnectFavorites: false, DefaultHostIp: "198.51.100.10"));
            Assert.True(updated.IsSuccess);
            Assert.Equal("AV Rack Pi", updated.Value!.HostNicknames![fp]);

            // Clearing removes the entry cleanly.
            var cleared = snapshotStore.SetHostNickname(fp, "   ");
            Assert.True(cleared.IsSuccess);
            Assert.Null(cleared.Value!.HostNicknames);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MigrationVerification_AndMetricsQuery_AreSideEffectFree_AndMigrateHostAtomically()
    {
        await using var host = new TlsHost();
        var paired = await host.Pair();
        Assert.True(paired.IsSuccess);
        var cred = host.Store.FindByFingerprint(host.Fingerprint).Value!;

        // Side-effect-free preflight succeeds on matching fingerprint + token without mutating aliases.
        var okVerify = await host.Client.VerifyMigrationTargetAsync("localhost", host.Fingerprint, cred.Token, CancellationToken.None);
        Assert.True(okVerify.IsSuccess);
        Assert.Equal(["127.0.0.1"], host.Store.List().Value!.Single().Hosts);

        // Wrong fingerprint fails closed with HOST_IDENTITY_CHANGED and preserves existing pairing.
        var badFp = await host.Client.VerifyMigrationTargetAsync("localhost", new string('f', 64), cred.Token, CancellationToken.None);
        Assert.False(badFp.IsSuccess);
        Assert.Equal("HOST_IDENTITY_CHANGED", badFp.ErrorCode);
        Assert.Single(host.Store.List().Value!);

        // Revoked token on read-only VerifyMigrationTargetAsync and QueryMetricsAsync NEVER deletes local pairing.
        host.Revoked = true;
        var badToken = await host.Client.VerifyMigrationTargetAsync("localhost", host.Fingerprint, cred.Token, CancellationToken.None);
        Assert.False(badToken.IsSuccess);
        Assert.Equal("UNAUTHORIZED", badToken.ErrorCode);
        var metricsFail = await host.Client.QueryMetricsAsync("127.0.0.1", CancellationToken.None);
        Assert.False(metricsFail.IsSuccess);
        Assert.Single(host.Store.List().Value!);

        // Atomic migration updates controllers.json, Favorites (deduped), DefaultHostIp, and GamepadSlots while preserving fingerprint nickname.
        var snapStore = new ServiceSnapshotStore(host.State);
        Assert.True(snapStore.SetHostNickname(host.Fingerprint, "AV Rack Pi").IsSuccess);
        Assert.True(snapStore.UpdateConfig(new ServiceConfig(DefaultHostIp: "198.51.100.10")).IsSuccess);
        Assert.True(snapStore.SaveFavorite(new SavedFavorite("198.51.100.10", "1-1", "Pad A", "045e:028e", FavoriteAttachPolicy.Always)).IsSuccess);
        Assert.True(snapStore.SaveFavorite(new SavedFavorite("203.0.113.20", "1-2", "Pad A Dest", "045e:028e", FavoriteAttachPolicy.Manual)).IsSuccess);
        Assert.True(host.State.Update(s => s with
        {
            Config = (s.Config ?? new ServiceConfig()) with
            {
                GamepadSlots = [new GamepadSlotConfig(1, "Player 1", BoundHostIp: "198.51.100.10", BoundHardwareId: "045e:028e")]
            }
        }).IsSuccess);
        snapStore.SetCommittedGamepadSlots([new GamepadSlotConfig(1, "Player 1", BoundHostIp: "198.51.100.10", BoundHardwareId: "045e:028e")]);

        Assert.True(host.Store.TryAddHostAlias(host.Fingerprint, cred.Token, "198.51.100.10").IsSuccess);
        var credMig = host.Store.MigrateHost(host.Fingerprint, cred.Token, "198.51.100.10", "203.0.113.20", keepOldAlias: false);
        Assert.True(credMig.IsSuccess);
        Assert.Contains("203.0.113.20", credMig.Value.Updated.Hosts);
        Assert.DoesNotContain("198.51.100.10", credMig.Value.Updated.Hosts);

        var stateMig = snapStore.MigrateHostState("198.51.100.10", "203.0.113.20");
        Assert.True(stateMig.IsSuccess);
        Assert.True(stateMig.Value!.UpdatedDefaultHost);
        Assert.Equal(1, stateMig.Value.UpdatedFavorites);
        Assert.Equal(1, stateMig.Value.UpdatedGamepadSlots);
        Assert.Equal("203.0.113.20", stateMig.Value.UpdatedSlots.Single().BoundHostIp);
        var snap = snapStore.BuildSnapshot();
        Assert.Equal("203.0.113.20", snap.Config!.DefaultHostIp);
        Assert.Single(snap.Favorites);
        Assert.Equal("203.0.113.20", snap.Favorites[0].ServerIp);
        Assert.Equal("AV Rack Pi", snap.Config.HostNicknames![host.Fingerprint]);
    }

    private sealed class ManualClock : TimeProvider
    {
        internal long Timestamp;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Timestamp;
    }

    private sealed class TlsHost : IAsyncDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("etherbus-control-");
        private readonly TcpListener _listener;
        private readonly TcpListener? _ipv6Listener;
        private readonly string _address;
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(30));
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly X509Certificate2 _certificate;
        private readonly Task _serving;
        private int _requests;
        internal string Token { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        internal string Fingerprint { get; }
        internal ServiceStateStore State { get; }
        internal ControlCredentialStore Store { get; }
        internal RemoteControlClient Client { get; }
        internal ConcurrentQueue<byte[]> ProvisionedKeys { get; } = new();
        internal ConcurrentQueue<int[]> ProvisionedBindings { get; } = new();
        internal int RequestCount => Volatile.Read(ref _requests);
        internal volatile bool Revoked;
        internal string? HandshakeFailure;

        internal TlsHost(IPAddress? address = null, int port = 0, ControlCredentialStore? sharedStore = null)
        {
            _address = (address ?? IPAddress.Loopback).ToString();
            _listener = new(address ?? IPAddress.Loopback, port);
            using var generated = new CertificateRequest("CN=EtherBus test", _key, HashAlgorithmName.SHA256)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            // Schannel needs a temporary key container for server credentials.
            _certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pkcs12), null);
            Fingerprint = Convert.ToHexStringLower(SHA256.HashData(_certificate.RawData));
            State = new(NullLogger<ServiceStateStore>.Instance, Path.Combine(_directory.FullName, "state.json"));
            Store = sharedStore ?? new(State);
            _listener.Start();
            int boundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
            if (address is null && Socket.OSSupportsIPv6)
            {
                // Also bind IPv6 loopback on the same port so Windows "localhost" (::1-first) never burns SYN retries.
                try
                {
                    var v6 = new TcpListener(IPAddress.IPv6Loopback, boundPort);
                    v6.Start();
                    _ipv6Listener = v6;
                }
                catch (SocketException)
                {
                    // IPv6 loopback unavailable or port already bound on IPv6.
                }
            }
            Client = new(Store) { Port = boundPort, RequestTimeout = TimeSpan.FromSeconds(15) };
            _serving = _ipv6Listener is null
                ? ServeAsync(_listener)
                : Task.WhenAll(ServeAsync(_listener), ServeAsync(_ipv6Listener));
        }

        internal Task<Result<PairedHost>> Pair() => Client.PairAsync(new(_address, Fingerprint, "123456"), _stop.Token);

        private async Task ServeAsync(TcpListener listener)
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    using var connection = await listener.AcceptTcpClientAsync(_stop.Token);
                    await using var tls = new SslStream(connection.GetStream());
                    try
                    {
                        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                        {
                            ServerCertificate = _certificate,
                            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                        }, _stop.Token);
                        using var reader = new StreamReader(tls, leaveOpen: true);
                        string? line = await reader.ReadLineAsync(_stop.Token);
                        if (line is null)
                        {
                            continue;
                        }

                        Interlocked.Increment(ref _requests);
                        string response;
                        string command = line.StartsWith("AUTH ", StringComparison.Ordinal) ? line.Split(' ', 3)[2] : line;
                        if (command.StartsWith("PAIR ", StringComparison.Ordinal))
                        {
                            response = JsonSerializer.Serialize(new { status = "OK", serverId = Fingerprint, clientId = Guid.NewGuid().ToString(), token = Token });
                        }
                        else if (Revoked || !line.StartsWith($"AUTH {Token} ", StringComparison.Ordinal))
                        {
                            response = "{\"status\":\"UNAUTHORIZED\"}";
                        }
                        else
                        {
                            if (command.StartsWith("SET_GAMEPAD_SLOTS ", StringComparison.Ordinal))
                            {
                                using var json = JsonDocument.Parse(command["SET_GAMEPAD_SLOTS ".Length..]);
                                ProvisionedKeys.Enqueue(Convert.FromBase64String(json.RootElement.GetProperty("keyBase64").GetString()!));
                                int[] slotIndices = [.. json.RootElement.GetProperty("bindings")
                                    .EnumerateArray()
                                    .Select(b => b.GetProperty("slotIndex").GetInt32())];
                                ProvisionedBindings.Enqueue(slotIndices);
                            }
                            response = "{\"status\":\"OK\"}";
                        }
                        await tls.WriteAsync(Encoding.UTF8.GetBytes(response + "\n"), _stop.Token);
                    }
                    catch (Exception ex) when (ex is AuthenticationException or IOException)
                    {
                        HandshakeFailure = ex.Message + " " + ex.InnerException?.Message;
                    }
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            _ipv6Listener?.Stop();
            await _serving;
            _certificate.Dispose();
            _key.Dispose();
            _stop.Dispose();
            _directory.Delete(recursive: true);
        }
    }
}
