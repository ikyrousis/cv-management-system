using System.Security.Claims;
using CVManagement.Abstractions;

namespace CVManagement.Extensions;

/// One per request. It is set from the principal of an access token that passed every check, so no
/// body, route value or header can choose the tenant.
internal sealed class CurrentTenant : ICurrentTenant
{
    public int? Id { get; private set; }

    public bool TrySet(ClaimsPrincipal? caller)
    {
        Id = int.TryParse(caller?.FindFirstValue(ICurrentTenant.ClaimType), out var id) && id > 0 ? id : null;

        return Id is not null;
    }

    /// Only for rotate-keys, which has no request and goes through the tenants one by one.
    public void ActFor(int tenantId) => Id = tenantId;
}
