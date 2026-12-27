using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using CVManagement.DTOs;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace CVManagement.Tests.Integration;

/// The cookie transport, the Origin check on the three cookie-carrying routes, and the trusted-
/// proxy rule for client-address forwarding - all against the running API. The cookie replaces
/// the body credential (TokenResponse carries none), the Origin check replaces CORS as the CSRF
/// control, and forwarded headers move the rate-limit partitions onto real client addresses only
/// when the sender is a configured proxy.
[Collection(SqlApiCollection.Name)]
public sealed class AuthCookieOriginTests
{
    private const string Password = "cookie-origin-password";

    private readonly SqlApiFixture _fixture;

    public AuthCookieOriginTests(SqlApiFixture fixture) => _fixture = fixture;

    // ---- the cookie itself ----

    [Fact]
    public async Task LoginCookie_CarriesEveryAttributeAndTheBodyCarriesNoCredential()
    {
        var email = await NewAccountAsync();

        var login = await _fixture.Factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { email, password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        var raw = Assert.Single(login.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith($"{AuthCookieTestKit.CookieName}=", raw, StringComparison.Ordinal);

        var attributes = raw.Split(';')[1..].Select(a => a.Trim().ToLowerInvariant()).ToArray();
        Assert.Contains("httponly", attributes);
        Assert.Contains("secure", attributes);
        Assert.Contains("samesite=strict", attributes);
        Assert.Contains("path=/", attributes);
        Assert.Contains("max-age=604800", attributes); // 7 days, the configured refresh lifetime
        Assert.DoesNotContain(attributes, a => a.StartsWith("domain", StringComparison.Ordinal));

        // The credential is nowhere in the body the script can read.
        var body = await login.Content.ReadAsStringAsync();
        Assert.DoesNotContain("refreshToken", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RefreshWithoutCookie_RefusesAndFailedRefreshClearsTheCookie()
    {
        var email = await NewAccountAsync();
        var login = await _fixture.Factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { email, password = Password });
        var (credential, _) = AuthCookieTestKit.Read(login);

        // No cookie at all: the bare refresh refusal.
        var bare = await _fixture.Factory.CreateClient().PostAsync("/api/auth/refresh", null);
        Assert.Equal(HttpStatusCode.Unauthorized, bare.StatusCode);

        // A burned credential: refused, and the response clears the cookie so the client cannot
        // retry the dead value. Rotation consumes it on first use, and the one use of the grace that
        // follows is spent here too, so what is presented next can only be a replay.
        var first = await RefreshWithAsync(credential!);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await RefreshWithAsync(credential!)).StatusCode);
        var replay = await RefreshWithAsync(credential!);
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        AssertClearingCookie(replay);

        // Replay containment also fired (the whole chain is revoked): the rotated successor is
        // dead too, which is the server-side rule the cookie moved, untouched.
        var rotated = AuthCookieTestKit.Read(first).Value!;
        var afterContainment = await RefreshWithAsync(rotated);
        Assert.Equal(HttpStatusCode.Unauthorized, afterContainment.StatusCode);
        AssertClearingCookie(afterContainment);
    }

    [Fact]
    public async Task LogoutWithoutCookie_AnswersTwentyFourAndClearsNothingToLearn()
    {
        var email = await NewAccountAsync();
        var login = await _fixture.Factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { email, password = Password });
        var session = (await login.Content.ReadFromJsonAsync<TokenResponse>())!;

        var client = _fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
        client.DefaultRequestHeaders.Remove("Origin");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "http://localhost:3000");

