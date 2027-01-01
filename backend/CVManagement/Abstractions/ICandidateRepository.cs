using CVManagement.DTOs;
using CVManagement.Entities;

namespace CVManagement.Abstractions;

/// Everything here takes the owner. Another tenant's candidate is the same as none.
public interface ICandidateRepository
{
    /// Projects straight into the read model; never materializes stored CV bytes.
    Task<IReadOnlyList<CandidateDto>> GetAllAsync(int tenantId, int? page = null, int? pageSize = null, CancellationToken cancellationToken = default);

    Task<int> CountAsync(int tenantId, CancellationToken cancellationToken = default);

    Task<CandidateDto?> GetAsync(int id, int tenantId, CancellationToken cancellationToken = default);

    /// Loads the tracked entity for mutation; commit through IUnitOfWork. The CV is not loaded: CVFile is
    /// null even if there is one, and the stored CV stays as it is unless a new one is assigned.
    Task<Candidate?> FindAsync(int id, int tenantId, CancellationToken cancellationToken = default);

    Task<CvFileDto?> GetCvAsync(int id, int tenantId, CancellationToken cancellationToken = default);

    Task<bool> ExistsAsync(int id, int tenantId, CancellationToken cancellationToken = default);

    void Add(Candidate candidate);

    /// Deletes at once and reads no protected column, so a row that cannot be decrypted can still be
    /// removed. False if the tenant has no such candidate.
    Task<bool> RemoveAsync(int id, int tenantId, CancellationToken cancellationToken = default);

    /// Clears the stored CV at once, without reading the protected columns or the CV bytes. False if
    /// the tenant has no such candidate.
    Task<bool> DetachCvAsync(int id, int tenantId, CancellationToken cancellationToken = default);
}
