namespace CVManagement.Validation;

/// Policy names, declared once so Program.cs and the controllers cannot disagree.
/// The budgets are split per concern: login carries the credential-guessing policy, refresh
/// carries the shared auth policy, register runs on the registration policy, and verify and
/// resend share the verification policy. The recovery policy is configured and awaits its
/// endpoints. Logout is exempt: an authenticated caller ending their own session must
/// not consume any anonymous budget.
public static class RateLimitPolicy
{
    /// Refresh: the shared anonymous auth budget.
    public const string Auth = "auth";

    /// Credential guessing on login, per source address.
    public const string Login = "login";

    /// Registration submissions, per source address.
    public const string Registration = "registration";

    /// Verify and resend, per source address, with the per-account cooldown in the service.
    public const string Verification = "verification";

    /// Password recovery endpoints.
    public const string Recovery = "recovery";
}
