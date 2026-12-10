using System.Security.Claims;

namespace CVManagement.Services;

/// The single place the caller's tenant is resolved: from the tenant claim the access token
/// carries, which the token provider minted for the authenticated account itself. Never from a
/// body, route value or header.
public interface ICallerTenantResolver
{
    /// Null means "no tenant could be resolved": the principal carries no usable tenant claim.
    /// Callers must fail closed on null.
    Task<int?> ResolveTenantIdAsync(ClaimsPrincipal caller, CancellationToken cancellationToken = default);
}
