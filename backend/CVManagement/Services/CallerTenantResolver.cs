using System.Security.Claims;
using CVManagement.Abstractions;

namespace CVManagement.Services;

/// Resolves the caller's tenant through the account row behind the name identifier claim, the
/// same claim shape the auth endpoints already read. A tampered or stale claim whose account is
/// gone resolves to null, so every caller refuses the request instead of guessing a tenant.
internal sealed class CallerTenantResolver : ICallerTenantResolver
{
    private readonly IUserRepository _users;

    public CallerTenantResolver(IUserRepository users) => _users = users;

    public async Task<int?> ResolveTenantIdAsync(ClaimsPrincipal caller, CancellationToken cancellationToken = default)
    {
        if (!int.TryParse(caller.FindFirstValue(ClaimTypes.NameIdentifier), out var callerId))
        {
            return null;
        }

        var tenantId = await _users.GetTenantIdAsync(callerId, cancellationToken);

        // TenantId 0 is not a real owner: the model requires a Tenant row behind every account.
        return tenantId is > 0 ? tenantId : null;
    }
}
