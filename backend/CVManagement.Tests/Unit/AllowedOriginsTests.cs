using CVManagement.Controllers;
using CVManagement.Validation;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CVManagement.Tests.Unit;

/// The origin list on its own, and the loopback guard that reads it. StartupGuardTests proves startup
/// calls both; the full messages are pinned here, because they are what an operator sees.
public sealed class AllowedOriginsTests
{
    private const string Malformed =
        "Every entry in 'Cors:AllowedOrigins' must be an absolute http or https origin, such as " +
        "'https://cv.example.com', with no path or trailing slash.";

    private const string Unconfigured =
        "No allowed frontend origins configured. Set 'Cors:AllowedOrigins' to the frontend URLs, for example with the " +
        "Cors__AllowedOrigins__0 environment variable; without it the Origin check would refuse every route it protects.";

    private const string InsecureCookie =
        "'CvAuth:AllowInsecureRefreshCookie' is only allowed when every entry in 'Cors:AllowedOrigins' " +
        "is a plain http loopback origin (localhost, 127.0.0.1 or [::1]). It drops the __Host- prefix " +
        "and the Secure flag from the refresh cookie and must never front a real network.";

    [Fact]
    public void Parse_DropsBlanksAndTrims()
    {
        var allowed = AllowedOrigins.Parse(["", "  https://cv.example.com ", null, "   ", "http://localhost:3000"]);

        Assert.Equal(["https://cv.example.com", "http://localhost:3000"], allowed.Origins);
    }

    [Theory]
    [InlineData("cv.example.com")]
    [InlineData("ftp://cv.example.com")]
    [InlineData("https://cv.example.com/")]
    [InlineData("https://cv.example.com/app")]
    [InlineData("https://cv.example.com?a=b")]
    [InlineData("https://cv.example.com:443")]
    [InlineData("null")]
    [InlineData("*")]
    public void Parse_RefusesAnythingButABareHttpOrigin_EvenBesideAValidOne(string entry)
    {
        var failure = Assert.Throws<InvalidOperationException>(
            () => AllowedOrigins.Parse(["https://good.example.com", entry]));

        Assert.Equal(Malformed, failure.Message);
    }

    [Fact]
    public void Parse_RefusesAListWithNothingInIt()
    {
        Assert.Equal(Unconfigured, Assert.Throws<InvalidOperationException>(() => AllowedOrigins.Parse([])).Message);
        Assert.Equal(Unconfigured, Assert.Throws<InvalidOperationException>(() => AllowedOrigins.Parse(["", "  "])).Message);
    }

    [Theory]
    [InlineData("https://cv.example.com", true)]
    [InlineData("HTTPS://CV.Example.COM", true)]
    [InlineData("https://cv.example.com.evil.example", false)]
    [InlineData("https://cv.example.co", false)]
    [InlineData("https://cv.example.com:8443", false)]
    [InlineData("https://cv.example.com/", false)]
    [InlineData("http://cv.example.com", false)]
    [InlineData("null", false)]
    [InlineData("", false)]
    public async Task TheOriginCheck_MatchesTheWholeOrigin_IgnoringCase(string origin, bool passes)
    {
        var reached = false;
        var middleware = new AuthOriginMiddleware(
            _ => { reached = true; return Task.CompletedTask; },
            AllowedOrigins.Parse(["https://cv.example.com"]));
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider(),
        };
        context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(new RequireAllowedOriginAttribute()), null));
        context.Request.Headers.Origin = origin;

        await middleware.InvokeAsync(context);

        Assert.Equal(passes, reached);
        Assert.Equal(passes ? StatusCodes.Status200OK : StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    // ---- the insecure-cookie opt-out ----

    [Theory]
    [InlineData("http://localhost:3000")]
    [InlineData("http://LOCALHOST:3000")]
    [InlineData("http://127.0.0.1:3000")]
    [InlineData("http://[::1]:3000")]
    public void InsecureCookie_IsAllowedForLoopbackHttp(string origin)
        => InsecureCookieGuard.Check(true, AllowedOrigins.Parse([origin]));

    [Theory]
    [InlineData("https://localhost:3000")]
    [InlineData("http://cv.example.com")]
    [InlineData("http://localhost.evil.example")]
    [InlineData("http://127.0.0.2:3000")]
    [InlineData("http://192.168.1.10:3000")]
    public void InsecureCookie_IsRefusedWhenAnyOriginIsNotLoopbackHttp(string origin)
    {
        var allowed = AllowedOrigins.Parse(["http://localhost:3000", origin]);

        var failure = Assert.Throws<InvalidOperationException>(() => InsecureCookieGuard.Check(true, allowed));

        Assert.Equal(InsecureCookie, failure.Message);
        InsecureCookieGuard.Check(false, allowed); // the opt-out is off: nothing to guard
    }
}
