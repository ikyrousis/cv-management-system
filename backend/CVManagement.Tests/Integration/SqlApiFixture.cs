using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using CVManagement.DTOs;
using Microsoft.AspNetCore.Mvc.Testing;
using Testcontainers.MsSql;

namespace CVManagement.Tests.Integration;

/// Owns the SQL Server container for the whole test run and the API factory wired to it.
public sealed class SqlApiFixture : IAsyncLifetime
{
    private const string ConnectionStringKey = "ConnectionStrings__CVManagement";
    private const string EncryptionKey = "CvEncryption__Key";
    private const string SigningKey = "CvAuth__SigningKey";
    private const string BlindIndexKey = "CvBlindIndex__Key";
    private const string AuthPermitLimitKey = "RateLimit__AuthPermitLimit";
    private const string AuthWindowSecondsKey = "RateLimit__AuthWindowSeconds";
    private const string EmailHostKey = "Email__Host";
    private const string EmailPortKey = "Email__Port";
    private const string EmailFromKey = "Email__FromAddress";
    private const string EmailVerificationKey = "Email__VerificationUrl";
    private const string EmailResetKey = "Email__ResetUrl";

    /// Strong enough for the password rules; constant so every test can log the admin in.
    public const string AdminPassword = "integration-admin-password";

    private MsSqlContainer? _sql;

    public ApiFactory Factory { get; private set; } = null!;

    /// The key material the API boots with, so a test can plant a value in a chosen stored format.
    public byte[] EncryptionKeyBytes { get; private set; } = [];

    /// The HMAC signing key the API boots with, so a test can forge tokens and prove rejection.
    public byte[] AuthSigningKeyBytes { get; private set; } = [];

    /// Raw ADO connection string for at-rest assertions that bypass the app.
    public string ConnectionString => _sql is null
        ? throw new InvalidOperationException("SQL Server container did not start; integration tests require Docker.")
        : _sql.GetConnectionString();

