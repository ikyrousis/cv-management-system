namespace CVManagement.Validation;

/// Bound from the RateLimit configuration section. The window and permit count are deployment
/// policy, not code, so they can be tuned per environment without a release.
public sealed class RateLimitOptions
{
    public const string SectionName = "RateLimit";

    /// Requests allowed per window, per source address, for every endpoint that carries RateLimitPolicy.Auth
    public int AuthPermitLimit { get; set; } = 5;

    public int AuthWindowSeconds { get; set; } = 900;

    /// Per-concern budgets, each with its own fields so one legitimate flow can never exhaust
    /// another's allowance. Every pair is validated at startup; none may be zero.

    /// Credential guessing on the login endpoint, per source address.
    public int LoginPermitLimit { get; set; } = 5;

    public int LoginWindowSeconds { get; set; } = 900;

    /// Registration submissions, per source address.
    public int RegisterPermitLimit { get; set; } = 5;

    public int RegisterWindowSeconds { get; set; } = 900;

    /// Verify and resend, per source address; the per-account resend cooldown lives in
    /// RegistrationOptions and cannot be bypassed by changing source addresses.
    public int VerifyPermitLimit { get; set; } = 5;

    public int VerifyWindowSeconds { get; set; } = 900;

    /// Password recovery (request and reset), per source address. The endpoints attach this
    /// policy when the recovery package lands; the budget exists now so deployment configures
    /// every anonymous concern in one place.
    public int RecoveryPermitLimit { get; set; } = 5;

    public int RecoveryWindowSeconds { get; set; } = 900;
}
