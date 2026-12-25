using CVManagement.Services;

namespace CVManagement.Controllers;

/// The refresh credential's only transport: a cookie the browser attaches automatically and
/// script can neither read nor write. The default name carries the __Host- prefix, which makes
/// the browser enforce Secure, a fixed root path and no Domain, closing cookie-tossing and
/// subdomain-shadowing in one stroke. The local opt-out (a plain name without Secure) exists
/// only for browsers that reject __Host- cookies on plain http://localhost during development;
/// startup refuses that mode unless every configured origin is a loopback http origin. It lives
/// with the controller, its only caller, because it builds the transport's CookieOptions; the
/// service sees the credential only as a string.
public static class RefreshCookie
{
    public const string HostName = "__Host-refresh-token";
    public const string LocalName = "refresh-token";

    public static string NameFor(AuthOptions options)
        => options.AllowInsecureRefreshCookie ? LocalName : HostName;

    /// maxAge is how long the credential inside is good for; clearing the cookie passes none.
    public static CookieOptions Build(AuthOptions options, TimeSpan? maxAge = null)
        => new()
        {
            HttpOnly = true,
            Secure = !options.AllowInsecureRefreshCookie,
            SameSite = SameSiteMode.Strict,
            Path = "/",
            Domain = null,
            MaxAge = maxAge,
        };
}
