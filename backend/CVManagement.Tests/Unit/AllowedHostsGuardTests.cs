using CVManagement.Validation;
using Xunit;

namespace CVManagement.Tests.Unit;

/// The host list on its own. StartupGuardTests proves that startup checks it, and ProductionReadinessTests
/// that the API then refuses other hosts; the full messages are pinned here, because they are what an
/// operator sees.
public sealed class AllowedHostsGuardTests
{
    private const string Unconfigured =
        "No allowed host names configured. Set 'AllowedHosts' to the host names the frontend is reached by, " +
        "for example with the AllowedHosts environment variable; without it the API would answer to any Host header.";

    private const string Malformed =
        "Every entry in 'AllowedHosts' must be a host name, such as 'cv.example.com' or '*.example.com', with no " +
        "scheme, port or spaces, separated by ';'. A bare '*' is refused, because it would let any Host header through.";

    [Theory]
    [InlineData("localhost")]
    [InlineData("cv.example.com")]
    [InlineData("*.example.com")]
    [InlineData("localhost;127.0.0.1;[::1]")]
    [InlineData("cv.example.com;")]
    public void AcceptsHostNames(string setting) => AllowedHostsGuard.Check(setting);

    /// For each of these ASP.NET Core would let every host through.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(";")]
    public void RefusesAMissingList(string? setting)
        => Assert.Equal(Unconfigured, Assert.Throws<InvalidOperationException>(() => AllowedHostsGuard.Check(setting)).Message);

    [Theory]
    [InlineData("*")]
    [InlineData("0.0.0.0")]
    [InlineData("[::]")]
    [InlineData("cv.example.com:443")]
    [InlineData("https://cv.example.com")]
    [InlineData("cv.example.com/")]
    [InlineData(" cv.example.com")]
    [InlineData("::1")]
    [InlineData("[::1]:5293")]
    [InlineData("*.")]
    [InlineData("good.example.com,cv.example.com")]
    public void RefusesAnythingButAHostName_EvenBesideAValidOne(string entry)
    {
        var failure = Assert.Throws<InvalidOperationException>(() => AllowedHostsGuard.Check($"good.example.com;{entry}"));

        Assert.Equal(Malformed, failure.Message);
    }
}
