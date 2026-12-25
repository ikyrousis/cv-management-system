namespace CVManagement.Validation;

/// The local insecure-cookie opt-out is only ever legitimate for a purely loopback deployment: if it
/// is on, every configured origin must be a plain http loopback URL, so the loose cookie can never
/// coexist with a real reachable frontend.
public static class InsecureCookieGuard
{
    public static void Check(bool allowInsecureCookie, AllowedOrigins allowed)
    {
        if (allowInsecureCookie && !allowed.Origins.All(IsLoopbackHttpOrigin))
        {
            throw new InvalidOperationException(
                "'CvAuth:AllowInsecureRefreshCookie' is only allowed when every entry in 'Cors:AllowedOrigins' " +
                "is a plain http loopback origin (localhost, 127.0.0.1 or [::1]). It drops the __Host- prefix " +
                "and the Secure flag from the refresh cookie and must never front a real network.");
        }
    }

    private static bool IsLoopbackHttpOrigin(string origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var parsed) &&
        parsed.Scheme == Uri.UriSchemeHttp &&
        (parsed.Host == "localhost" ||
         parsed.Host == "127.0.0.1" ||
         parsed.Host.Equals("::1", StringComparison.Ordinal) ||
         parsed.Host == "[::1]");
}
