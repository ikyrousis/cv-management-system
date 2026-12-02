namespace CVManagement.Entities;

public class Degree
{
    public int Id { get; set; }

    /// The owning tenant. Name uniqueness is scoped to it, so two tenants may hold the same name.
    public int TenantId { get; set; }

    public string Name { get; set; } = string.Empty;

    public DateTime CreationTime { get; set; } = DateTime.UtcNow;

    public ICollection<Candidate> Candidates { get; set; } = new List<Candidate>();
}
