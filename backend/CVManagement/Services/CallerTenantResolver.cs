using System.Security.Claims;

namespace CVManagement.Services;

/// Resolves the caller's tenant from the tenant claim the access token carries. The claim is
/// minted only for the authenticated account itself, so no request value can choose a tenant,
/// and a tampered or missing claim resolves to nothing: callers fail closed.
internal sealed class CallerTenantResolver : ICallerTenantResolver
{
    public Task<int?> ResolveTenantIdAsync(ClaimsPrincipal caller, CancellationToken cancellationToken = default)
    {
        // Task.CompletedTask path: reading a claim is synchronous by nature.
        if (!int.TryParse(caller.FindFirstValue(JwtTokenProvider.TenantClaimType), out var tenantId)
            || tenantId <= 0)
        {
            return Task.FromResult<int?>(null);
        }

        return Task.FromResult<int?>(tenantId);
    }
}