        var logout = await client.PostAsync("/api/auth/logout", null);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        AssertClearingCookie(logout);
    }

    [Fact]
    public async Task RefreshedAccessToken_CarriesTheSameClaimsAsTheLoginToken()
    {
        var email = await NewAccountAsync();
        var login = await _fixture.Factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { email, password = Password });
        var session = (await login.Content.ReadFromJsonAsync<TokenResponse>())!;
        var (credential, _) = AuthCookieTestKit.Read(login);

        var refreshed = await RefreshWithAsync(credential!);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var next = (await refreshed.Content.ReadFromJsonAsync<TokenResponse>())!;

        var loginClaims = ClaimsOf(session.Token);
        var refreshedClaims = ClaimsOf(next.Token);
        Assert.Equal(loginClaims, refreshedClaims);
        // Non-empty proof: the four claim types the API mints (sub, tenant_id, iss, aud).
        Assert.Equal(4, loginClaims.Count);
        Assert.True(loginClaims.ContainsKey("tenant_id"));
        Assert.True(loginClaims.ContainsKey("sub"));
    }

    [Fact]
    public async Task OptedOutCookie_IsPlainNamedWithoutSecureButStillHttpOnlyAndStrict()
    {
        // Local development shape: with the opt-out on and loopback origins, the browser gets
        // the plain name, no Secure, and the rest of the attributes unchanged.
        var previous = Environment.GetEnvironmentVariable("CvAuth__AllowInsecureRefreshCookie");
        HttpClient client;
        try
        {
            Environment.SetEnvironmentVariable("CvAuth__AllowInsecureRefreshCookie", "true");
            var factory = _fixture.Factory.WithWebHostBuilder(b => b.UseEnvironment("Development"));
            client = factory.CreateClient();
            await client.GetAsync("/health"); // pins the host while the opt-out is live
        }
        finally
        {
            Environment.SetEnvironmentVariable("CvAuth__AllowInsecureRefreshCookie", previous);
        }

        var email = await NewAccountAsync();
        var login = await client.PostAsJsonAsync("/api/auth/login",
            new { email, password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        var raw = Assert.Single(login.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith("refresh-token=", raw, StringComparison.Ordinal);
        var attributes = raw.Split(';')[1..].Select(a => a.Trim().ToLowerInvariant()).ToArray();
        Assert.Contains("httponly", attributes);
        Assert.Contains("samesite=strict", attributes);
        Assert.Contains("path=/", attributes);
        Assert.DoesNotContain("secure", attributes);
    }

    // ---- the Origin check ----

    [Fact]
    public async Task OriginCheck_MissingOrForeign_RefusedOnAllThreeCookieRoutes()
    {
        var email = await NewAccountAsync();
        var login = await _fixture.Factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { email, password = Password });
        var session = (await login.Content.ReadFromJsonAsync<TokenResponse>())!;
        var (credential, _) = AuthCookieTestKit.Read(login);

        // One fixed response for a missing Origin and for a foreign one, on each route.
        var bodies = new List<string>();

        var noOriginLogin = await PostAsync("/api/auth/login",
            new { email, password = Password }, origin: null);
        var foreignLogin = await PostAsync("/api/auth/login",
            new { email, password = Password }, origin: "https://evil.example");
        var noOriginRefresh = await RefreshWithAsync(credential!, origin: null);
        var foreignRefresh = await RefreshWithAsync(credential!, origin: "https://evil.example");

        var noOriginClient = _fixture.Factory.CreateClient();
        noOriginClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
        AuthCookieTestKit.Attach(noOriginClient, credential!);
        noOriginClient.DefaultRequestHeaders.Remove("Origin");
        var noOriginLogout = await noOriginClient.PostAsync("/api/auth/logout", null);

        var foreignClient = _fixture.Factory.CreateClient();
        foreignClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
        AuthCookieTestKit.Attach(foreignClient, credential!);
        foreignClient.DefaultRequestHeaders.Remove("Origin");
        foreignClient.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://evil.example");
        var foreignLogout = await foreignClient.PostAsync("/api/auth/logout", null);

        var labelled = new (string Name, HttpResponseMessage Response)[]
        {
            ("noOriginLogin", noOriginLogin),
            ("foreignLogin", foreignLogin),
            ("noOriginRefresh", noOriginRefresh),
            ("foreignRefresh", foreignRefresh),
            ("noOriginLogout", noOriginLogout),
            ("foreignLogout", foreignLogout),
        };
        foreach (var (name, refusal) in labelled)
        {
            Assert.Equal(HttpStatusCode.Forbidden, refusal.StatusCode);
            bodies.Add(await refusal.Content.ReadAsStringAsync());
        }

        // The framework's fixed problem body: identical across all six refusals once the random
        // traceId is stripped.
        static string Strip(string body)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(body);
                return string.Join(",", doc.RootElement.EnumerateObject()
                    .Where(p => p.Name != "traceId")
                    .Select(p => $"{p.Name}={p.Value}"));
            }
            catch (System.Text.Json.JsonException) { return body; }
        }

        const string Refusal = "type=https://tools.ietf.org/html/rfc9110#section-15.5.4,title=Forbidden,status=403";
        Assert.All(bodies, body => Assert.Equal(Refusal, Strip(body)));

        // The correct Origin still works: the check refuses, it does not break.
        var allowed = await PostAsync("/api/auth/login",
            new { email, password = Password }, origin: "http://localhost:3000");
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    // ---- trusted proxy and the address the limiter sees ----

    [Fact]
    public async Task TwoForwardedClientAddresses_TrustedProxy_GetsSeparateLoginBudgets()
    {
        // Tight login budget (2 per 10 minutes) on a host with a configured proxy: the
        // forwarded address decides the partition (see the fixture note on TestServer's
        // absent peer address and why the configured entry matters here).
        var client = await CreateThrottledForwardingClientAsync(trustLoopback: true);

        var firstA1 = await LoginProbeAsync(client, "203.0.113.1");
        var firstA2 = await LoginProbeAsync(client, "203.0.113.1");
        Assert.Equal(HttpStatusCode.Unauthorized, firstA1); // wrong credentials, but not throttled
        Assert.Equal(HttpStatusCode.Unauthorized, firstA2);

        // Partition A is now spent (two attempts); partition B is untouched.
        var throttledA = await LoginProbeAsync(client, "203.0.113.1");
        var freshB = await LoginProbeAsync(client, "203.0.113.2");
        Assert.Equal(HttpStatusCode.TooManyRequests, throttledA);
        Assert.Equal(HttpStatusCode.Unauthorized, freshB);
    }

    [Fact]
    public async Task ForwardedHeader_FromUntrustedSource_IsIgnored()
    {
        // Same tight budget with no trusted proxy configured: the forwarded headers are
        // fiction and every caller shares one connection-address partition.
        var client = await CreateThrottledForwardingClientAsync(trustLoopback: false);

        var first = await LoginProbeAsync(client, "203.0.113.1");
        Assert.Equal(HttpStatusCode.Unauthorized, first); // attempt 1 of the single budget

        // Different forged addresses cannot open new budgets: the third attempt is throttled
        // no matter which address the header claims.
        var second = await LoginProbeAsync(client, "203.0.113.2");
        var third = await LoginProbeAsync(client, "203.0.113.3");
        Assert.Equal(HttpStatusCode.Unauthorized, second);
        Assert.Equal(HttpStatusCode.TooManyRequests, third);
    }

    [Fact]
    public async Task ForwardedHeader_FromAnUntrustedPeer_IsIgnored_WhileAProxyIsTrusted()
    {
        // The deployed shape: 127.0.0.1 is the trusted proxy and somebody else reaches the API
        // directly. The server hook sets the connection's peer address, which a client cannot.
        const string Proxy = "127.0.0.1";
        const string Outsider = "198.51.100.7";
        var server = (await CreateThrottledForwardingFactoryAsync(trustLoopback: true, "Session")).Server;

        // A new forged address on every request buys no new budget: all three are the outsider's.
        Assert.Equal(StatusCodes.Status401Unauthorized, await PeerRefreshAsync(server, Outsider, "203.0.113.1"));
        Assert.Equal(StatusCodes.Status401Unauthorized, await PeerRefreshAsync(server, Outsider, "203.0.113.2"));
        Assert.Equal(StatusCodes.Status429TooManyRequests, await PeerRefreshAsync(server, Outsider, "203.0.113.3"));

        // Nor did they spend the budget of an address they claimed. Through the proxy the same header
        // is believed: the client behind it has both its attempts, and the next client its own.
        Assert.Equal(StatusCodes.Status401Unauthorized, await PeerRefreshAsync(server, Proxy, "203.0.113.1"));
        Assert.Equal(StatusCodes.Status401Unauthorized, await PeerRefreshAsync(server, Proxy, "203.0.113.1"));
        Assert.Equal(StatusCodes.Status429TooManyRequests, await PeerRefreshAsync(server, Proxy, "203.0.113.1"));
        Assert.Equal(StatusCodes.Status401Unauthorized, await PeerRefreshAsync(server, Proxy, "203.0.113.4"));
    }

    [Theory]
    [InlineData("Session", "/api/auth/refresh")]
    [InlineData("Login", "/api/auth/login")]
    [InlineData("Register", "/api/auth/register")]
    [InlineData("Verify", "/api/auth/verify")]
    [InlineData("Recovery", "/api/auth/forgot-password")]
    public async Task MappedAndPlainFormsOfOneAddress_ShareOneBudget(string budget, string path)
    {
        // Budget of two on each policy that has an endpoint. One request per form spends it, so
        // the next one in either form is throttled; keyed apart, each form would have one left.
        var client = await CreateThrottledForwardingClientAsync(trustLoopback: true, budget);

        Assert.NotEqual(HttpStatusCode.TooManyRequests, await EmptyProbeAsync(client, path, "203.0.113.9"));
        Assert.NotEqual(HttpStatusCode.TooManyRequests, await EmptyProbeAsync(client, path, "::ffff:203.0.113.9"));

        Assert.Equal(HttpStatusCode.TooManyRequests, await EmptyProbeAsync(client, path, "203.0.113.9"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await EmptyProbeAsync(client, path, "::ffff:203.0.113.9"));

        // Another client in the mapped form still has its own budget.
        Assert.NotEqual(HttpStatusCode.TooManyRequests, await EmptyProbeAsync(client, path, "::ffff:203.0.113.10"));
    }

    // ---- what a login does to the session the browser already had ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Login_EndsTheSessionBehindTheCookieItReplaces_AndNoOther(bool sameAccount)
    {
        var first = await NewAccountAsync();
        var second = sameAccount ? first : await NewAccountAsync();
        var replaced = await LoginForCredentialAsync(first);
        var otherDevice = await LoginForCredentialAsync(first);

        var current = await LoginForCredentialAsync(second, holding: replaced);

        // Read from the table: presenting the old credential would itself revoke everything.
        Assert.False(await IsLiveAsync(replaced));
        Assert.True(await IsLiveAsync(otherDevice));
        Assert.Equal(HttpStatusCode.OK, (await RefreshWithAsync(current)).StatusCode);
    }

    [Fact]
    public async Task Login_HoldingACookieThatWasJustRotated_EndsItsReplacement()
    {
        // The refresh whose answer was lost: the browser holds the spent credential, and the session
        // it belongs to lives on in one nobody received.
        var email = await NewAccountAsync();
        var spent = await LoginForCredentialAsync(email);
        var unreceived = AuthCookieTestKit.Read(await RefreshWithAsync(spent)).Value!;

        var current = await LoginForCredentialAsync(email, holding: spent);

        Assert.False(await IsLiveAsync(unreceived));
        Assert.True(await IsLiveAsync(current));
    }

    [Fact]
    public async Task Login_ThatFails_LeavesTheBrowsersSessionAlone()
    {
        var email = await NewAccountAsync();
        var held = await LoginForCredentialAsync(email);

        var client = AuthCookieTestKit.Attach(_fixture.Factory.CreateClient(), held);
        var refused = await client.PostAsJsonAsync("/api/auth/login", new { email, password = "not-the-password" });

        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.True(await IsLiveAsync(held));
    }

    // ---- helpers ----

    private async Task<string> LoginForCredentialAsync(string email, string? holding = null)
    {
        var client = _fixture.Factory.CreateClient();
        if (holding is not null)
        {
            AuthCookieTestKit.Attach(client, holding);
        }

        var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        return AuthCookieTestKit.Read(login).Value!;
    }

    private async Task<bool> IsLiveAsync(string credential)
    {
        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CASE WHEN RevokedAtUtc IS NULL THEN 1 ELSE 0 END FROM RefreshTokens WHERE TokenHash = @hash";
        command.Parameters.AddWithValue("@hash", Convert.ToBase64String(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(credential))));
        return Assert.IsType<int>(await command.ExecuteScalarAsync()) == 1;
    }

    /// A refresh with no cookie, sent from a chosen peer: 401 within the budget, 429 past it.
    private static async Task<int> PeerRefreshAsync(TestServer server, string peer, string forwardedFor)
    {
        var context = await server.SendAsync(request =>
        {
            request.Connection.RemoteIpAddress = IPAddress.Parse(peer);
            request.Request.Method = HttpMethods.Post;
            request.Request.Scheme = "https";
            request.Request.Host = new HostString("localhost");
            request.Request.Path = "/api/auth/refresh";
            request.Request.Headers.Origin = "http://localhost:3000";
            request.Request.Headers["X-Forwarded-For"] = forwardedFor;
        });

        return context.Response.StatusCode;
    }

    private async Task<string> NewAccountAsync()
    {
        var email = $"cookie-origin-{Guid.NewGuid():N}@refresh.test";
        await _fixture.SeedAccountAsync(email, Password);
        return email;
    }

    private async Task<HttpResponseMessage> RefreshWithAsync(string credential, string? origin = "http://localhost:3000")
    {
        var client = _fixture.Factory.CreateClient();
        AuthCookieTestKit.Attach(client, credential);
        client.DefaultRequestHeaders.Remove("Origin");
        if (origin is not null)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("Origin", origin);
        }

        return await client.PostAsync("/api/auth/refresh", null);
    }

    private async Task<HttpResponseMessage> PostAsync(string path, object body, string? origin)
    {
        var client = _fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Remove("Origin");
        if (origin is not null)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("Origin", origin);
        }

        return await client.PostAsJsonAsync(path, body);
    }

    private static void AssertClearingCookie(HttpResponseMessage response)
    {
        // The clear instruction, measured live: an empty value and the epoch `expires=`, and -
        // the trap this guards - NO positive Max-Age, which would override the expiry in every
        // browser and resurrect the spent credential.
        var raw = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        var parts = raw.ToLowerInvariant().Split(';').Select(p => p.Trim()).ToArray();
        Assert.Equal($"{AuthCookieTestKit.CookieName.ToLowerInvariant()}=", parts[0]);
        Assert.Contains(parts, p => p.StartsWith("expires=", StringComparison.Ordinal)
            && (p.Contains("1970") || p.Contains("1969")));
        Assert.DoesNotContain(parts, p => p.StartsWith("max-age=", StringComparison.Ordinal)
            && p != "max-age=0");
    }

    private static Dictionary<string, string> ClaimsOf(string jwt)
    {
        var token = new JwtSecurityTokenHandler().ReadJwtToken(jwt);
        return token.Claims
            .Where(c => c.Type is not ("nbf" or "exp" or "iat"))
            .GroupBy(c => c.Type)
            .ToDictionary(g => g.Key, g => string.Join(",", g.Select(c => c.Value)));
    }

    private async Task<HttpClient> CreateThrottledForwardingClientAsync(bool trustLoopback, string budget = "Login")
        => (await CreateThrottledForwardingFactoryAsync(trustLoopback, budget)).CreateClient();

    private async Task<WebApplicationFactory<Program>> CreateThrottledForwardingFactoryAsync(bool trustLoopback, string budget)
    {
        var permitKey = $"RateLimit__{budget}PermitLimit";
        var windowKey = $"RateLimit__{budget}WindowSeconds";

        // The budget and the proxy-trust entry are pinned while the host is built (same
        // pattern as RateLimitTests), then the process-wide values are restored. Untrusted
        // means unconfigured here: the shipped middleware skips its peer attestation when the
        // host reports no peer address, as TestServer does for an HttpClient, so a
        // configured-but-wrong entry would still see headers honoured. The guarantee that holds
        // on every transport is Program's own - no proxies configured, no middleware registered -
        // and a test about the peer itself sets one through the server (PeerRefreshAsync).
        var previousPermits = Environment.GetEnvironmentVariable(permitKey);
        var previousWindow = Environment.GetEnvironmentVariable(windowKey);
        var previousProxy = Environment.GetEnvironmentVariable("TrustedProxy__Proxies__0");

        try
        {
            Environment.SetEnvironmentVariable(permitKey, "2");
            Environment.SetEnvironmentVariable(windowKey, "600");
            Environment.SetEnvironmentVariable("TrustedProxy__Proxies__0",
                trustLoopback ? "127.0.0.1" : "");

            var factory = _fixture.Factory.WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
            });
            await factory.CreateClient().GetAsync("/health"); // pins the host while these values are live
            return factory;
        }
        finally
        {
            Environment.SetEnvironmentVariable(permitKey, previousPermits);
            Environment.SetEnvironmentVariable(windowKey, previousWindow);
            Environment.SetEnvironmentVariable("TrustedProxy__Proxies__0", previousProxy);
        }
    }

    /// An empty body is enough: the limiter counts the request before the action validates it.
    private static async Task<HttpStatusCode> EmptyProbeAsync(HttpClient client, string path, string forwardedFor)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(new { }) };
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedFor);

        return (await client.SendAsync(request)).StatusCode;
    }

    private async Task<HttpStatusCode> LoginProbeAsync(HttpClient client, string forwardedFor)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login");
        request.Headers.TryAddWithoutValidation("Origin", "http://localhost:3000");
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedFor);
        request.Content = JsonContent.Create(new
        {
            email = $"nobody-{Guid.NewGuid():N}@example.invalid",
            password = "wrong-probe-password",
        });

        var response = await client.SendAsync(request);
        return response.StatusCode;
    }
}
