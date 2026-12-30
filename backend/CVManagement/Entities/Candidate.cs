namespace CVManagement.Entities;

public class Candidate
{
    public int Id { get; set; }

    /// The owning tenant. Required, so no candidate row exists outside a tenant.
    public int TenantId { get; set; }

    public ProtectedText LastName { get; set; } = string.Empty;

    public ProtectedText FirstName { get; set; } = string.Empty;

    public ProtectedText Email { get; set; } = string.Empty;

    public ProtectedText? Mobile { get; set; }

    public int? DegreeId { get; set; }

    public ProtectedBytes? CVFile { get; set; }

    public ProtectedText? CVFileName { get; set; }

    public string? CVContentType { get; set; }

    public DateTime CreationTime { get; set; } = DateTime.UtcNow;

    public Degree? Degree { get; set; }

    public string FullName => $"{FirstName.Value} {LastName.Value}";
}
