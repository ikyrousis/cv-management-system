using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using CVManagement.Abstractions;
using CVManagement.DTOs;
using CVManagement.Extensions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Mvc.Testing;
using Testcontainers.MsSql;

namespace CVManagement.Tests.Integration;

/// Owns the SQL Server container for the whole test run and the API factory wired to it.
public sealed class SqlApiFixture : IAsyncLifetime
{
    private const string ConnectionStringKey = "ConnectionStrings__CVManagement";
    private const string EncryptionKey = "CvEncryption__Key";
    private const string EncryptionKeyId = "CvEncryption__KeyId";
    private const string SigningKey = "CvAuth__SigningKey";
    private const string BlindIndexKey = "CvBlindIndex__Key";
    private const string SessionPermitLimitKey = "RateLimit__SessionPermitLimit";
    private const string SessionWindowSecondsKey = "RateLimit__SessionWindowSeconds";
    private const string EmailHostKey = "Email__Host";
    private const string EmailPortKey = "Email__Port";
    private const string EmailFromKey = "Email__FromAddress";
    private const string EmailVerificationKey = "Email__VerificationUrl";
    private const string EmailResetKey = "Email__ResetUrl";

    /// Strong enough for the password rules; constant so every test can log the fixture account in.
    public const string FixturePassword = "integration-fixture-password";

    /// The fixture account's email: login is by address, and the digest behind it comes from the
    /// same seam the app uses.
    public const string FixtureEmail = "primary@cv.test";

    private MsSqlContainer? _sql;

    public ApiFactory Factory { get; private set; } = null!;

    /// The seeded account's id, so tests can query its row.
    public int FixtureUserId { get; private set; }

    /// The key material the API boots with, so a test can plant a value in a chosen stored format.
    public byte[] EncryptionKeyBytes { get; private set; } = [];

    /// The HMAC signing key the API boots with, so a test can forge tokens and prove rejection.
    public byte[] AuthSigningKeyBytes { get; private set; } = [];

    /// Raw ADO connection string for at-rest assertions that bypass the app.
    public string ConnectionString => _sql is null
        ? throw new InvalidOperationException("SQL Server container did not start; integration tests require Docker.")
        : new SqlConnectionStringBuilder(_sql.GetConnectionString()) { InitialCatalog = DatabaseName }.ConnectionString;

    /// A database the API creates for itself, as in the real stack, and not the container's master:
    /// EF Core turns READ_COMMITTED_SNAPSHOT on for a database it creates and master has it off, so
    /// there a read waits on another connection's open transaction where the real API does not.
    private const string DatabaseName = "CVManagementTests";

