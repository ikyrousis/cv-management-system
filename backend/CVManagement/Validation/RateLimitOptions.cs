namespace CVManagement.Validation;

/// Bound from the RateLimit configuration section. The window and permit count are deployment
/// policy, not code, so they can be tuned per environment without a release.
public sealed class RateLimitOptions
{
    public const string SectionName = "RateLimit";

    /// Keys of the single budget that login and refresh used to share. Nothing reads them any more, so a
    /// deployment that still sets one believes in a limit it does not have; startup refuses it.
    public static readonly IReadOnlyList<string> RetiredKeys = ["AuthPermitLimit", "AuthWindowSeconds"];

    /// Requests allowed per window, per source address, for refresh. Wide by design: every page load may
    /// spend one silent resume, so legitimate browsing must not exhaust it the way credential
    /// guessing would.
    public int SessionPermitLimit { get; set; } = 60;

    public int SessionWindowSeconds { get; set; } = 900;

    // Per-concern budgets, each with its own fields so one legitimate flow can never exhaust
    // another's allowance. Every pair is validated at startup; none may be zero.

    /// Credential guessing on the login endpoint (reactivation, password change and close
    /// confirmation share it), per source address. Sized for a human typing an address and password a few times,
    /// not for scripts.
    public int LoginPermitLimit { get; set; } = 10;

    public int LoginWindowSeconds { get; set; } = 900;

    /// Logout without a valid access token, per source address. A signed-in logout is never counted
    /// or refused. The honest caller here is a user whose access token has expired; the frontend then
    /// refreshes and repeats the call signed in, also after a 429, so a tight budget locks nobody in.
    public int LogoutPermitLimit { get; set; } = 10;

    public int LogoutWindowSeconds { get; set; } = 900;

    /// Registration submissions, per source address.
    public int RegisterPermitLimit { get; set; } = 5;

    public int RegisterWindowSeconds { get; set; } = 900;

    /// Verify and resend, per source address; the per-account resend cooldown lives in
    /// RegistrationOptions and cannot be bypassed by changing source addresses.
    public int VerifyPermitLimit { get; set; } = 5;

    public int VerifyWindowSeconds { get; set; } = 900;

    /// Forgot password and reset together, per source address; the per-account cooldown on reset
    /// mails lives in RecoveryOptions and cannot be bypassed by changing source addresses.
    public int RecoveryPermitLimit { get; set; } = 5;

    public int RecoveryWindowSeconds { get; set; } = 900;

    /// CV uploads that may run at the same time, per tenant and for the whole API. The API holds a whole
    /// upload in memory, so these two bound the memory uploads can take.
    public int CvUploadsPerTenant { get; set; } = 2;

    public int CvUploadsTotal { get; set; } = 10;

    /// The same for CV downloads: a CV stays in memory until the client has read it.
    public int CvDownloadsPerTenant { get; set; } = 4;

    public int CvDownloadsTotal { get; set; } = 20;

    /// The most requests per minute a startup check lets through. The refill was measured up to here.
    public const int MaxTenantTokensPerMinute = 6000;

    /// Signed-in requests a tenant may send at once. The candidate form loads every degree, 100 per
    /// request and at most 50 requests, so two of them must fit.
    public int TenantTokenLimit { get; set; } = 120;

    /// How fast that allowance comes back.
    public int TenantTokensPerMinute { get; set; } = 60;
}
