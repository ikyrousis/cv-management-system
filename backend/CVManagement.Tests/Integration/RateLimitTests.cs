using System.Net;
using System.Net.Http.Json;
using CVManagement.Abstractions;
using CVManagement.Tests.Doubles;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CVManagement.Tests.Integration;

/// Per-concern throttling on the anonymous auth surface. A dedicated factory runs every policy
/// with a tight budget (2 attempts per 2-second window) while the suite's main factory stays wide
/// open, so these tests observe real rejections without poisoning the login and registration
/// flows every other test depends on. The contracts: each concern answers 429 independently,
/// one exhausted flow cannot drain another's budget, and the whole surface recovers on its own
/// fixed window. Logout exemption is pinned in AuthenticationTests.
[Collection(SqlApiCollection.Name)]
public sealed class RateLimitTests
{
    private const int PermitLimit = 2;
    private const int WindowSeconds = 2;

    private static readonly string[] TightVariables =
    [
        "RateLimit__AuthPermitLimit", "RateLimit__AuthWindowSeconds",
        "RateLimit__LoginPermitLimit", "RateLimit__LoginWindowSeconds",
        "RateLimit__RegisterPermitLimit", "RateLimit__RegisterWindowSeconds",
        "RateLimit__VerifyPermitLimit", "RateLimit__VerifyWindowSeconds",
    ];

    private readonly SqlApiFixture _fixture;

    public RateLimitTests(SqlApiFixture fixture) => _fixture = fixture;

    private async Task<HttpClient> CreateThrottledClientAsync()
    {
        var previous = new Dictionary<string, string?>();
        foreach (var variable in TightVariables)
        {
            previous[variable] = Environment.GetEnvironmentVariable(variable);
        }

        foreach (var variable in TightVariables)
        {
            var value = variable.EndsWith("Seconds", StringComparison.Ordinal) ? WindowSeconds.ToString() : PermitLimit.ToString();
            Environment.SetEnvironmentVariable(variable, value);
        }

        try
        {
            // The host reads the environment once, at first use, so the factory is pinned to the
            // tight policy before the process-wide settings are restored for everyone else.
            // The recorder is attached so the registrations this test drives queue into memory:
            // no integration test may attempt a real SMTP send.
            var factory = _fixture.Factory.WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.ConfigureTestServices(services => services.AddSingleton<IEmailService>(new RecordingEmailService()));
            });
            var client = factory.CreateClient();
            await client.GetAsync("/health");

