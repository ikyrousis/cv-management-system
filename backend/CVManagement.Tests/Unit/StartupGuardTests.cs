using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace CVManagement.Tests.Unit;

/// The configuration guards fire before the database initializer, so this whole class runs with no
/// container: it sets configuration through process-global environment variables, boots the real entry
/// point through an in-memory factory, and asserts the failure message. A malformed connection string is
/// the exception, because UseEncryptedSqlServer only hands the string to UseSqlServer inside the options
/// callback, so that one fails when the context is first created inside the initializer rather than at
/// a configuration guard. Because environment variables are process-global, the collection disables
/// parallelization so its mutations cannot reach a suite running alongside it. The allowed-origin
/// list behind the Origin check is driven through its numbered elements: an origin that has no scheme or
/// carries a trailing slash fails startup, while a blank one is dropped and fails startup only when no
/// other origin is left.
[CollectionDefinition(StartupGuardCollection.Name, DisableParallelization = true)]
public sealed class StartupGuardCollection
{
    public const string Name = "Startup guards";
}

[Collection(StartupGuardCollection.Name)]
public sealed class StartupGuardTests
{
    private const string ConnectionEnv = "ConnectionStrings__CVManagement";
    private const string EncryptionEnv = "CvEncryption__Key";
    private const string EncryptionIdEnv = "CvEncryption__KeyId";
    private const string PreviousKeyEnv = "CvEncryption__PreviousKey";
    private const string PreviousIdEnv = "CvEncryption__PreviousKeyId";
    private const string SigningEnv = "CvAuth__SigningKey";
    private const string BlindEnv = "CvBlindIndex__Key";
    private const string CorsOrigin0Env = "Cors__AllowedOrigins__0";
    private const string CorsOrigin1Env = "Cors__AllowedOrigins__1";
    private const string AllowedHostsEnv = "AllowedHosts";
    private const string EmailHostEnv = "Email__Host";
    private const string EmailPortEnv = "Email__Port";
    private const string EmailFromEnv = "Email__FromAddress";
    private const string EmailVerificationEnv = "Email__VerificationUrl";
    private const string EmailResetEnv = "Email__ResetUrl";
    private const string EmailUserEnv = "Email__Username";
    private const string EmailPassEnv = "Email__Password";
    private const string EmailTlsEnv = "Email__RequireTls";

    /// A syntactically valid but unreachable connection string: it satisfies the presence guard and
    /// lets a targeted guard deeper in startup be reached without any listener to connect to.
    private const string ValidConnection =
        "Server=localhost,1433;Database=guardprobe;User Id=sa;Password=GuardProbe1Pass;TrustServerCertificate=True";

    // Three distinct 32-byte keys, fixed so each test reaches exactly one guard deterministically.
    private static readonly string EncryptionKey = Base64Key(1);
    private static readonly string SigningKey = Base64Key(2);
    private static readonly string BlindKey = Base64Key(3);

    private static string Base64Key(byte seed)
    {
        var bytes = new byte[32];
        bytes[0] = seed;
        return Convert.ToBase64String(bytes);
    }

    // ---- Blind-index key ----

    [Fact]
    public void Startup_WithoutABlindIndexKey_FailsLoudly()
    {
        using var env = Baseline().Set(BlindEnv, null);

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("CvBlindIndex:Key", failure!.ToString());
    }

    [Fact]
    public void Startup_WithANonBase64BlindIndexKey_FailsWithoutEchoingIt()
    {
        const string notBase64 = "@@@not-a-valid-key@@@";
        using var env = Baseline().Set(BlindEnv, notBase64);

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("base64-encoded", failure!.ToString());
        Assert.DoesNotContain(notBase64, failure.ToString());
    }

    [Fact]
    public void Startup_WithAWrongLengthBlindIndexKey_Fails()
    {
        var shortKey = Convert.ToBase64String(new byte[16]);
        using var env = Baseline().Set(BlindEnv, shortKey);

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("exactly 32 bytes", failure!.ToString());
        Assert.DoesNotContain(shortKey, failure.ToString());
    }

