using CVManagement.Validation;

namespace CVManagement.Services;

/// Bound from the CvAuth configuration section. The signing key follows the same rule as the
/// encryption key: configuration or user-secrets in Development, environment variable in Docker,
/// never committed.
public sealed class AuthOptions
{
    public const string SectionName = "CvAuth";

    public string Issuer { get; set; } = string.Empty;

    public string Audience { get; set; } = string.Empty;

    /// Base64-encoded, at least 32 bytes; generated with 'openssl rand -base64 32'.
    public string SigningKey { get; set; } = string.Empty;

    public int AccessTokenLifetimeMinutes { get; set; } = AuthLimits.DefaultAccessTokenLifetimeMinutes;

    /// Days a refresh credential stays usable. Each use issues a new window, cut short where the
    /// session's own end comes first.
    public int RefreshTokenLifetimeDays { get; set; } = AuthLimits.DefaultRefreshTokenLifetimeDays;

    /// Days a session lasts from its login, however often it is refreshed. Startup refuses a value
    /// below the refresh lifetime, which could then never be reached.
    public int SessionLifetimeDays { get; set; } = AuthLimits.DefaultSessionLifetimeDays;

    /// Seconds a just-rotated refresh credential may still be exchanged once, if the one that
    /// replaced it is unused. Zero turns the grace off.
    public int RefreshGraceSeconds { get; set; } = AuthLimits.DefaultRefreshGraceSeconds;

    /// Local development escape hatch for browsers that reject __Host- (Secure) cookies on
    /// plain http://localhost: drops Secure and the prefix. Startup refuses it unless every
    /// configured origin is a loopback http origin, so it can never ship pointed at a real
    /// network. Default false: strict cookies.
    public bool AllowInsecureRefreshCookie { get; set; }

    public byte[] SigningKeyBytes => Convert.FromBase64String(SigningKey);
}