    public async Task InitializeAsync()
    {
        // No Docker fallback: StartAsync throws when the engine is missing, failing the tests loudly.
        _sql = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest")
            .Build();

        await _sql.StartAsync();

        // Program.cs reads config at startup, before factory hooks apply, so inject via environment.
        Environment.SetEnvironmentVariable(ConnectionStringKey, ConnectionString);
        EncryptionKeyBytes = RandomNumberGenerator.GetBytes(32);
        Environment.SetEnvironmentVariable(EncryptionKey, Convert.ToBase64String(EncryptionKeyBytes));
        Environment.SetEnvironmentVariable(EncryptionKeyId, "1");
        AuthSigningKeyBytes = RandomNumberGenerator.GetBytes(64);
        Environment.SetEnvironmentVariable(SigningKey, Convert.ToBase64String(AuthSigningKeyBytes));
        // A third independent secret; the startup guards reject any two keys that are byte-identical.
        Environment.SetEnvironmentVariable(BlindIndexKey, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        // The suite performs many logins from one address, so the main factory runs with the
        // throttle wide open; the rate-limit tests build their own factory with a tight window.
        Environment.SetEnvironmentVariable(SessionPermitLimitKey, "10000");
        Environment.SetEnvironmentVariable(SessionWindowSecondsKey, "60");
        // Wide per-concern budgets for the same reason; the rate-limit tests build their own
        // tight factory, and registration-heavy suites must not trip the shared defaults.
        // TestServer reports no peer IP at all, and the framework's attestation step passes
        // when there is no peer to attest - so trusting an explicit loopback entry makes the
        // forwarded headers behave as they do behind the real, configured nginx. The
        // no-proxy case builds its own factory without any entry, where Program registers no
        // middleware at all.
        Environment.SetEnvironmentVariable("TrustedProxy__Proxies__0", "127.0.0.1");
        Environment.SetEnvironmentVariable("RateLimit__LoginPermitLimit", "10000");
        Environment.SetEnvironmentVariable("RateLimit__LoginWindowSeconds", "60");
        Environment.SetEnvironmentVariable("RateLimit__LogoutPermitLimit", "10000");
        Environment.SetEnvironmentVariable("RateLimit__LogoutWindowSeconds", "60");
        Environment.SetEnvironmentVariable("RateLimit__RegisterPermitLimit", "10000");
        Environment.SetEnvironmentVariable("RateLimit__RegisterWindowSeconds", "60");
        Environment.SetEnvironmentVariable("RateLimit__VerifyPermitLimit", "10000");
        Environment.SetEnvironmentVariable("RateLimit__VerifyWindowSeconds", "60");
        Environment.SetEnvironmentVariable("RateLimit__RecoveryPermitLimit", "10000");
        Environment.SetEnvironmentVariable("RateLimit__RecoveryWindowSeconds", "60");
        Environment.SetEnvironmentVariable("RateLimit__TenantTokenLimit", "100000");
        // Zero keeps resend and forgot password deterministic in the integration tier; the cooldown
        // branches are covered in the unit tier with a fixed clock, and in AccountJobTests.
        Environment.SetEnvironmentVariable("Registration__ResendCooldownSeconds", "0");
        Environment.SetEnvironmentVariable("Recovery__ResetCooldownSeconds", "0");
        // Email delivery settings satisfy the startup guards. The host is never reachable:
        // smtp.invalid does not resolve. Every suite that registers or asserts on mail -
        // including the rate-limit facts, which drive real registrations - replaces
        // IEmailService with the recorder, so no integration test attempts a real send at all;
        // the queue and worker still run, and no test may depend on delivery succeeding. A host that
        // keeps the real transport tries to connect in the background and logs one warning.
        Environment.SetEnvironmentVariable(EmailHostKey, "smtp.invalid");
        Environment.SetEnvironmentVariable(EmailPortKey, "25");
        Environment.SetEnvironmentVariable(EmailFromKey, "noreply@example.invalid");
        Environment.SetEnvironmentVariable(EmailVerificationKey, "https://cv.example.invalid/verify-email");
        Environment.SetEnvironmentVariable(EmailResetKey, "https://cv.example.invalid/reset-password");

        Factory = new ApiFactory();

        // Seed the account every authenticated suite signs in as.
        await SeedAccountAsync(FixtureEmail, FixturePassword);
    }

    /// Inserts an account and its tenant directly into the store, hashing through the registered
    /// hasher and digesting through the seam. This is a store seed, not the registration flow:
    /// the endpoint-driven path lives in RegistrationTests. The verified and active flags are
    /// parameters so suites can build exactly the account state they assert on.
    public async Task<int> SeedAccountAsync(string email, string password, bool verified = true, bool active = true)
    {
        using var scope = Factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CVManagement.Data.ApplicationDbContext>();
        var blind = scope.ServiceProvider.GetRequiredService<CVManagement.Services.IEmailBlindIndex>();
        var hasher = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.IPasswordHasher<CVManagement.Entities.User>>();

        var identity = blind.Create(email);

        var tenant = new CVManagement.Entities.Tenant { CreatedAtUtc = DateTime.UtcNow };
        context.Tenants.Add(tenant);
        await context.SaveChangesAsync();

        var user = new CVManagement.Entities.User
        {
            TenantId = tenant.Id,
            Email = identity.Email,
            EmailLookupHash = identity.LookupHash,
            IsActive = active,
            IsEmailVerified = verified,
        };
        user.PasswordHash = hasher.HashPassword(user, password);
        context.Users.Add(user);
        await context.SaveChangesAsync();

        if (email == FixtureEmail)
        {
            FixtureUserId = user.Id;
        }

        return user.Id;
    }

    /// A scope as a request signed in for this tenant would have, for tests that use a repository or
    /// the context directly. Without it the query filters match nothing.
    public IServiceScope CreateTenantScope(int tenantId)
    {
        var scope = Factory.Services.CreateScope();
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ICurrentTenant.ClaimType, tenantId.ToString())], "test"));
        Assert.True(scope.ServiceProvider.GetRequiredService<CurrentTenant>().TrySet(caller));

        return scope;
    }

    public async Task DisposeAsync()
    {
        Factory.Dispose();

        if (_sql is not null)
        {
            await _sql.DisposeAsync();
        }

        Environment.SetEnvironmentVariable(ConnectionStringKey, null);
        Environment.SetEnvironmentVariable(EncryptionKey, null);
        Environment.SetEnvironmentVariable(EncryptionKeyId, null);
        Environment.SetEnvironmentVariable(SigningKey, null);
        Environment.SetEnvironmentVariable(BlindIndexKey, null);
        Environment.SetEnvironmentVariable(SessionPermitLimitKey, null);
        Environment.SetEnvironmentVariable(SessionWindowSecondsKey, null);
        foreach (var variable in new[]
        {
            "RateLimit__LoginPermitLimit", "RateLimit__LoginWindowSeconds",
            "RateLimit__LogoutPermitLimit", "RateLimit__LogoutWindowSeconds",
            "RateLimit__RegisterPermitLimit", "RateLimit__RegisterWindowSeconds",
            "RateLimit__VerifyPermitLimit", "RateLimit__VerifyWindowSeconds",
            "RateLimit__RecoveryPermitLimit", "RateLimit__RecoveryWindowSeconds",
            "RateLimit__TenantTokenLimit",
            "Registration__ResendCooldownSeconds", "Recovery__ResetCooldownSeconds",
        })
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
        Environment.SetEnvironmentVariable(EmailHostKey, null);
        Environment.SetEnvironmentVariable(EmailPortKey, null);
        Environment.SetEnvironmentVariable(EmailFromKey, null);
        Environment.SetEnvironmentVariable(EmailVerificationKey, null);
        Environment.SetEnvironmentVariable(EmailResetKey, null);
    }

    /// Waits for the background worker to create the account an accepted registration asked for, and
    /// returns its id. A test that skips this may pass only because the account does not exist yet.
    public async Task<int> WaitForAccountAsync(string email)
    {
        using var scope = Factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<CVManagement.Abstractions.IUserRepository>();
        var digest = scope.ServiceProvider.GetRequiredService<CVManagement.Services.IEmailBlindIndex>().ForLookup(email);

        for (var deadline = DateTime.UtcNow.AddSeconds(15); DateTime.UtcNow < deadline; await Task.Delay(25))
        {
            if (await users.GetByLookupHashAsync(digest) is { } user)
            {
                return user.Id;
            }
        }

        throw new TimeoutException("The registration worker did not create the account in time.");
    }

    /// A client authenticated as the fixture account; the standard client for every test.
    public async Task<HttpClient> CreateAuthenticatedClientAsync()
    {
        var token = await GetFixtureTokenAsync();
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// A client authenticated as an arbitrary account the caller has already seeded. One that follows
    /// redirects, the default, reads a whole request body before it sends any of it.
    public async Task<HttpClient> CreateUserClientAsync(
        string email, string password, WebApplicationFactoryClientOptions? options = null)
    {
        var response = await Factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { email, password });

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Login for '{email}' failed with {response.StatusCode}.");
        }

        var token = (await response.Content.ReadFromJsonAsync<TokenResponse>())!.Token;
        var client = Factory.CreateClient(options ?? new());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public async Task<string> GetFixtureTokenAsync()
    {
        // No token cache on purpose: a stale token could name an id that no longer exists after
        // suite cleanup. Signing in fresh costs one derivation per call and never goes stale.
        var response = await Factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { email = FixtureEmail, password = FixturePassword });

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Fixture login failed with {response.StatusCode}.");
        }

        return (await response.Content.ReadFromJsonAsync<TokenResponse>())!.Token;
    }
}