    public async Task InitializeAsync()
    {
        // No Docker fallback: StartAsync throws when the engine is missing, failing the tests loudly.
        _sql = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest")
            .Build();

        await _sql.StartAsync();

        // Program.cs reads config at startup, before factory hooks apply, so inject via environment.
        Environment.SetEnvironmentVariable(ConnectionStringKey, _sql.GetConnectionString());
        EncryptionKeyBytes = RandomNumberGenerator.GetBytes(32);
        Environment.SetEnvironmentVariable(EncryptionKey, Convert.ToBase64String(EncryptionKeyBytes));
        AuthSigningKeyBytes = RandomNumberGenerator.GetBytes(64);
        Environment.SetEnvironmentVariable(SigningKey, Convert.ToBase64String(AuthSigningKeyBytes));
        // A third independent secret; the startup guards reject any two keys that are byte-identical.
        Environment.SetEnvironmentVariable(BlindIndexKey, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        // The suite performs many logins from one address, so the main factory runs with the
        // throttle wide open; the rate-limit tests build their own factory with a tight window.
        Environment.SetEnvironmentVariable(AuthPermitLimitKey, "10000");
        Environment.SetEnvironmentVariable(AuthWindowSecondsKey, "60");
        // Wide per-concern budgets for the same reason; the rate-limit tests build their own
        // tight factory, and registration-heavy suites must not trip the shared defaults.
        Environment.SetEnvironmentVariable("RateLimit__LoginPermitLimit", "10000");
        Environment.SetEnvironmentVariable("RateLimit__LoginWindowSeconds", "60");
        Environment.SetEnvironmentVariable("RateLimit__RegisterPermitLimit", "10000");
        Environment.SetEnvironmentVariable("RateLimit__RegisterWindowSeconds", "60");
        Environment.SetEnvironmentVariable("RateLimit__VerifyPermitLimit", "10000");
        Environment.SetEnvironmentVariable("RateLimit__VerifyWindowSeconds", "60");
        Environment.SetEnvironmentVariable("RateLimit__RecoveryPermitLimit", "10000");
        Environment.SetEnvironmentVariable("RateLimit__RecoveryWindowSeconds", "60");
        Environment.SetEnvironmentVariable("Registration__VerificationTokenLifetimeMinutes", "15");
        // Zero keeps resend deterministic in the integration tier; the cooldown branch is
        // covered in the unit tier with a fixed clock.
        Environment.SetEnvironmentVariable("Registration__ResendCooldownSeconds", "0");
        // Email delivery settings satisfy the startup guards. The host is never reachable:
        // smtp.invalid does not resolve, and every suite that asserts on mail replaces
        // IEmailService with the recorder. The suites that do NOT replace it (the rate-limit
        // facts that drive real registrations) send through the production sender, the connect
        // fails, and the service swallows it after one warning - which is exactly why no test
        // may depend on delivery succeeding.
        Environment.SetEnvironmentVariable(EmailHostKey, "smtp.invalid");
        Environment.SetEnvironmentVariable(EmailPortKey, "25");
        Environment.SetEnvironmentVariable(EmailFromKey, "noreply@example.invalid");
        Environment.SetEnvironmentVariable(EmailVerificationKey, "https://cv.example.invalid/verify-email");
        Environment.SetEnvironmentVariable(EmailResetKey, "https://cv.example.invalid/reset-password");

        Factory = new ApiFactory();

        // The first and only bootstrap: creates the admin account every authenticated test uses.
        var bootstrapClient = Factory.CreateClient();
        var bootstrapResponse = await bootstrapClient.PostAsJsonAsync("/api/auth/bootstrap",
            new { username = "admin", password = AdminPassword });

        if (!bootstrapResponse.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Bootstrap failed with {bootstrapResponse.StatusCode}; the authenticated tests cannot proceed.");
        }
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
        Environment.SetEnvironmentVariable(SigningKey, null);
        Environment.SetEnvironmentVariable(BlindIndexKey, null);
        Environment.SetEnvironmentVariable(AuthPermitLimitKey, null);
        Environment.SetEnvironmentVariable(AuthWindowSecondsKey, null);
        foreach (var variable in new[]
        {
            "RateLimit__LoginPermitLimit", "RateLimit__LoginWindowSeconds",
            "RateLimit__RegisterPermitLimit", "RateLimit__RegisterWindowSeconds",
            "RateLimit__VerifyPermitLimit", "RateLimit__VerifyWindowSeconds",
            "RateLimit__RecoveryPermitLimit", "RateLimit__RecoveryWindowSeconds",
            "Registration__VerificationTokenLifetimeMinutes", "Registration__ResendCooldownSeconds",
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

    /// A client authenticated as the bootstrapped admin; the standard client for every test.
    public async Task<HttpClient> CreateAuthenticatedClientAsync()
    {
        var token = await GetAdminTokenAsync();
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// A client authenticated as an arbitrary non-admin account, for role-boundary tests.
    public async Task<HttpClient> CreateUserClientAsync(string username, string password)
    {
        var response = await Factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { username, password });

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Login for '{username}' failed with {response.StatusCode}.");
        }

        var token = (await response.Content.ReadFromJsonAsync<TokenResponse>())!.Token;
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public async Task<string> GetAdminTokenAsync()
    {
        // No token cache on purpose: the concurrent-bootstrap test wipes and re-creates the admin
        // account, and a cached token would then name a user id that no longer exists. Signing in
        // fresh costs one derivation per call and never goes stale.
        var response = await Factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { username = "admin", password = AdminPassword });

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Admin login failed with {response.StatusCode}.");
        }

        return (await response.Content.ReadFromJsonAsync<TokenResponse>())!.Token;
    }
}

public sealed class ApiFactory : WebApplicationFactory<Program>;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SqlApiCollection : ICollectionFixture<SqlApiFixture>
{
    public const string Name = "SQL API";
}
