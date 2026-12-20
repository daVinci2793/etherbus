using System.Net;
using EtherBus.Core;
using Xunit;

namespace EtherBus.Tests;

public sealed class PeerSourcePolicyTests
{
    [Theory]
    [InlineData("10.0.0.0/8", "10.255.255.255", true)]
    [InlineData("10.0.0.0/8", "11.0.0.0", false)]
    [InlineData("172.16.0.0/12", "172.31.255.255", true)]
    [InlineData("172.16.0.0/12", "172.32.0.0", false)]
    [InlineData("100.64.0.0/10", "100.127.255.255", true)]
    [InlineData("100.64.0.0/10", "100.128.0.0", false)]
    [InlineData("192.0.2.7/32", "192.0.2.7", true)]
    [InlineData("192.0.2.7", "192.0.2.8", false)]
    [InlineData("0.0.0.0/0", "203.0.113.9", true)]
    [InlineData("fc00::/7", "fd12:3456::1", true)]
    [InlineData("10.0.0.0/8", "::ffff:10.1.2.3", true)]
    [InlineData("10.0.0.0/8", "fd12:3456::1", false)]
    public void IpCidr_ContainsHonorsPrefixBoundariesAndMappedAddresses(string cidr, string address, bool expected)
    {
        var parsed = IpCidr.Parse(cidr);
        Assert.True(parsed.IsSuccess);
        Assert.Equal(expected, parsed.Value.Contains(IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-an-ip")]
    [InlineData("10.0.0.0/33")]
    [InlineData("10.0.0.0/-1")]
    [InlineData("10.0.0.0/")]
    [InlineData("fe80::1%eth0/10")]
    [InlineData("::ffff:10.0.0.0/8")]
    public void IpCidr_ParseRejectsMalformedInput(string text) =>
        Assert.False(IpCidr.Parse(text).IsSuccess);

    [Fact]
    public void IpCidr_ParseClearsHostBitsSoEqualNetworksCompareEqual()
    {
        Assert.Equal("10.1.0.0/16", IpCidr.Parse("10.1.2.3/16").Value.ToString());
        Assert.Equal(IpCidr.Parse("10.1.9.9/16").Value, IpCidr.Parse("10.1.0.0/16").Value);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.0.0.5", true)]
    [InlineData("192.168.1.20", true)]
    [InlineData("169.254.3.4", true)]
    [InlineData("100.100.1.1", true)]
    [InlineData("::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("::ffff:192.168.1.20", true)]
    [InlineData("203.0.113.9", false)]
    [InlineData("198.51.100.4", false)]
    [InlineData("2001:db8::1", false)]
    public void PrivateRanges_ClassifyTypicalSources(string address, bool expected) =>
        Assert.Equal(expected, PeerSourcePolicy.IsPrivateSource(IPAddress.Parse(address)));

    [Fact]
    public void Rules_AdvisoryModeAcceptsEverySourceAndFlagsPublicOnes()
    {
        foreach (var rules in new[] { PeerSourceRules.FromConfig(null), PeerSourceRules.FromConfig([]) })
        {
            Assert.Equal(PeerSourceVerdict.Allowed, rules.Evaluate(IPAddress.Parse("10.0.0.2")));
            Assert.Equal(PeerSourceVerdict.AllowedOutsidePrivateRanges, rules.Evaluate(IPAddress.Parse("203.0.113.9")));
            Assert.Equal(PeerSourceVerdict.AllowedOutsidePrivateRanges, rules.Evaluate(null));
        }
    }

    [Fact]
    public void Rules_ConfiguredListIsEnforcedAndOverridesPrivateRanges()
    {
        var rules = PeerSourceRules.FromConfig(["203.0.113.0/24", "10.100.0.0/24"]);
        Assert.Equal(PeerSourceVerdict.Allowed, rules.Evaluate(IPAddress.Parse("203.0.113.77")));
        Assert.Equal(PeerSourceVerdict.Allowed, rules.Evaluate(IPAddress.Parse("10.100.0.9")));
        Assert.Equal(PeerSourceVerdict.Denied, rules.Evaluate(IPAddress.Parse("10.100.1.9")));
        Assert.Equal(PeerSourceVerdict.Denied, rules.Evaluate(IPAddress.Parse("192.168.1.1")));
        Assert.Equal(PeerSourceVerdict.Denied, rules.Evaluate(null));
    }

    [Fact]
    public void Rules_MalformedEntryFailsClosed()
    {
        var rules = PeerSourceRules.FromConfig(["10.0.0.0/8", "garbage"]);
        Assert.Equal(PeerSourceVerdict.Denied, rules.Evaluate(IPAddress.Parse("10.0.0.2")));
    }

    [Fact]
    public void HubConfigValidator_NormalizesAndRejectsClientCidrs()
    {
        var ok = HubConfigValidator.Validate(HubConfiguration.DefaultClient with
        {
            AllowedClientCidrs = ["10.1.2.3/16", "10.1.0.0/16", " 192.0.2.5 "]
        });
        Assert.True(ok.IsSuccess);
        Assert.Equal(["10.1.0.0/16", "192.0.2.5/32"], ok.Value!.AllowedClientCidrs);

        var bad = HubConfigValidator.Validate(HubConfiguration.DefaultClient with { AllowedClientCidrs = ["10.0.0.0/99"] });
        Assert.False(bad.IsSuccess);
        Assert.Equal("HUB_INVALID_CLIENT_CIDR", bad.ErrorCode);

        var tooMany = HubConfigValidator.Validate(HubConfiguration.DefaultClient with
        {
            AllowedClientCidrs = [.. Enumerable.Range(0, HubConfigValidator.MaxAllowedClientCidrs + 1).Select(i => $"10.{i}.0.0/16")]
        });
        Assert.Equal("HUB_INVALID_CLIENT_CIDR", tooMany.ErrorCode);
    }
}
