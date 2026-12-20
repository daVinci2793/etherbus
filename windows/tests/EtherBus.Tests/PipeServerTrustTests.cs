using System.IO.Pipes;
using System.Runtime.Versioning;
using EtherBus.Core;
using Xunit;

namespace EtherBus.Tests;

public sealed class PipeServerTrustTests
{
    [Theory]
    [InlineData(100u, 100u, null, false, PipeServerVerdict.Trusted)]
    [InlineData(100u, 100u, 200u, false, PipeServerVerdict.Trusted)]
    [InlineData(300u, 100u, null, true, PipeServerVerdict.Untrusted)]
    [InlineData(300u, 100u, null, false, PipeServerVerdict.Untrusted)]
    [InlineData(200u, 100u, 200u, false, PipeServerVerdict.Trusted)]
    [InlineData(300u, null, 200u, true, PipeServerVerdict.Untrusted)]
    [InlineData(200u, null, 200u, false, PipeServerVerdict.Trusted)]
    [InlineData(300u, null, null, true, PipeServerVerdict.Trusted)]
    [InlineData(300u, null, null, false, PipeServerVerdict.Untrusted)]
    public void Evaluate_MatchesDecisionTable(uint serverPid, uint? servicePid, uint? sidecarPid, bool sameUser, PipeServerVerdict expected)
    {
        Assert.Equal(expected, PipeServerTrustPolicy.Evaluate(serverPid, servicePid, sidecarPid, sameUser));
    }

    [Fact]
    [Trait("Platform", "Windows")]
    [SupportedOSPlatform("windows")]
    public async Task Verify_ResolvesPipeServerProcess()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.True(WindowsPipeServerVerifier.TryQueryServicePid(out uint? servicePid));

        string name = "etherbus-trust-test-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(), client.ConnectAsync());

        Assert.Equal(PipeServerVerdict.Trusted, WindowsPipeServerVerifier.Verify(client.SafePipeHandle, (uint)Environment.ProcessId));

        // This process serves the pipe. It is trusted by identity of the current user only while the
        // installed service is not running; a running service is the sole trusted server otherwise.
        var expected = servicePid is null ? PipeServerVerdict.Trusted : PipeServerVerdict.Untrusted;
        Assert.Equal(expected, WindowsPipeServerVerifier.Verify(client.SafePipeHandle, null));
    }
}
