namespace CVManagement.Validation;

/// Bound from the RateLimit configuration section, one group per budget. The numbers are deployment
/// policy, not code, so they can be tuned per environment without a release. Every one is validated at
/// startup; none may be zero.
public sealed class RateLimitOptions
{
    public const string SectionName = "RateLimit";

    /// Keys nothing reads any more, and what replaced each. A deployment that still sets one believes in a
    /// limit it does not have, so startup refuses it. The first two are the single budget that login and
    /// refresh used to share; the rest are the names from before the keys were grouped.
    public static readonly IReadOnlyDictionary<string, string> RetiredKeys = new Dictionary<string, string>
    {
        ["AuthPermitLimit"] = "RateLimit:Login:PermitLimit and RateLimit:Session:PermitLimit (in compose, " +
            "replace CV_AUTH_PERMIT_LIMIT in .env with CV_LOGIN_PERMIT_LIMIT and CV_SESSION_PERMIT_LIMIT)",
        ["AuthWindowSeconds"] = "RateLimit:Login:WindowSeconds and RateLimit:Session:WindowSeconds",
        ["SessionPermitLimit"] = "RateLimit:Session:PermitLimit",
        ["SessionWindowSeconds"] = "RateLimit:Session:WindowSeconds",
        ["LoginPermitLimit"] = "RateLimit:Login:PermitLimit",
        ["LoginWindowSeconds"] = "RateLimit:Login:WindowSeconds",
        ["LogoutPermitLimit"] = "RateLimit:Logout:PermitLimit",
        ["LogoutWindowSeconds"] = "RateLimit:Logout:WindowSeconds",
        ["RegisterPermitLimit"] = "RateLimit:Register:PermitLimit",
        ["RegisterWindowSeconds"] = "RateLimit:Register:WindowSeconds",
        ["VerifyPermitLimit"] = "RateLimit:Verify:PermitLimit",
        ["VerifyWindowSeconds"] = "RateLimit:Verify:WindowSeconds",
        ["RecoveryPermitLimit"] = "RateLimit:Recovery:PermitLimit",
        ["RecoveryWindowSeconds"] = "RateLimit:Recovery:WindowSeconds",
        ["CvUploadsPerTenant"] = "RateLimit:CvUploads:PerTenant",
        ["CvUploadsTotal"] = "RateLimit:CvUploads:Total",
        ["CvDownloadsPerTenant"] = "RateLimit:CvDownloads:PerTenant",
        ["CvDownloadsTotal"] = "RateLimit:CvDownloads:Total",
        ["TenantTokenLimit"] = "RateLimit:Tenant:TokenLimit",
        ["TenantTokensPerMinute"] = "RateLimit:Tenant:TokensPerMinute",
    };

    /// The most requests per minute a startup check lets through. The refill was measured up to here.
    public const int MaxTenantTokensPerMinute = 6000;

    /// Refresh. Wide by design: every page load may spend one silent resume, so legitimate browsing must
    /// not exhaust it the way credential guessing would.
    public WindowLimit Session { get; } = new() { PermitLimit = 60 };

    // Each concern below has its own budget, so one legitimate flow can never exhaust another's allowance.

    /// Credential guessing on the login endpoint (reactivation, password change and close
    /// confirmation share it). Sized for a human typing an address and password a few times,
    /// not for scripts.
    public WindowLimit Login { get; } = new() { PermitLimit = 10 };

    /// Logout without a valid access token. A signed-in logout is never counted
    /// or refused. The honest caller here is a user whose access token has expired; the frontend then
    /// refreshes and repeats the call signed in, also after a 429, so a tight budget locks nobody in.
    public WindowLimit Logout { get; } = new() { PermitLimit = 10 };

    /// Registration submissions.
    public WindowLimit Register { get; } = new() { PermitLimit = 5 };

    /// Verify and resend; the per-account resend cooldown lives in
    /// RegistrationOptions and cannot be bypassed by changing source addresses.
    public WindowLimit Verify { get; } = new() { PermitLimit = 5 };

    /// Forgot password and reset together; the per-account cooldown on reset
    /// mails lives in RecoveryOptions and cannot be bypassed by changing source addresses.
    public WindowLimit Recovery { get; } = new() { PermitLimit = 5 };

    /// The API holds a whole upload in memory, so these two bound the memory uploads can take.
    public TransferLimit CvUploads { get; } = new() { PerTenant = 2, Total = 10 };

    /// The same for downloads: a CV stays in memory until the client has read it.
    public TransferLimit CvDownloads { get; } = new() { PerTenant = 4, Total = 20 };

    public TenantLimit Tenant { get; } = new();
}

/// Requests allowed per window, per source address.
public sealed class WindowLimit
{
    public int PermitLimit { get; set; }

    public int WindowSeconds { get; set; } = 900;
}

/// CV transfers that may run at the same time, per tenant and for the whole API.
public sealed class TransferLimit
{
    public int PerTenant { get; set; }

    public int Total { get; set; }
}

/// The request budget of one tenant, over every route that needs a sign-in.
public sealed class TenantLimit
{
    /// Signed-in requests a tenant may send at once. The candidate form loads every degree, 100 per
    /// request and at most 50 requests, so two of them must fit.
    public int TokenLimit { get; set; } = 120;

    /// How fast that allowance comes back.
    public int TokensPerMinute { get; set; } = 60;
}
