using CVManagement.DTOs;
using CVManagement.Entities;

namespace CVManagement.Abstractions;

public interface IDegreeRepository
{
    Task<IReadOnlyList<DegreeDto>> GetAllAsync(int? page = null, int? pageSize = null, CancellationToken cancellationToken = default);

    Task<int> CountAsync(CancellationToken cancellationToken = default);

    Task<DegreeDto?> GetAsync(int id, CancellationToken cancellationToken = default);

    /// Loads the tracked entity for mutation; commit through IUnitOfWork.
    Task<Degree?> FindAsync(int id, CancellationToken cancellationToken = default);

    Task<bool> ExistsAsync(int id, CancellationToken cancellationToken = default);

    /// Case-insensitive name lookup inside one tenant, optionally excluding one degree. Two
    /// tenants may hold the same name, so the tenant is part of every uniqueness question.
    Task<bool> NameTakenAsync(string name, int tenantId, int? excludeId = null, CancellationToken cancellationToken = default);

    Task<bool> IsAssignedToCandidatesAsync(int id, CancellationToken cancellationToken = default);

    /// Unassigned degrees of one tenant; the cleanup path cannot reach another tenant's rows.
    Task<IReadOnlyList<Degree>> GetUnassignedAsync(int tenantId, CancellationToken cancellationToken = default);

    void Add(Degree degree);

    void Remove(Degree degree);

    void RemoveRange(IEnumerable<Degree> degrees);
}
