using CVManagement.DTOs;
using CVManagement.Results;

namespace CVManagement.Services;

public interface IDegreeService
{
    Task<PagedResult<DegreeDto>> GetAllAsync(int? page = null, int? pageSize = null, CancellationToken cancellationToken = default);

    Task<Result<DegreeDto>> GetAsync(int id, CancellationToken cancellationToken = default);

    Task<Result<DegreeDto>> CreateAsync(DegreeRequest request, int tenantId, CancellationToken cancellationToken = default);

    Task<Result> UpdateAsync(int id, DegreeRequest request, int tenantId, CancellationToken cancellationToken = default);

    Task<Result> DeleteAsync(int id, CancellationToken cancellationToken = default);

    Task<DegreeCleanupDto> CleanupUnassignedAsync(int tenantId, CancellationToken cancellationToken = default);
}
