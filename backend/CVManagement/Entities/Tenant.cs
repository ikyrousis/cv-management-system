namespace CVManagement.Entities;

/// A tenant: the ownership boundary for accounts, candidates and degrees. Every owned row carries
/// a TenantId, so data belongs to exactly one tenant and cannot be reached without one.
public class Tenant
{
    public int Id { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
