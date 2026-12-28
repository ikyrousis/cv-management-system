using CVManagement.DTOs;
using CVManagement.Entities;

namespace CVManagement.Abstractions;

/// What became of a request to delete a degree.
public enum DegreeRemoval
{
    Removed,

    /// A candidate has it. That may have changed since IsAssignedToCandidatesAsync was asked, so this
    /// is the answer that counts.
    InUse,

    NotFound
}

/// Everything here takes the owner. Another tenant's degree is the same as none.
public interface IDegreeRepository
{
    Task<IReadOnlyList<DegreeDto>> GetAllAsync(int tenantId, int? page = null, int? pageSize = null, CancellationToken cancellationToken = default);

    Task<int> CountAsync(int tenantId, CancellationToken cancellationToken = default);

    Task<DegreeDto?> GetAsync(int id, int tenantId, CancellationToken cancellationToken = default);

    /// Loads the tracked entity for mutation; commit through IUnitOfWork.
    Task<Degree?> FindAsync(int id, int tenantId, CancellationToken cancellationToken = default);

    Task<bool> ExistsAsync(int id, int tenantId, CancellationToken cancellationToken = default);

    /// Case-insensitive name lookup inside one tenant, optionally excluding one degree. Two
    /// tenants may hold the same name, so the tenant is part of every uniqueness question.
    Task<bool> NameTakenAsync(string name, int tenantId, int? excludeId = null, CancellationToken cancellationToken = default);

    Task<bool> IsAssignedToCandidatesAsync(int id, int tenantId, CancellationToken cancellationToken = default);

    void Add(Degree degree);

    /// Deletes at once.
    Task<DegreeRemoval> RemoveAsync(int id, int tenantId, CancellationToken cancellationToken = default);

    /// Deletes the tenant's degrees that no candidate has, in one transaction, and returns them. A
    /// degree that comes into use meanwhile stays.
    Task<IReadOnlyList<Degree>> RemoveUnassignedAsync(int tenantId, CancellationToken cancellationToken = default);
}
