using System.Net;
using CVManagement.Validation;
using Xunit;

namespace CVManagement.Tests.Unit;

/// Who may forward a client address, parsed from configuration.
public sealed class TrustedProxiesTests
{
    [Fact]
    public void Parse_SortsAddressesFromNetworks_DroppingBlanksAndTrimming()
    {
        var trusted = TrustedProxies.Parse(["", " 172.28.0.2 ", null, "::1", "172.28.0.0/24", "  ", "2001:db8::/32"]);

        Assert.Equal([IPAddress.Parse("172.28.0.2"), IPAddress.IPv6Loopback], trusted.Addresses);
        Assert.Equal([IPNetwork.Parse("172.28.0.0/24"), IPNetwork.Parse("2001:db8::/32")], trusted.Networks);
        Assert.True(trusted.Any);
    }

    [Fact]
    public void Parse_WithNothingConfigured_TrustsNobody()
    {
        Assert.False(TrustedProxies.Parse([]).Any);
        Assert.False(TrustedProxies.Parse(["", "   ", null]).Any);
    }

    [Theory]
    [InlineData("172.28.0.2")]
    [InlineData("172.28.0.0/24")]
    public void Parse_WithEitherKindOfEntry_TrustsSomebody(string entry)
        => Assert.True(TrustedProxies.Parse([entry]).Any);

    [Theory]
    [InlineData("0.0.0.0/32", false)]
    [InlineData("0.0.0.0/33", true)]
    [InlineData("::/33", false)]
    [InlineData("::/128", false)]
    [InlineData("::/129", true)]
    [InlineData("172.28.0.0/-1", true)]
    [InlineData("172.28.0.0/", true)]
    [InlineData("172.28.0.0/24/8", true)]
    [InlineData("not-an-ip/24", true)]
    [InlineData("not-an-ip-or-cidr", true)]
    [InlineData("*", true)]
    public void Parse_HoldsThePrefixToTheAddressFamily_AndStopsOnAnythingElse(string entry, bool refused)
    {
        // Beside a valid entry: one bad line must stop startup, never be skipped.
        var failure = Record.Exception(() => TrustedProxies.Parse(["172.28.0.2", entry]));

        if (!refused)
        {
            Assert.Null(failure);
            return;
        }

        Assert.Equal(
            $"Trusted proxy '{entry}' is not a valid IP address or CIDR network. Set 'TrustedProxy:Proxies' " +
            "to entries like '172.28.0.2' or '172.28.0.0/24'; forwarded headers from unlisted sources " +
            "are ignored, and an unparseable entry here is a configuration mistake, not a trust decision.",
            Assert.IsType<InvalidOperationException>(failure).Message);
    }
}