public sealed class ApiFactory : WebApplicationFactory<Program>
{
    // Every fixture client presents itself like the real frontend - an https base address (the deployed topology) and the configured Origin
    // header the cookie-carrying routes now demand. TestServer ignores the base scheme;
    // what matters is that CreateClient() everywhere speaks the new contract.
    protected override void ConfigureClient(HttpClient client)
    {
        base.ConfigureClient(client);
        client.BaseAddress = new Uri("https://localhost/");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "http://localhost:3000");
    }
}

/// Cookie plumbing for the integration tier: the refresh credential is invisible to page
/// script but fully visible to tests through the response headers, so sessions are carried
/// by hand - exactly what the old body-token flow did, on the new transport.
public static class AuthCookieTestKit
{
    public const string CookieName = "__Host-refresh-token";

    /// The credential the response just issued plus its Max-Age, or nulls when no cookie
    /// was set. Raw Set-Cookie strings stay inspectable for the attribute facts.
    public static (string? Value, TimeSpan? MaxAge) Read(HttpResponseMessage response)
    {
        string? value = null;
        TimeSpan? maxAge = null;

        if (response.Headers.TryGetValues("Set-Cookie", out var values))
        {
            foreach (var raw in values)
            {
                if (!raw.StartsWith(CookieName + "=", StringComparison.Ordinal))
                {
                    continue;
                }

                var parts = raw.Split(';');
                value = parts[0][(CookieName.Length + 1)..];
                foreach (var attribute in parts[1..])
                {
                    var trimmed = attribute.Trim().ToLowerInvariant();
                    if (trimmed.StartsWith("max-age=", StringComparison.Ordinal) &&
                        int.TryParse(trimmed["max-age=".Length..], out var seconds))
                    {
                        maxAge = TimeSpan.FromSeconds(seconds);
                    }
                }
            }
        }

        return (value, maxAge);
    }

    public static HttpClient Attach(HttpClient client, string credential)
    {
        client.DefaultRequestHeaders.Remove("Cookie");
        client.DefaultRequestHeaders.Add("Cookie", $"{CookieName}={credential}");
        return client;
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SqlApiCollection : ICollectionFixture<SqlApiFixture>
{
    public const string Name = "SQL API";
}
