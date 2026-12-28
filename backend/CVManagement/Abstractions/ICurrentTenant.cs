namespace CVManagement.Abstractions;

/// The tenant whose data the current request may see and change.
public interface ICurrentTenant
{
    /// The access token's claim that names the tenant, and the only place a tenant comes from.
    const string ClaimType = "tenant_id";

    /// Null outside a signed-in request, where no tenant's data may be read.
    int? Id { get; }
}

public static class CurrentTenantExtensions
{
    /// Failing beats guessing: no candidate or degree is ever handled without an owner.
    public static int RequireId(this ICurrentTenant tenant)
        => tenant.Id ?? throw new InvalidOperationException("No tenant is set for this operation.");
}
