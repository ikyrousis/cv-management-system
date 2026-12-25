using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace CVManagement.Controllers;

/// The CSRF control for the cookie-carrying routes (login, refresh, logout): a request must
/// present an Origin that matches one of the configured front-end origins, ignoring case, or
/// it is refused with one fixed 403. It runs before model binding, so a refused request never
/// reaches an action. Browsers always send Origin on cross-origin POSTs (and on same-origin
/// ones here), so a missing header is treated exactly like a foreign one: fail closed.
/// No CSRF token exists because no state-changing anonymous route reads ambient credentials
/// beyond these three, and each refusal is indistinguishable to the caller.
public sealed class AuthOriginFilter : IAuthorizationFilter
{
    private readonly IReadOnlySet<string> _allowedOrigins;

    public AuthOriginFilter(AllowedOrigins allowed) => _allowedOrigins = allowed.Origins;

    public void OnAuthorization(AuthorizationFilterContext context)
    {
        var origin = context.HttpContext.Request.Headers.Origin.ToString();

        if (origin.Length > 0 && _allowedOrigins.Contains(origin))
        {
            return;
        }

        context.Result = new StatusCodeResult(StatusCodes.Status403Forbidden);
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
