namespace CVManagement.Validation;

/// Bound from the RateLimit configuration section. The window and permit count are deployment
/// policy, not code, so they can be tuned per environment without a release.
public sealed class RateLimitOptions
{
    public const string SectionName = "RateLimit";

    /// Requests allowed per window, per source address, for every endpoint under the auth policy:
    /// login, refresh, logout and bootstrap.
    public int AuthPermitLimit { get; set; } = 5;

    public int AuthWindowSeconds { get; set; } = 900;
}
