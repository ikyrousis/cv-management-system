using CVManagement.DTOs;
using CVManagement.Results;

namespace CVManagement.Services;

public interface ICandidateService
{
    Task<PagedResult<CandidateDto>> GetAllAsync(int? page = null, int? pageSize = null, CancellationToken cancellationToken = default);

    Task<Result<CandidateDto>> GetAsync(int id, CancellationToken cancellationToken = default);

    Task<Result<CandidateDto>> CreateAsync(CandidateRequest request, int tenantId, CancellationToken cancellationToken = default);

    Task<Result> UpdateAsync(int id, CandidateRequest request, CancellationToken cancellationToken = default);

    Task<Result> DeleteAsync(int id, CancellationToken cancellationToken = default);

    Task<Result> UploadCvAsync(int id, CvUpload upload, CancellationToken cancellationToken = default);

    Task<Result<CvFileDto>> GetCvAsync(int id, CancellationToken cancellationToken = default);

    Task<Result> DeleteCvAsync(int id, CancellationToken cancellationToken = default);
}