    [Fact]
    public void Startup_WithTheBlindIndexKeyEqualToTheEncryptionKey_Fails()
    {
        // The blind key reusing the encryption value would let anyone holding an email digest also
        // decrypt the stored address, so startup refuses it.
        using var env = Baseline().Set(BlindEnv, EncryptionKey);

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("must differ from CvEncryption:Key", failure!.ToString());
        Assert.DoesNotContain(EncryptionKey, failure.ToString());
    }

    [Fact]
    public void Startup_WithTheBlindIndexKeyEqualToTheSigningKey_Fails()
    {
        using var env = Baseline().Set(BlindEnv, SigningKey);

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("must differ from CvAuth:SigningKey", failure!.ToString());
        Assert.DoesNotContain(SigningKey, failure.ToString());
    }

    // ---- Connection string, encryption key and signing key ----

    [Fact]
    public void Startup_WithAWrongLengthEncryptionKey_Fails()
    {
        var shortKey = Convert.ToBase64String(new byte[16]);
        using var env = Baseline().Set(EncryptionEnv, shortKey);

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("CvEncryption:Key must decode to exactly 32 bytes", failure!.ToString());
        Assert.DoesNotContain(shortKey, failure.ToString());
    }

    [Fact]
    public void Startup_WithoutAConnectionString_FailsLoudly()
    {
        using var env = Baseline().Set(ConnectionEnv, null);

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("Connection string 'CVManagement'", failure!.ToString());
    }

    [Fact]
    public void Startup_WithoutAnEncryptionKey_FailsLoudly()
    {
        using var env = Baseline().Set(EncryptionEnv, null);

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("'CvEncryption:Key' is not configured", failure!.ToString());
    }

