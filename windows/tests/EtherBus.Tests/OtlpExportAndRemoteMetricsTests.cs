using System.Collections.Concurrent;
using System.Diagnostics;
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
using EtherBus.Service.Hub;
using EtherBus.Service.Observability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EtherBus.Tests;

[Collection("ProcessGlobalObservability")]
public sealed class OtlpExportAndRemoteMetricsTests
{
    [Fact]
    public void OpenTelemetrySetup_RemainsDisabledByDefault_AndIgnoresInheritedEnvVarsInEphemeralMode()
    {
        string? priorEnv = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
        try
        {
            Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT", "http://127.0.0.1:4318");

            // Non-existent config file stays disabled even when OTEL_EXPORTER_OTLP_ENDPOINT is set.
            string missingPath = Path.Combine(Path.GetTempPath(), $"etherbus-missing-{Guid.NewGuid():N}.json");
            var loaded = OpenTelemetrySetup.LoadValidatedConfig(missingPath, isEphemeral: false);
            Assert.True(loaded.Config.IsSuccess);
            Assert.False(loaded.Config.Value!.Enabled);

            // Ephemeral desktop sidecar never activates OTLP from default paths or env vars.
            var ephemeral = OpenTelemetrySetup.LoadValidatedConfig(configPath: null, isEphemeral: true);
            Assert.True(ephemeral.Config.IsSuccess);
            Assert.False(ephemeral.Config.Value!.Enabled);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT", priorEnv);
        }
    }

    [Fact]
    public void OpenTelemetrySetup_RejectsCredentialedUris_AndOversizedTelemetryJson()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"etherbus-otel-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string credPath = Path.Combine(tempDir, "cred.json");
            File.WriteAllText(credPath, """{"enabled":true,"otlpEndpoint":"https://user:secret@127.0.0.1:4318"}""");
            var credRes = OpenTelemetrySetup.LoadValidatedConfig(credPath, isEphemeral: false);
            Assert.False(credRes.Config.IsSuccess);
            Assert.Equal("OTLP_CREDENTIALS_FORBIDDEN", credRes.Config.ErrorCode);

