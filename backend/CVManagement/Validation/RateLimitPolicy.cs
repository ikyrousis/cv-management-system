using System.Net;

namespace CVManagement.Validation;

/// Policy names, declared once so Program.cs and the controllers cannot disagree.
/// The budgets are split per concern: login, reactivation, password change and close confirmation carry
/// the credential-guessing policy, refresh carries the session policy, register runs on the
/// registration policy, and verify and resend share the verification policy, and
/// forgot password and reset share the recovery policy. The session budget is deliberately wide
/// because every page load may spend one silent resume on it. Logout has its own policy, which counts
/// only callers without a valid access token: ending a session must never be refused with a 429, and
/// it must never spend refresh's allowance.
public static class RateLimitPolicy
{
    /// Refresh: the session budget, wide enough for silent resume and reloads.
    public const string Session = "session";

    /// Logout without a valid access token. Signed-in callers all land in SignedIn, unlimited.
    public const string Logout = "logout";

    /// No client address prints like this, so it can never share a bucket with one.
    public const string SignedIn = "signed-in";

    /// Credential guessing on login, per source address.
    public const string Login = "login";

    /// Registration submissions, per source address.
    public const string Registration = "registration";

    /// Verify and resend, per source address, with the per-account cooldown in the service.
    public const string Verification = "verification";

    /// Forgot password and reset, per source address, with the per-account cooldown in the worker.
    public const string Recovery = "recovery";

    /// CV uploads running at the same time, per tenant. The total over all tenants is the global limiter.
    public const string CvUpload = "cv-upload";

    /// CV downloads running at the same time, limited in the same two ways.
    public const string CvDownload = "cv-download";

    /// Seconds a refused upload or download is told to wait. A guess: a slot frees when another one
    /// ends, and nothing knows when that will be.
    public const int CvTransferRetryAfterSeconds = 5;

    /// The bucket a client address lands in, for every policy that counts by address; the two CV policies
    /// count by tenant. A dual-stack socket reports an IPv4
    /// peer as ::ffff:a.b.c.d while a forwarded header carries plain a.b.c.d; both are one client,
    /// so the mapped form is unwrapped and the two share one budget.
    public static string PartitionKey(IPAddress? address)
        => address is null
            ? "unknown-address"
            : (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
}
