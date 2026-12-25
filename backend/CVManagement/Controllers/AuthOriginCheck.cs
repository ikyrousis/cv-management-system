namespace CVManagement.Controllers;

/// Marks a cookie-carrying route (login, refresh, logout), or reactivation, which shares the login
/// budget: AuthOriginMiddleware refuses a request to it unless its Origin is one of the configured
/// front-end origins.
[AttributeUsage(AttributeTargets.Method)]
public sealed class RequireAllowedOriginAttribute : Attribute;

/// The CSRF control for the routes marked with RequireAllowedOrigin: a request must present an Origin
/// that matches one of the configured front-end origins, ignoring case, or it is refused with one
/// fixed 403. It is middleware rather than an MVC filter because it has to run before the rate
/// limiter: a foreign page could otherwise make a visitor's browser spend that visitor's own budget on
/// requests that were never going to be served. Browsers always send Origin on cross-origin POSTs (and
/// on same-origin ones here), so a missing header is treated exactly like a foreign one: fail closed.
/// No CSRF token exists because no state-changing anonymous route reads ambient credentials beyond
/// login, refresh and logout, and each refusal is indistinguishable to the caller.
public sealed class AuthOriginMiddleware
{
    private readonly RequestDelegate _next;
    private readonly IReadOnlySet<string> _allowedOrigins;

    public AuthOriginMiddleware(RequestDelegate next, AllowedOrigins allowed)
    {
        _next = next;
        _allowedOrigins = allowed.Origins;
    }

    public Task InvokeAsync(HttpContext context)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<RequireAllowedOriginAttribute>() is null)
        {
            return _next(context);
        }

        var origin = context.Request.Headers.Origin.ToString();

        return origin.Length > 0 && _allowedOrigins.Contains(origin)
            ? _next(context)
            : TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(context);
    }
}

/// The configured front-end origins, shared by startup validation and the Origin check.
/// The CORS policy is gone; this list and its startup guards stay because the Origin check
/// is their consumer now.
public sealed class AllowedOrigins
{
    public AllowedOrigins(IEnumerable<string> origins)
        => Origins = origins.ToHashSet(StringComparer.OrdinalIgnoreCase);

    public IReadOnlySet<string> Origins { get; }
}