    [Fact]
    public void Startup_WithANonBase64EncryptionKey_FailsWithoutEchoingIt()
    {
        const string notBase64 = "%%%not a base64 value%%%";
        using var env = Baseline().Set(EncryptionEnv, notBase64);

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("CvEncryption:Key must be a base64-encoded", failure!.ToString());
        Assert.DoesNotContain(notBase64, failure.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("256")]
    [InlineData("-1")]
    [InlineData("one")]
    public void Startup_WithoutAUsableEncryptionKeyId_Fails(string? id)
    {
        using var env = Baseline().Set(EncryptionIdEnv, id);

        Assert.Contains("CvEncryption:KeyId must be a number from 1 to 255", AttemptStartup()?.ToString());
    }

    public static TheoryData<string?, string?, string> UnusablePreviousKeys => new()
    {
        { Base64Key(4), null, "must be set together" },
        { null, "1", "must be set together" },
        { Base64Key(4), "2", "PreviousKeyId must differ from CvEncryption:KeyId" },
        { Base64Key(4), "0", "PreviousKeyId must be a number from 1 to 255" },
        { EncryptionKey, "1", "PreviousKey must differ from CvEncryption:Key" },
        { Convert.ToBase64String(new byte[16]), "1", "PreviousKey must decode to exactly 32 bytes" },
        { "@@@not-a-key@@@", "1", "PreviousKey must be a base64-encoded" },
        { SigningKey, "1", "CvAuth:SigningKey must differ from CvEncryption:Key and CvEncryption:PreviousKey" },
        { BlindKey, "1", "CvBlindIndex:Key must differ from CvEncryption:Key and CvEncryption:PreviousKey" },
    };

    [Theory]
    [MemberData(nameof(UnusablePreviousKeys))]
    public void Startup_WithAnUnusablePreviousKey_FailsWithoutEchoingIt(string? key, string? id, string expected)
    {
        using var env = Baseline().Set(PreviousKeyEnv, key).Set(PreviousIdEnv, id);

        var failure = AttemptStartup()?.ToString();

        Assert.Contains(expected, failure);
        Assert.True(key is null || !failure!.Contains(key));
    }

    [Fact]
    public void Startup_WithoutASigningKey_FailsLoudly()
    {
        using var env = Baseline().Set(SigningEnv, null);

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("'CvAuth:SigningKey' is not configured", failure!.ToString());
    }

    [Fact]
    public void Startup_WithANonBase64SigningKey_FailsWithoutEchoingIt()
    {
        const string notBase64 = "@@@not a base64 value@@@";
        using var env = Baseline().Set(SigningEnv, notBase64);

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("CvAuth:SigningKey must be a base64-encoded key", failure!.ToString());
        Assert.DoesNotContain(notBase64, failure.ToString());
    }

    [Fact]
    public void Startup_WithAnUndersizedSigningKey_FailsWithoutEchoingTheKey()
    {
        var shortKey = Convert.ToBase64String(new byte[8]);
        using var env = Baseline().Set(SigningEnv, shortKey);

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("at least 32 bytes", failure!.ToString());
        Assert.DoesNotContain(shortKey, failure.ToString());
    }

    [Fact]
    public void Startup_WithAMalformedConnectionString_FailsFastWithoutLeakingThePassword()
    {
        const string malformed =
            "Server=localhost,1433;Database=x;User Id=sa;Password=SuperSecret123;NotAKeyword=True";
        using var env = Baseline().Set(ConnectionEnv, malformed);

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.DoesNotContain("SuperSecret123", failure!.ToString());
    }

    [Fact]
    public void Startup_WithTheSameKeyForBothPurposes_Fails()
    {
        using var env = Baseline().Set(SigningEnv, EncryptionKey);

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("must differ", failure!.ToString());
    }

    // ---- Auth options beyond the key material ----

    [Fact]
    public void Startup_WithAnEmptyIssuer_FailsLoudly()
    {
        // Whitespace overrides the appsettings.json value: an empty environment value removes the
        // variable on Windows, which would leave the configured issuer standing and skip this guard.
        using var env = Baseline().Set("CvAuth__Issuer", "   ");

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("CvAuth:Issuer", failure!.ToString());
    }

    [Fact]
    public void Startup_WithAnEmptyAudience_FailsLoudly()
    {
        using var env = Baseline().Set("CvAuth__Audience", "   ");

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("CvAuth:Audience", failure!.ToString());
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public void Startup_WithAnAccessTokenLifetimeBelowOneMinute_Fails(string minutes)
    {
        using var env = Baseline().Set("CvAuth__AccessTokenLifetimeMinutes", minutes);

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("CvAuth:AccessTokenLifetimeMinutes", failure!.ToString());
    }

    [Fact]
    public void Startup_WithARefreshLifetimeBelowOneDay_Fails()
    {
        using var env = Baseline().Set("CvAuth__RefreshTokenLifetimeDays", "0");

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("CvAuth:RefreshTokenLifetimeDays", failure!.ToString());
    }

    [Theory]
    [InlineData("0")]
    [InlineData("6")] // one day short of the default refresh lifetime
    public void Startup_WithASessionCapBelowTheRefreshLifetime_Fails(string days)
    {
        using var env = Baseline().Set("CvAuth__SessionLifetimeDays", days);

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("CvAuth:SessionLifetimeDays", failure!.ToString());
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("61")]
    public void Startup_WithARefreshGraceOutsideItsLimits_Fails(string seconds)
    {
        using var env = Baseline().Set("CvAuth__RefreshGraceSeconds", seconds);

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("CvAuth:RefreshGraceSeconds", failure!.ToString());
    }

    // ---- Allowed origins ----

    [Fact]
    public void Startup_WithEveryConfiguredOriginBlank_FailsAsUnconfigured()
    {
        // Whitespace rather than an empty string: on Windows an empty value removes the variable, which
        // would leave the origin of appsettings.Development.json in place and never reach this guard.
        using var env = Baseline().Set(CorsOrigin0Env, "   ").Set(CorsOrigin1Env, "   ");

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("No allowed frontend origins configured", failure!.ToString());
    }

    [Fact]
    public void Startup_InProduction_WithoutAnOrigin_Fails()
    {
        using var env = Baseline().Set(CorsOrigin0Env, null).Set(CorsOrigin1Env, null).Set(AllowedHostsEnv, "cv.example.com");

        Assert.Contains("No allowed frontend origins configured", AttemptStartup("Production")?.ToString());
    }

    [Fact]
    public void Startup_InProduction_WithoutAllowedHosts_Fails()
    {
        using var env = Baseline().Set(CorsOrigin0Env, "https://cv.example.com").Set(AllowedHostsEnv, null);

        Assert.Contains("No allowed host names configured", AttemptStartup("Production")?.ToString());
    }

    [Theory]
    [InlineData("*")]
    [InlineData("localhost:3000")]
    public void Startup_WithAnUnusableAllowedHost_Fails(string setting)
    {
        using var env = Baseline().Set(AllowedHostsEnv, setting);

        Assert.Contains("Every entry in 'AllowedHosts' must be a host name", AttemptStartup()?.ToString());
    }

    [Fact]
    public void Startup_WithAnOriginThatHasNoScheme_FailsBeforeTheHostRuns()
    {
        using var env = Baseline().Set(CorsOrigin0Env, "cv.example.com");

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("absolute http or https", failure!.ToString());
    }

    [Fact]
    public void Startup_WithAnOriginThatHasATrailingSlash_Fails()
    {
        using var env = Baseline().Set(CorsOrigin0Env, "https://cv.example.com/");

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("absolute http or https", failure!.ToString());
    }

    // ---- Email delivery settings ----

    [Fact]
    public void Startup_WithAnUnparseableSender_FailsWithoutEchoingIt()
    {
        const string notAnAddress = "definitely not an address @@";
        using var env = Baseline().Set(EmailFromEnv, notAnAddress);

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("Email:FromAddress must be a valid email address", failure!.ToString());
        Assert.DoesNotContain(notAnAddress, failure.ToString());
    }

    [Fact]
    public void Startup_WithAUsernameButNoPassword_Fails()
    {
        using var env = Baseline().Set(EmailUserEnv, "relay-user");

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("both be set or both be left empty", failure!.ToString());
        Assert.DoesNotContain("relay-user", failure.ToString());
    }

    [Fact]
    public void Startup_WithAPasswordButNoUsername_Fails()
    {
        using var env = Baseline().Set(EmailPassEnv, "relay-secret");

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("both be set or both be left empty", failure!.ToString());
        Assert.DoesNotContain("relay-secret", failure.ToString());
    }

    [Fact]
    public void Startup_WithCredentialsWhileRequireTlsIsFalse_Fails()
    {
        // Login over a plaintext channel leaks the credential, so the combination is refused at
        // startup rather than attempted on the wire.
        using var env = Baseline()
            .Set(EmailUserEnv, "relay-user")
            .Set(EmailPassEnv, "relay-secret")
            .Set(EmailTlsEnv, "false");

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("require Email:RequireTls", failure!.ToString());
        Assert.DoesNotContain("relay-secret", failure.ToString());
    }

    [Fact]
    public void Startup_WithoutAnEmailHost_FailsLoudly()
    {
        using var env = Baseline().Set(EmailHostEnv, null);

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("Email:Host", failure!.ToString());
    }

    [Fact]
    public void Startup_WithAnEmailPortOutOfRange_Fails()
    {
        using var env = Baseline().Set(EmailPortEnv, "70000");

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("Email:Port must be between 1 and 65535", failure!.ToString());
    }

    [Fact]
    public void Startup_WithoutAnEmailSender_FailsLoudly()
    {
        using var env = Baseline().Set(EmailFromEnv, "   ");

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("Email:FromAddress", failure!.ToString());
    }

    [Fact]
    public void Startup_WithANonAbsoluteVerificationUrl_Fails()
    {
        // A relative or scheme-less link base would embed a dead link in a real message.
        using var env = Baseline().Set(EmailVerificationEnv, "verify-email");

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("Email:VerificationUrl", failure!.ToString());
    }

    [Fact]
    public void Startup_WithoutAResetUrl_FailsLoudly()
    {
        using var env = Baseline().Set(EmailResetEnv, null);

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("Email:ResetUrl", failure!.ToString());
    }

    // ---- Registration and per-concern throttle budgets ----

    [Fact]
    public void Startup_WithZeroSessionPermits_Fails()
    {
        using var env = Baseline().Set("RateLimit__SessionPermitLimit", "0");

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("RateLimit:SessionPermitLimit", failure!.ToString());
    }

    [Fact]
    public void Startup_WithZeroLoginPermits_Fails()
    {
        using var env = Baseline().Set("RateLimit__LoginPermitLimit", "0");

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("RateLimit:LoginPermitLimit", failure!.ToString());
    }

    [Fact]
    public void Startup_WithZeroLogoutPermits_Fails()
    {
        using var env = Baseline().Set("RateLimit__LogoutPermitLimit", "0");

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("RateLimit:LogoutPermitLimit", failure!.ToString());
    }

    [Fact]
    public void Startup_WithZeroRegisterWindow_Fails()
    {
        using var env = Baseline().Set("RateLimit__RegisterWindowSeconds", "0");

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("RateLimit:RegisterWindowSeconds", failure!.ToString());
    }

    [Fact]
    public void Startup_WithNegativeVerifyPermits_Fails()
    {
        using var env = Baseline().Set("RateLimit__VerifyPermitLimit", "-1");

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("RateLimit:VerifyPermitLimit", failure!.ToString());
    }

    [Fact]
    public void Startup_WithZeroRecoveryWindow_Fails()
    {
        using var env = Baseline().Set("RateLimit__RecoveryWindowSeconds", "0");

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("RateLimit:RecoveryWindowSeconds", failure!.ToString());
    }

    [Theory]
    [InlineData("CvUploadsPerTenant", "0")]
    [InlineData("CvUploadsTotal", "0")]
    [InlineData("CvDownloadsPerTenant", "0")]
    [InlineData("CvDownloadsTotal", "0")]
    [InlineData("TenantTokenLimit", "0")]
    [InlineData("TenantTokensPerMinute", "0")]
    [InlineData("TenantTokensPerMinute", "6001")]
    public void Startup_WithAnUnusableTenantLimit_Fails(string setting, string value)
    {
        using var env = Baseline().Set($"RateLimit__{setting}", value);

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains($"RateLimit:{setting}", failure!.ToString());
    }

    [Fact]
    public void Startup_WithZeroVerificationLifetime_Fails()
    {
        using var env = Baseline().Set("Registration__VerificationTokenLifetimeMinutes", "0");

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("Registration:VerificationTokenLifetimeMinutes", failure!.ToString());
    }

    [Theory]
    [InlineData("ResetTokenLifetimeMinutes", "0")]
    [InlineData("ResetCooldownSeconds", "-1")]
    public void Startup_WithAnUnusableRecoverySetting_Fails(string setting, string value)
    {
        using var env = Baseline().Set($"Recovery__{setting}", value);

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains($"Recovery:{setting}", failure!.ToString());
    }

    [Fact]
    public void Startup_WithNegativeResendCooldown_Fails()
    {
        using var env = Baseline().Set("Registration__ResendCooldownSeconds", "-5");

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("Registration:ResendCooldownSeconds", failure!.ToString());
    }

    [Fact]
    public void Startup_WithZeroMailQueueCapacity_Fails()
    {
        // A zero-capacity buffer would silently drop every message before the worker sees it;
        // startup refuses it rather than shipping a mail pipeline that never delivers.
        using var env = Baseline().Set("MailQueue__Capacity", "0");

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("MailQueue:Capacity must be at least 1", failure!.ToString());
    }

    [Fact]
    public void Startup_WithZeroAccountJobCapacity_Fails()
    {
        using var env = Baseline().Set("AccountJobs__Capacity", "0");

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("AccountJobs:Capacity must be at least 1", failure!.ToString());
    }

    // ---- auth cookie opt-out and trusted proxies ----

    [Fact]
    public void Startup_WithTheInsecureCookieOptOutAndANonLoopbackOrigin_Fails()
    {
        // Dropping __Host- and Secure is a localhost-only convenience; with any reachable
        // origin configured it would ship a network-sendable, unsecured refresh cookie.
        using var env = Baseline()
            .Set("CvAuth__AllowInsecureRefreshCookie", "true")
            .Set(CorsOrigin0Env, "https://cv.example.com");

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("AllowInsecureRefreshCookie", failure!.ToString());
        Assert.Contains("loopback", failure.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("AuthPermitLimit")]
    [InlineData("AuthWindowSeconds")]
    public void Startup_WithARetiredRateLimitKey_FailsAndNamesTheReplacements(string key)
    {
        using var env = Baseline().Set($"RateLimit__{key}", "5");

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains($"RateLimit:{key} is no longer read", failure!.ToString());
        Assert.Contains("RateLimit:LoginPermitLimit", failure.ToString());
        Assert.Contains("RateLimit:SessionPermitLimit", failure.ToString());
    }

    [Theory]
    [InlineData("not-an-ip-or-cidr")]
    [InlineData("172.28.0.0/33")]
    public void Startup_WithAnUnparseableTrustedProxy_Fails(string entry)
    {
        using var env = Baseline().Set("TrustedProxy__Proxies__0", entry);

        var failure = AttemptStartup();

        Assert.NotNull(failure);
        Assert.Contains("TrustedProxy:Proxies", failure!.ToString());
    }

    /// A complete, valid configuration so a test can flip exactly one setting and reach one guard.
    private static EnvScope Baseline()
        => new EnvScope()
            .Set(ConnectionEnv, ValidConnection)
            .Set(EncryptionEnv, EncryptionKey)
            .Set(EncryptionIdEnv, "2")
            .Set(PreviousKeyEnv, null)
            .Set(PreviousIdEnv, null)
            .Set(SigningEnv, SigningKey)
            .Set(BlindEnv, BlindKey)
            // Complete and valid email settings, so a targeted test reaches exactly its own guard
            // instead of tripping the email block first. The values are never contacted.
            .Set(EmailHostEnv, "smtp.invalid")
            .Set(EmailPortEnv, "25")
            .Set(EmailFromEnv, "noreply@example.invalid")
            .Set(EmailVerificationEnv, "https://cv.example.invalid/verify-email")
            .Set(EmailResetEnv, "https://cv.example.invalid/reset-password")
            // Credential and TLS settings are pinned to unset as well: a value lingering in the
            // ambient environment must never decide which guard a test reaches.
            .Set(EmailUserEnv, null)
            .Set(EmailPassEnv, null)
            .Set(EmailTlsEnv, null);

    private static Exception? AttemptStartup(string environment = "Development")
    {
        try
        {
            using var root = new WebApplicationFactory<Program>();
            using var factory = root.WithWebHostBuilder(builder => builder.UseEnvironment(environment));
            factory.CreateClient();
        }
        catch (Exception ex)
        {
            return ex;
        }

        return null;
    }

    /// Sets process-global environment variables and restores their previous values on dispose.
    private sealed class EnvScope : IDisposable
    {
        private readonly Dictionary<string, string?> _previous = new();

        public EnvScope Set(string variable, string? value)
        {
            if (!_previous.ContainsKey(variable))
            {
                _previous[variable] = Environment.GetEnvironmentVariable(variable);
            }

            Environment.SetEnvironmentVariable(variable, value);
            return this;
        }

        public void Dispose()
        {
            foreach (var entry in _previous)
            {
                Environment.SetEnvironmentVariable(entry.Key, entry.Value);
            }
        }
    }
}
