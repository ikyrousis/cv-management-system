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

    /// Days a refresh credential stays usable. Each use issues a full new window.
    public int RefreshTokenLifetimeDays { get; set; } = AuthLimits.DefaultRefreshTokenLifetimeDays;

    /// Local development escape hatch for browsers that reject __Host- (Secure) cookies on
    /// plain http://localhost: drops Secure and the prefix. Startup refuses it unless every
    /// configured origin is a loopback http origin, so it can never ship pointed at a real
    /// network. Default false: strict cookies.
    public bool AllowInsecureRefreshCookie { get; set; }

    public byte[] SigningKeyBytes => Convert.FromBase64String(SigningKey);
}