            return client;
        }
        finally
        {
            foreach (var entry in previous)
            {
                Environment.SetEnvironmentVariable(entry.Key, entry.Value);
            }
        }
    }

    [Fact]
    public async Task ExhaustedLoginBudget_StaysOnTheLoginPolicy_AndOthersKeepWorking()
    {
        var client = await CreateThrottledClientAsync();

        // Within the budget: normal rejections, not throttling.
        for (var attempt = 1; attempt <= PermitLimit; attempt++)
        {
            var within = await client.PostAsJsonAsync("/api/auth/login",
                new { username = "admin", password = "wrong-password" });
            Assert.Equal(HttpStatusCode.Unauthorized, within.StatusCode);
        }

        // The counter follows the source address, not the username: a different guess is still 429.
        var throttled = await client.PostAsJsonAsync("/api/auth/login",
            new { username = "other-user", password = "wrong-password" });
        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);

        // Switching paths does not reset it - but a different policy still has its own budget:
        // bootstrap (auth policy) answers its normal refusal, not 429.
        var bootstrap = await client.PostAsJsonAsync("/api/auth/bootstrap",
            new { username = "path-hopper", password = "path-hopper-password" });
        Assert.Equal(HttpStatusCode.BadRequest, bootstrap.StatusCode);

        // The recovery window is per policy and fixed: once it passes, login works again.
        await Task.Delay(TimeSpan.FromSeconds(WindowSeconds + 2));

        var recovered = await client.PostAsJsonAsync("/api/auth/login",
            new { username = "admin", password = "wrong-password" });
        Assert.Equal(HttpStatusCode.Unauthorized, recovered.StatusCode);

        // Throttling covers the auth surface only; the rest of the API is not slowed by it.
        var health = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    [Fact]
    public async Task BootstrapAndRefresh_ShareOneBudget_AndLoginIsUnaffected()
    {
        var client = await CreateThrottledClientAsync();

        // The legacy auth policy now spans exactly bootstrap and refresh: exhausting it through
        // one path throttles the other.
        for (var attempt = 1; attempt <= PermitLimit; attempt++)
        {
            var bootstrap = await client.PostAsJsonAsync("/api/auth/bootstrap",
                new { username = $"decoy-{attempt}", password = "decoy-password-1" });
            Assert.Equal(HttpStatusCode.BadRequest, bootstrap.StatusCode);
        }

        var refresh = await client.PostAsJsonAsync("/api/auth/refresh",
            new { refreshToken = "some-credential" });
        Assert.Equal(HttpStatusCode.TooManyRequests, refresh.StatusCode);

        // Login lives on its own budget and must be a normal refusal, never 429 here.
        var login = await client.PostAsJsonAsync("/api/auth/login",
            new { username = "admin", password = SqlApiFixture.AdminPassword });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        // The auth budget recovers on its own fixed window: bootstrap answers its normal
        // refusal again once the window has passed.
        await Task.Delay(TimeSpan.FromSeconds(WindowSeconds + 2));

        var recoveredBootstrap = await client.PostAsJsonAsync("/api/auth/bootstrap",
            new { username = "decoy-recovered", password = "decoy-password-1" });
        Assert.Equal(HttpStatusCode.BadRequest, recoveredBootstrap.StatusCode);
    }

    [Fact]
    public async Task ExhaustedVerificationBudget_ThrottlesResend_LeavesRegistrationAlone_AndRecovers()
    {
        var client = await CreateThrottledClientAsync();

        // Verify and resend share one budget: exhaust it through verify alone.
        for (var attempt = 1; attempt <= PermitLimit; attempt++)
        {
            var within = await client.PostAsJsonAsync("/api/auth/verify", new { token = $"not-real-{attempt}" });
            Assert.Equal(HttpStatusCode.BadRequest, within.StatusCode);
        }

        var verifyThrottled = await client.PostAsJsonAsync("/api/auth/verify", new { token = "not-real-again" });
        Assert.Equal(HttpStatusCode.TooManyRequests, verifyThrottled.StatusCode);

        var resendThrottled = await client.PostAsJsonAsync("/api/auth/resend",
            new { email = $"shared-budget-{Guid.NewGuid():N}@example.invalid" });
        Assert.Equal(HttpStatusCode.TooManyRequests, resendThrottled.StatusCode);

        // Registration holds its own budget and keeps answering normally.
        var register = await client.PostAsJsonAsync("/api/auth/register",
            new { email = $"unaffected-{Guid.NewGuid():N}@example.invalid", password = "unaffected-password" });
        Assert.Equal(HttpStatusCode.Accepted, register.StatusCode);

        // The shared verification budget recovers on its own window.
        await Task.Delay(TimeSpan.FromSeconds(WindowSeconds + 2));

        var recovered = await client.PostAsJsonAsync("/api/auth/verify", new { token = "after-window" });
        Assert.Equal(HttpStatusCode.BadRequest, recovered.StatusCode);
    }

    [Fact]
    public async Task RegistrationHammering_ThrottlesOnlyRegistration_AndRecovers()
    {
        var client = await CreateThrottledClientAsync();

        for (var attempt = 1; attempt <= PermitLimit; attempt++)
        {
            var accepted = await client.PostAsJsonAsync("/api/auth/register",
                new { email = $"hammer-{attempt}-{Guid.NewGuid():N}@example.invalid", password = "hammer-password-1" });
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        }

        var throttled = await client.PostAsJsonAsync("/api/auth/register",
            new { email = $"hammer-x-{Guid.NewGuid():N}@example.invalid", password = "hammer-password-1" });
        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);

        // Verify shares the verification policy, not the registration one: unknown tokens get
        // their normal 400 refusal even while registration is throttled.
        var verify = await client.PostAsJsonAsync("/api/auth/verify", new { token = "not-a-real-token" });
        Assert.Equal(HttpStatusCode.BadRequest, verify.StatusCode);

        await Task.Delay(TimeSpan.FromSeconds(WindowSeconds + 2));

        var recovered = await client.PostAsJsonAsync("/api/auth/register",
            new { email = $"recovered-{Guid.NewGuid():N}@example.invalid", password = "recovered-password-1" });
        Assert.Equal(HttpStatusCode.Accepted, recovered.StatusCode);
    }
}
