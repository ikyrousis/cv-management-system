using CVManagement.Services;
using CVManagement.Validation;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace CVManagement.Tests.Unit;

/// The numbers a deployment gets when it configures nothing. They are stated here as literals, never
/// through the constants they come from, so changing one takes a deliberate edit in two places. Three
/// sources can set them - the option types, appsettings.json and the compose file - and each is pinned,
/// because the later ones silently override the earlier.
public sealed class ShippedDefaultsTests
{
    public static TheoryData<string> Sources => new() { "option types", "appsettings.json" };

    [Theory]
    [MemberData(nameof(Sources))]
    public void RateLimitBudgets(string source)
    {
        var limits = Read<RateLimitOptions>(source, RateLimitOptions.SectionName);

        Assert.Equal((10, 900), (limits.LoginPermitLimit, limits.LoginWindowSeconds));
        Assert.Equal((60, 900), (limits.SessionPermitLimit, limits.SessionWindowSeconds));
        Assert.Equal((10, 900), (limits.LogoutPermitLimit, limits.LogoutWindowSeconds));
        Assert.Equal((5, 900), (limits.RegisterPermitLimit, limits.RegisterWindowSeconds));
        Assert.Equal((5, 900), (limits.VerifyPermitLimit, limits.VerifyWindowSeconds));
        Assert.Equal((5, 900), (limits.RecoveryPermitLimit, limits.RecoveryWindowSeconds));
        Assert.Equal((2, 10), (limits.CvUploadsPerTenant, limits.CvUploadsTotal));
        Assert.Equal((4, 20), (limits.CvDownloadsPerTenant, limits.CvDownloadsTotal));
        Assert.Equal((120, 60), (limits.TenantTokenLimit, limits.TenantTokensPerMinute));
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public void TokenAndSessionLifetimes(string source)
    {
        var auth = Read<AuthOptions>(source, AuthOptions.SectionName);

        Assert.Equal(15, auth.AccessTokenLifetimeMinutes);
        Assert.Equal(7, auth.RefreshTokenLifetimeDays);
        Assert.Equal(30, auth.SessionLifetimeDays);
        Assert.Equal(10, auth.RefreshGraceSeconds);
        Assert.False(auth.AllowInsecureRefreshCookie);
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public void MailedLinks(string source)
    {
        var registration = Read<RegistrationOptions>(source, RegistrationOptions.SectionName);
        var recovery = Read<RecoveryOptions>(source, RecoveryOptions.SectionName);

        Assert.Equal((240, 60), (registration.VerificationTokenLifetimeMinutes, registration.ResendCooldownSeconds));
        Assert.Equal((15, 60), (recovery.ResetTokenLifetimeMinutes, recovery.ResetCooldownSeconds));
    }

    [Theory]
    [InlineData("RateLimit__LoginPermitLimit: ${CV_LOGIN_PERMIT_LIMIT:-10}")]
    [InlineData("RateLimit__SessionPermitLimit: ${CV_SESSION_PERMIT_LIMIT:-60}")]
    [InlineData("RateLimit__AuthPermitLimit: ${CV_AUTH_PERMIT_LIMIT:-}")]
    [InlineData("Cors__AllowedOrigins__0: ${CV_ALLOWED_ORIGIN:?Set CV_ALLOWED_ORIGIN in a .env file next to docker-compose.yml}")]
    [InlineData("AllowedHosts: ${CV_ALLOWED_HOSTS:?Set CV_ALLOWED_HOSTS in a .env file next to docker-compose.yml}")]
    public void ComposeSettings(string line)
        => Assert.Contains(line, File.ReadAllLines(ComposeFile()).Select(l => l.Trim()));

    /// A local value in the base file would also apply in Production, where startup must refuse a missing one.
    [Fact]
    public void OnlyDevelopmentShipsAnOriginAndHosts()
    {
        var shipped = ReadFile("appsettings.json");
        Assert.False(shipped.GetSection(AllowedOrigins.SectionName).Exists());
        Assert.Null(shipped[AllowedHostsGuard.SettingName]);

        var development = ReadFile("appsettings.Development.json");
        Assert.Equal(["http://localhost:3000"], development.GetSection(AllowedOrigins.SectionName).Get<string[]>()!);
        Assert.Equal("localhost;127.0.0.1;[::1]", development[AllowedHostsGuard.SettingName]);
    }

    /// The file as shipped, read alone: no environment variable or user secret can hide a changed value.
    private static T Read<T>(string source, string section) where T : new()
    {
        var options = new T();

        if (source == "appsettings.json")
        {
            ReadFile(source).GetRequiredSection(section).Bind(options);
        }

        return options;
    }

    private static IConfigurationRoot ReadFile(string name)
        => new ConfigurationBuilder().AddJsonFile(Path.Combine(AppContext.BaseDirectory, name)).Build();

    private static string ComposeFile()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            var candidate = Path.Combine(folder.FullName, "docker-compose.yml");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException("docker-compose.yml was not found above the test output.");
    }
}
