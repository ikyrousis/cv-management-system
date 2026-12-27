using System.Net;
using System.Net.Http.Json;
using CVManagement.Abstractions;
using CVManagement.DTOs;
using CVManagement.Tests.Doubles;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CVManagement.Tests.Integration;

/// Per-concern throttling on the anonymous auth surface. A dedicated factory runs every policy
/// with a tight budget (2 attempts per 2-second window) while the suite's main factory stays wide
/// open, so these tests observe real rejections without poisoning the login and registration
/// flows every other test depends on. The contracts: each concern answers 429 independently,
/// one exhausted flow cannot drain another's budget, and each policy recovers on its own fixed
/// window. Logout counts only callers without a valid access token, pinned below. The recorder is attached so the
/// registrations driven here never touch a real transport.
[Collection(SqlApiCollection.Name)]
public sealed class RateLimitTests
{
    private const int PermitLimit = 2;
    private const int WindowSeconds = 2;

    private static readonly string[] TightVariables =
    [
        "RateLimit__SessionPermitLimit", "RateLimit__SessionWindowSeconds",
        "RateLimit__LoginPermitLimit", "RateLimit__LoginWindowSeconds",
        "RateLimit__LogoutPermitLimit", "RateLimit__LogoutWindowSeconds",
        "RateLimit__RegisterPermitLimit", "RateLimit__RegisterWindowSeconds",
        "RateLimit__VerifyPermitLimit", "RateLimit__VerifyWindowSeconds",
        "RateLimit__RecoveryPermitLimit", "RateLimit__RecoveryWindowSeconds",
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
            // The recorder is attached so no registration here attempts a real send.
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
                new { email = SqlApiFixture.FixtureEmail, password = "wrong-password" });
            Assert.Equal(HttpStatusCode.Unauthorized, within.StatusCode);
        }

        // The counter follows the source address, not the address tried: another guess is still 429.
        var throttled = await client.PostAsJsonAsync("/api/auth/login",
            new { email = "other-user@example.invalid", password = "wrong-password" });
        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);

        // Other policies still have their own budgets: registration answers normally.
        var register = await client.PostAsJsonAsync("/api/auth/register",
            new { email = $"unaffected-{Guid.NewGuid():N}@example.invalid", password = "unaffected-password" });
        Assert.Equal(HttpStatusCode.Accepted, register.StatusCode);

        // The recovery window is per policy and fixed: once it passes, login works again.
        await Task.Delay(TimeSpan.FromSeconds(WindowSeconds + 2));

        var recovered = await client.PostAsJsonAsync("/api/auth/login",
            new { email = SqlApiFixture.FixtureEmail, password = "wrong-password" });
        Assert.Equal(HttpStatusCode.Unauthorized, recovered.StatusCode);

        // Throttling covers the auth surface only; the rest of the API is not slowed by it.
        var health = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    [Theory]
    [InlineData("/api/auth/login", null, "/api/auth/login")]
    [InlineData("/api/auth/login", "https://evil.example", "/api/auth/login")]
    [InlineData("/api/auth/reactivate", null, "/api/auth/login")]
    [InlineData("/api/auth/reactivate", "https://evil.example", "/api/auth/login")]
    [InlineData("/api/auth/refresh", null, "/api/auth/refresh")]
    [InlineData("/api/auth/refresh", "https://evil.example", "/api/auth/refresh")]
    [InlineData("/api/auth/logout", null, "/api/auth/logout")]
    [InlineData("/api/auth/logout", "https://evil.example", "/api/auth/logout")]
    public async Task RequestsRefusedByTheOriginCheck_SpendNoBudget(string path, string? origin, string budgetOf)
    {
        var client = await CreateThrottledClientAsync();

        Task<HttpResponseMessage> SendAsync(string to, string? from)
        {
            client.DefaultRequestHeaders.Remove("Origin");
            if (from is not null)
            {
                client.DefaultRequestHeaders.TryAddWithoutValidation("Origin", from);
            }

            return client.PostAsJsonAsync(to, new { email = SqlApiFixture.FixtureEmail, password = "wrong-password" });
        }

        // More refusals than the budget holds: behind the limiter, the last would answer 429.
        for (var attempt = 1; attempt <= PermitLimit + 1; attempt++)
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(path, origin)).StatusCode);
        }

        // The real frontend, from the same address, still has every attempt of the budget that route spends.
        for (var attempt = 1; attempt <= PermitLimit; attempt++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(budgetOf, "http://localhost:3000")).StatusCode);
        }
    }

    [Theory]
    [InlineData("/api/auth/register", null, "/api/auth/register")]
    [InlineData("/api/auth/register", "https://evil.example", "/api/auth/register")]
    [InlineData("/api/auth/verify", null, "/api/auth/verify")]
    [InlineData("/api/auth/verify", "https://evil.example", "/api/auth/verify")]
    [InlineData("/api/auth/resend", null, "/api/auth/verify")]
    [InlineData("/api/auth/resend", "https://evil.example", "/api/auth/verify")]
    [InlineData("/api/auth/forgot-password", null, "/api/auth/reset-password")]
    [InlineData("/api/auth/forgot-password", "https://evil.example", "/api/auth/reset-password")]
    [InlineData("/api/auth/reset-password", null, "/api/auth/forgot-password")]
    [InlineData("/api/auth/reset-password", "https://evil.example", "/api/auth/forgot-password")]
    public async Task ForeignPages_CannotSpendTheRegistrationVerificationOrRecoveryBudget(
        string path, string? origin, string budgetOf)
    {
        var client = await CreateThrottledClientAsync();

        void PresentAs(string? from)
        {
            client.DefaultRequestHeaders.Remove("Origin");
            if (from is not null)
            {
                client.DefaultRequestHeaders.TryAddWithoutValidation("Origin", from);
            }
        }

        // The one kind of POST a page can send to another site without asking first: no JSON.
        PresentAs(origin);
        var foreign = new List<HttpStatusCode>();
        for (var attempt = 1; attempt <= PermitLimit + 1; attempt++)
        {
            foreign.Add((await client.PostAsync(path, new StringContent("x"))).StatusCode);
        }

        // The real frontend, from the same address: an empty body is refused as invalid, not throttled.
        PresentAs("http://localhost:3000");
        var own = new List<HttpStatusCode>();
        for (var attempt = 1; attempt <= PermitLimit; attempt++)
        {
            own.Add((await client.PostAsJsonAsync(budgetOf, new { })).StatusCode);
        }

        Assert.All(own, status => Assert.Equal(HttpStatusCode.BadRequest, status));
        Assert.All(foreign, status => Assert.Equal(HttpStatusCode.Forbidden, status));
    }

    [Fact]
    public async Task ABlankRetiredKey_AsComposePassesIt_DoesNotStopStartup()
    {
        const string Retired = "RateLimit__AuthPermitLimit";
        var previous = Environment.GetEnvironmentVariable(Retired);
        try
        {
            Environment.SetEnvironmentVariable(Retired, string.Empty);
            using var factory = _fixture.Factory.WithWebHostBuilder(builder => builder.UseEnvironment("Development"));

            Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().GetAsync("/health")).StatusCode);
            Assert.Equal(string.Empty,
                factory.Services.GetRequiredService<IConfiguration>()["RateLimit:AuthPermitLimit"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(Retired, previous);
        }
    }

    [Fact]
    public async Task RefreshCarriesTheSessionBudget_IndependentOfLogin_AndRecovers()
    {
        var client = await CreateThrottledClientAsync();

        // The session policy covers refresh: exhausting it is
        // visible on refresh itself, and login keeps its separate allowance.
        for (var attempt = 1; attempt <= PermitLimit; attempt++)
        {
            var within = await client.PostAsync("/api/auth/refresh", null);
            Assert.Equal(HttpStatusCode.Unauthorized, within.StatusCode);
        }

        var throttled = await client.PostAsync("/api/auth/refresh", null);
        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);

        var login = await client.PostAsJsonAsync("/api/auth/login",
            new { email = SqlApiFixture.FixtureEmail, password = SqlApiFixture.FixturePassword });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        await Task.Delay(TimeSpan.FromSeconds(WindowSeconds + 2));

        var recovered = await client.PostAsync("/api/auth/refresh", null);
        Assert.Equal(HttpStatusCode.Unauthorized, recovered.StatusCode);
    }

    [Fact]
    public async Task ExhaustedSessionBudget_LeavesLoginWorking_AndNeverAnswersLogoutFourTwentyNine()
    {
        var client = await CreateThrottledClientAsync();

        // Spend the whole session budget on refresh calls.
        for (var attempt = 1; attempt <= PermitLimit; attempt++)
        {
            await client.PostAsync("/api/auth/refresh", null);
        }

        var refreshThrottled = await client.PostAsync("/api/auth/refresh", null);
        Assert.Equal(HttpStatusCode.TooManyRequests, refreshThrottled.StatusCode);

        // Login runs on its own budget: a spent session budget must not lock anyone out.
        var login = await client.PostAsJsonAsync("/api/auth/login",
            new { email = SqlApiFixture.FixtureEmail, password = SqlApiFixture.FixturePassword });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        // With the session budget still spent, ending a session is never a 429 - it answers its
        // normal success here.
        var token = (await login.Content.ReadFromJsonAsync<TokenResponse>())!.Token;
        var logout = await AuthenticatedCallAsync(client, token, "/api/auth/logout");
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
    }

    [Fact]
    public async Task AnonymousLogout_HasItsOwnBudget_AndASignedInLogoutIsNeverRefused()
    {
        var client = await CreateThrottledClientAsync();
        var login = await client.PostAsJsonAsync("/api/auth/login",
            new { email = SqlApiFixture.FixtureEmail, password = SqlApiFixture.FixturePassword });
        var token = (await login.Content.ReadFromJsonAsync<TokenResponse>())!.Token;

        // A bearer header that is not a valid token counts as no token at all.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/auth/logout", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await AuthenticatedCallAsync(client, "forged", "/api/auth/logout")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.PostAsync("/api/auth/logout", null)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await AuthenticatedCallAsync(client, "forged", "/api/auth/logout")).StatusCode);

        // Same address, budget spent: the holder of a session can still end it, every time.
        for (var attempt = 1; attempt <= PermitLimit + 1; attempt++)
        {
            Assert.Equal(HttpStatusCode.NoContent, (await AuthenticatedCallAsync(client, token, "/api/auth/logout")).StatusCode);
        }

        // And the refusals spent nobody else's budget.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/auth/refresh", null)).StatusCode);
    }

    private static async Task<HttpResponseMessage> AuthenticatedCallAsync(
        HttpClient client, string token, string path)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        return await client.SendAsync(request);
    }

    [Fact]
    public async Task ExhaustedLoginBudget_LeavesRefreshWorking()
    {
        var client = await CreateThrottledClientAsync();

        for (var attempt = 1; attempt <= PermitLimit; attempt++)
        {
            await client.PostAsJsonAsync("/api/auth/login",
                new { email = SqlApiFixture.FixtureEmail, password = "wrong-password" });
        }

        var loginThrottled = await client.PostAsJsonAsync("/api/auth/login",
            new { email = SqlApiFixture.FixtureEmail, password = "wrong-password" });
        Assert.Equal(HttpStatusCode.TooManyRequests, loginThrottled.StatusCode);

        // The session budget is untouched: refresh still answers with its own outcome.
        var refresh = await client.PostAsync("/api/auth/refresh", null);
        Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);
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
            new { email = $"own-budget-{Guid.NewGuid():N}@example.invalid", password = "own-budget-password" });
        Assert.Equal(HttpStatusCode.Accepted, register.StatusCode);

        await Task.Delay(TimeSpan.FromSeconds(WindowSeconds + 2));

        var recovered = await client.PostAsJsonAsync("/api/auth/verify", new { token = "after-window" });
        Assert.Equal(HttpStatusCode.BadRequest, recovered.StatusCode);
    }

    [Fact]
    public async Task ForgotAndResetPassword_ShareOneBudget_ApartFromTheOthers_AndRecover()
    {
        var client = await CreateThrottledClientAsync();
        async Task<HttpStatusCode> ForgotAsync() => (await client.PostAsJsonAsync("/api/auth/forgot-password",
            new { email = $"recovery-{Guid.NewGuid():N}@example.invalid" })).StatusCode;
        async Task<HttpStatusCode> ResetAsync() => (await client.PostAsJsonAsync("/api/auth/reset-password",
            new { token = "not-a-real-token", newPassword = "a-new-password-1" })).StatusCode;

        Assert.Equal(HttpStatusCode.Accepted, await ForgotAsync());
        Assert.Equal(HttpStatusCode.BadRequest, await ResetAsync());
        // Another address each time: the budget follows the source, not the account.
        Assert.Equal(HttpStatusCode.TooManyRequests, await ForgotAsync());
        Assert.Equal(HttpStatusCode.TooManyRequests, await ResetAsync());

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/auth/login",
            new { email = SqlApiFixture.FixtureEmail, password = "wrong-password" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/auth/verify", new { token = "not-real" })).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("/api/auth/register",
            new { email = $"beside-recovery-{Guid.NewGuid():N}@example.invalid", password = "own-budget-password" })).StatusCode);

        await Task.Delay(TimeSpan.FromSeconds(WindowSeconds + 2));
        Assert.Equal(HttpStatusCode.Accepted, await ForgotAsync());
    }

    [Fact]
    public async Task WrongCurrentPasswords_OnAPasswordChange_SpendTheLoginBudget()
    {
        var client = await CreateThrottledClientAsync();
        var token = await _fixture.GetFixtureTokenAsync();
        async Task<HttpStatusCode> GuessAsync()
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/change-password")
            {
                Content = JsonContent.Create(new { currentPassword = "wrong-password", newPassword = "a-new-password-1" }),
            };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            return (await client.SendAsync(request)).StatusCode;
        }

        Assert.Equal(HttpStatusCode.BadRequest, await GuessAsync());
        Assert.Equal(HttpStatusCode.BadRequest, await GuessAsync());
        Assert.Equal(HttpStatusCode.TooManyRequests, await GuessAsync());
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.PostAsJsonAsync("/api/auth/login",
            new { email = SqlApiFixture.FixtureEmail, password = SqlApiFixture.FixturePassword })).StatusCode);
    }
}
