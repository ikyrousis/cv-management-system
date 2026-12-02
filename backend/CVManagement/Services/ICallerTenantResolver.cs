using System.Security.Claims;

namespace CVManagement.Services;

/// The single place the caller's tenant is resolved: from the authenticated principal's own
/// account row, never from the request. Until the tenant id arrives as a token claim, this is
/// the seam that later phases swap for a claim read without touching callers.
public interface ICallerTenantResolver
{
    /// Null means "no tenant could be resolved": the principal carries no caller id, the account
    /// does not exist, or the row has no owner. Callers must fail closed on null.
    Task<int?> ResolveTenantIdAsync(ClaimsPrincipal caller, CancellationToken cancellationToken = default);
}