            string hugePath = Path.Combine(tempDir, "huge.json");
            File.WriteAllText(hugePath, new string(' ', 70 * 1024));
            var hugeRes = OpenTelemetrySetup.LoadValidatedConfig(hugePath, isEphemeral: false);
            Assert.False(hugeRes.Config.IsSuccess);
            Assert.Equal("TELEMETRY_CONFIG_TOO_LARGE", hugeRes.Config.ErrorCode);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task OpenTelemetrySetup_ExportsTracesMetricsAndLogsToLocalHttpCollector_AndShutsDownFastOnBlackhole()
    {
        var receivedPaths = new ConcurrentBag<string>();
        var receivedHeaders = new ConcurrentBag<string>();
        using var okListener = new TcpListener(IPAddress.Loopback, 0);
        okListener.Start();
        int okPort = ((IPEndPoint)okListener.LocalEndpoint).Port;

        using var serverCts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await okListener.AcceptTcpClientAsync(serverCts.Token);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var stream = client.GetStream())
                    {
                        byte[] buf = new byte[4096];
                        int read = await stream.ReadAsync(buf, serverCts.Token);
                        if (read > 0)
                        {
                            string header = Encoding.ASCII.GetString(buf, 0, read);
                            receivedHeaders.Add(header);
                            string firstLine = header.Split("\r\n", 2)[0];
                            string[] parts = firstLine.Split(' ');
                            if (parts.Length >= 2)
                            {
                                receivedPaths.Add(parts[1]);
                            }
                        }
                        byte[] resp = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(resp, serverCts.Token);
                    }
                });
            }
        });

        string? priorHeadersEnv = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_HEADERS");
        try
        {
            // Verify inherited OTEL_EXPORTER_OTLP_HEADERS is cleared and never leaked to the collector.
            Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_HEADERS", "x-leaked-secret=super-secret-value");
            var cfg = new TelemetryExportConfig(
                Enabled: true,
                OtlpEndpoint: $"http://127.0.0.1:{okPort}",
                Protocol: TelemetryExportProtocol.HttpProtobuf,
                ServiceName: "etherbus-test",
                MetricExportIntervalSeconds: 5,
                ExportTimeoutSeconds: 2,
                MaxQueueSize: 256);

            HostApplicationBuilder builder = Host.CreateApplicationBuilder();
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton<EtherBusTelemetry>();
            Assert.True(OpenTelemetrySetup.ConfigureOptIn(builder, cfg));

            using IHost host = builder.Build();
            await host.StartAsync();

            var telemetry = host.Services.GetRequiredService<EtherBusTelemetry>();
            using (var span = telemetry.StartIpcDispatch(IpcCommands.GetMetrics, "req-otel-1"))
            {
                telemetry.RecordIpcRequest(IpcCommands.GetMetrics, "ok", 1.2);
                var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("EtherBus.Tests");
                EtherBusLog.ServiceActive(logger, 1234, false);
            }

            await host.StopAsync();
        }
        finally
        {
            Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_HEADERS", priorHeadersEnv);
            await serverCts.CancelAsync();
            okListener.Stop();
            await serverTask;
        }

        Assert.Contains("/v1/traces", receivedPaths);
        Assert.Contains("/v1/metrics", receivedPaths);
        Assert.Contains("/v1/logs", receivedPaths);
        Assert.DoesNotContain(receivedHeaders, h => h.Contains("super-secret-value", StringComparison.OrdinalIgnoreCase));

        // Blackhole resilience: collector accepts TCP and never replies; shutdown must complete within 5s.
        using var blackhole = new TcpListener(IPAddress.Loopback, 0);
        blackhole.Start();
        int bhPort = ((IPEndPoint)blackhole.LocalEndpoint).Port;
        using var bhCts = new CancellationTokenSource();
        var heldClients = new ConcurrentBag<TcpClient>();
        var bhTask = Task.Run(async () =>
        {
            while (!bhCts.IsCancellationRequested)
            {
                try
                {
                    heldClients.Add(await blackhole.AcceptTcpClientAsync(bhCts.Token));
                }
                catch
                {
                    break;
                }
            }
        });

        try
        {
            var bhCfg = new TelemetryExportConfig(
                Enabled: true,
                OtlpEndpoint: $"http://127.0.0.1:{bhPort}",
                Protocol: TelemetryExportProtocol.HttpProtobuf,
                ExportTimeoutSeconds: 1,
                MetricExportIntervalSeconds: 5);

            HostApplicationBuilder bhBuilder = Host.CreateApplicationBuilder();
            bhBuilder.Logging.ClearProviders();
            bhBuilder.Services.AddSingleton<EtherBusTelemetry>();
            Assert.True(OpenTelemetrySetup.ConfigureOptIn(bhBuilder, bhCfg));

            IHost bhHost = bhBuilder.Build();
            await bhHost.StartAsync();
            var bhTelemetry = bhHost.Services.GetRequiredService<EtherBusTelemetry>();
            using (bhTelemetry.StartIpcDispatch(IpcCommands.GetHealth, "req-bh-1"))
            {
                bhTelemetry.RecordIpcRequest(IpcCommands.GetHealth, "ok", 0.5);
            }

            // Measure BOTH StopAsync AND provider Dispose() together inside the 5s shutdown budget.
            var sw = Stopwatch.StartNew();
            await bhHost.StopAsync();
            bhHost.Dispose();
            sw.Stop();
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Blackhole stop+dispose took {sw.Elapsed.TotalSeconds:F2}s (expected < 5s).");
        }
        finally
        {
            await bhCts.CancelAsync();
            blackhole.Stop();
            foreach (var c in heldClients)
            {
                c.Dispose();
            }
            await bhTask;
        }
    }

    [Fact]
    public async Task RemoteControlClient_QueryMetricsAsync_SucceedsOnLinuxHub_PreservesUnauthorized_AndDetectsLegacyUnsupported()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"etherbus-rmetrics-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var identityStore = new HubIdentityStore(tempDir, NullLogger<HubIdentityStore>.Instance);
            var hubCfg = new HubConfiguration(
                Role: NodeRole.Host,
                BindAddresses: ["127.0.0.1"]);

            var hubServer = new HubControlPlaneServer(
                NullLogger<HubControlPlaneServer>.Instance,
                identityStore,
                hubCfg,
                () => [],
                port: 0,
                getMetricsSummary: () => new RemoteHostMetricsSummary(
                    Status: "OK",
                    Platform: "linux",
                    UptimeSeconds: 777,
                    ActiveSessions: 1,
                    ExportedDevices: 2,
                    GamepadPacketsSent: null,
                    GamepadPacketsReceived: 4500,
                    RumblePacketsHandled: 12,
                    AuthRejections: 0,
                    UsbUrbErrors: null,
                    KernelReclaimErrors: 1));

            using var hubCts = new CancellationTokenSource();
            var hubTask = hubServer.RunAsync(hubCts.Token);
            for (int i = 0; i < 50 && hubServer.BoundPort == 0; i++)
            {
                await Task.Delay(20);
            }

            var (pairedClient, token) = identityStore.EnrollClient("test-pc");
            string fp = identityStore.GetServerFingerprint();

            var stateStore = new ServiceStateStore(NullLogger<ServiceStateStore>.Instance, Path.Combine(tempDir, "client-state.json"));
            var credStore = new ControlCredentialStore(stateStore);
            Assert.True(credStore.Save(new ControlCredential(fp, pairedClient.ClientId, token, ["127.0.0.1"], DateTimeOffset.UtcNow), "127.0.0.1").IsSuccess);

            var client = new RemoteControlClient(credStore) { Port = hubServer.BoundPort };

            // 1. Authenticated query succeeds with directional Linux fields
            var okRes = await client.QueryMetricsAsync("127.0.0.1", CancellationToken.None);
            Assert.True(okRes.IsSuccess);
            Assert.Equal("linux", okRes.Value!.Platform);
            Assert.Equal(777, okRes.Value.UptimeSeconds);
            Assert.Equal(4500, okRes.Value.GamepadPacketsReceived);
            Assert.Null(okRes.Value.GamepadPacketsSent);
            Assert.Null(okRes.Value.UsbUrbErrors);
            Assert.Equal(1, okRes.Value.KernelReclaimErrors);

            // 2. Revoked credential fails strictly as UNAUTHORIZED (never masked as REMOTE_METRICS_UNSUPPORTED)
            Assert.True(identityStore.RevokeClient(pairedClient.ClientId));
            var revokedRes = await client.QueryMetricsAsync("127.0.0.1", CancellationToken.None);
            Assert.False(revokedRes.IsSuccess);
            Assert.Equal("UNAUTHORIZED", revokedRes.ErrorCode);

            await hubCts.CancelAsync();
            try { await hubTask; } catch (OperationCanceledException) { }

            // 3. Legacy Android host returning {"status":"ERROR","message":"Unknown command"} maps to REMOTE_METRICS_UNSUPPORTED
            using var rsa = RSA.Create(2048);
            var certReq = new CertificateRequest("CN=legacy-android", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var legacyCert = certReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            using var exportable = X509CertificateLoader.LoadPkcs12(legacyCert.Export(X509ContentType.Pfx), null);
            string legacyFp = Convert.ToHexStringLower(SHA256.HashData(exportable.GetRawCertData()));

            using var legacyListener = new TcpListener(IPAddress.Loopback, 0);
            legacyListener.Start();
            int legacyPort = ((IPEndPoint)legacyListener.LocalEndpoint).Port;

            var legacyTask = Task.Run(async () =>
            {
                using var tcp = await legacyListener.AcceptTcpClientAsync();
                await using var tls = new SslStream(tcp.GetStream(), false);
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = exportable,
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                });
                using var reader = new StreamReader(tls, Encoding.UTF8, leaveOpen: true);
                _ = await reader.ReadLineAsync();
                byte[] reply = Encoding.UTF8.GetBytes("{\"status\":\"ERROR\",\"message\":\"Unknown command\"}\n");
                await tls.WriteAsync(reply);
                await tls.FlushAsync();
            });

            string legacyToken = "0123456789abcdef0123456789abcdef";
            Assert.True(credStore.Save(new ControlCredential(legacyFp, Guid.NewGuid().ToString(), legacyToken, ["127.0.0.1"], DateTimeOffset.UtcNow), "127.0.0.1").IsSuccess);
            var legacyClient = new RemoteControlClient(credStore) { Port = legacyPort };

            var legacyRes = await legacyClient.QueryMetricsAsync("127.0.0.1", CancellationToken.None);
            await legacyTask;
            Assert.False(legacyRes.IsSuccess);
            Assert.Equal("REMOTE_METRICS_UNSUPPORTED", legacyRes.ErrorCode);
            // Legacy unsupported response must NOT forget paired credentials.
            Assert.True(credStore.FindByHost("127.0.0.1").IsSuccess);

            // 4. Legacy Android LIST response returning {"devices":[...]} without "status":"OK" succeeds over pinned TLS 3246
            var legacyListTask = Task.Run(async () =>
            {
                using var tcp = await legacyListener.AcceptTcpClientAsync();
                await using var tls = new SslStream(tcp.GetStream(), false);
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = exportable,
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                });
                using var reader = new StreamReader(tls, Encoding.UTF8, leaveOpen: true);
                _ = await reader.ReadLineAsync();
                byte[] reply = Encoding.UTF8.GetBytes("{\"devices\":[{\"busid\":\"1-1\",\"vid\":\"046d\",\"pid\":\"c52b\",\"description\":\"Receiver\"}]}\n");
                await tls.WriteAsync(reply);
                await tls.FlushAsync();
            });

            var listRes = await legacyClient.SendAsync("127.0.0.1", _ => "LIST", CancellationToken.None);
            await legacyListTask;
            Assert.True(listRes.IsSuccess);
            Assert.Equal(1, listRes.Value.GetProperty("devices").GetArrayLength());
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
