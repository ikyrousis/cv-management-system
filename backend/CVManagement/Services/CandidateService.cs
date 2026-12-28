using CVManagement.Abstractions;
using CVManagement.DTOs;
using CVManagement.Entities;
using CVManagement.Results;
using CVManagement.Validation;

namespace CVManagement.Services;

public sealed class CandidateService : ICandidateService
{
    private static readonly HashSet<string> AllowedCvContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "application/pdf",
        "application/msword",
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document"
    };

    private readonly ICandidateRepository _candidates;
    private readonly IDegreeRepository _degrees;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ICurrentTenant _tenant;

    public CandidateService(ICandidateRepository candidates, IDegreeRepository degrees, IUnitOfWork unitOfWork, ICurrentTenant tenant)
    {
        _candidates = candidates;
        _degrees = degrees;
        _unitOfWork = unitOfWork;
        _tenant = tenant;
    }

    public async Task<PagedResult<CandidateDto>> GetAllAsync(int? page = null, int? pageSize = null, CancellationToken cancellationToken = default)
    {
        var items = await _candidates.GetAllAsync(_tenant.RequireId(), page, pageSize, cancellationToken);
        var totalCount = await _candidates.CountAsync(_tenant.RequireId(), cancellationToken);

        return new PagedResult<CandidateDto> { Items = items, TotalCount = totalCount };
    }

    public async Task<Result<CandidateDto>> GetAsync(int id, CancellationToken cancellationToken = default)
    {
        var candidate = await _candidates.GetAsync(id, _tenant.RequireId(), cancellationToken);

        return candidate is null
            ? Result<CandidateDto>.Fail(ServiceFailure.NotFound($"Candidate {id} was not found."))
            : Result<CandidateDto>.Ok(candidate);
    }

    public async Task<Result<CandidateDto>> CreateAsync(CandidateRequest request, CancellationToken cancellationToken = default)
    {
        var degreeFailure = await CheckDegreeAsync(request.DegreeId, cancellationToken);
        if (degreeFailure is not null)
        {
            return Result<CandidateDto>.Fail(degreeFailure);
        }

        var candidate = new Candidate
        {
            TenantId = _tenant.RequireId(),
            FirstName = request.FirstName,
            LastName = request.LastName,
            Email = request.Email,
            Mobile = NormalizeMobile(request.Mobile),
            DegreeId = request.DegreeId
        };

        _candidates.Add(candidate);

        try
        {
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (ReferenceViolationException) when (request.DegreeId.HasValue)
        {
            // The degree was deleted after the check above.
            return Result<CandidateDto>.Fail(UnknownDegree());
        }

        // Re-read through the single projection so the response always reflects persisted state.
        var created = await _candidates.GetAsync(candidate.Id, _tenant.RequireId(), cancellationToken);

        return created is null
            ? Result<CandidateDto>.Fail(ServiceFailure.NotFound($"Candidate {candidate.Id} was not found after creation."))
            : Result<CandidateDto>.Ok(created);
    }

    public async Task<Result> UpdateAsync(int id, CandidateRequest request, CancellationToken cancellationToken = default)
    {
        var candidate = await _candidates.FindAsync(id, _tenant.RequireId(), cancellationToken);
        if (candidate is null)
        {
            return Result.Fail(ServiceFailure.NotFound($"Candidate {id} was not found."));
        }

        var degreeFailure = await CheckDegreeAsync(request.DegreeId, cancellationToken);
        if (degreeFailure is not null)
        {
            return Result.Fail(degreeFailure);
        }

        candidate.FirstName = request.FirstName;
        candidate.LastName = request.LastName;
        candidate.Email = request.Email;
        candidate.Mobile = NormalizeMobile(request.Mobile);
        candidate.DegreeId = request.DegreeId;

        try
        {
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (ReferenceViolationException) when (request.DegreeId.HasValue)
        {
            // As in CreateAsync.
            return Result.Fail(UnknownDegree());
        }
        catch (MissingRowException)
        {
            // The candidate was deleted after it was found above.
            return Result.Fail(ServiceFailure.NotFound($"Candidate {id} was not found."));
        }

        return Result.Success();
    }

    public async Task<Result> DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        return await OwnsAsync(id, cancellationToken) && await _candidates.RemoveAsync(id, _tenant.RequireId(), cancellationToken)
            ? Result.Success()
            : Result.Fail(ServiceFailure.NotFound($"Candidate {id} was not found."));
    }

    public async Task<Result> UploadCvAsync(int id, CvUpload upload, CancellationToken cancellationToken = default)
    {
        var candidate = await _candidates.FindAsync(id, _tenant.RequireId(), cancellationToken);
        if (candidate is null)
        {
            return Result.Fail(ServiceFailure.NotFound($"Candidate {id} was not found."));
        }

        if (upload.Content.Length == 0)
        {
            return Result.Fail(ServiceFailure.Validation("No file uploaded"));
        }

        if (upload.Content.LongLength > CvLimits.MaxCvBytes)
        {
            return Result.Fail(ServiceFailure.Validation($"CV exceeds the {CvLimits.MaxCvSizeDescription} limit"));
        }

        // A stored name is needed to offer the file back, and an empty one breaks the download.
        if (string.IsNullOrWhiteSpace(upload.FileName))
        {
            return Result.Fail(ServiceFailure.Validation("CV file name is required"));
        }

        if (upload.FileName.Length > CvLimits.MaxCvFileNameChars)
        {
            return Result.Fail(ServiceFailure.Validation($"CV file name cannot exceed {CvLimits.MaxCvFileNameChars} characters"));
        }

        if (!AllowedCvContentTypes.Contains(upload.ContentType))
        {
            return Result.Fail(ServiceFailure.Validation("Only PDF and Word documents are allowed"));
        }

        candidate.CVFile = upload.Content;
        candidate.CVFileName = upload.FileName;
        candidate.CVContentType = upload.ContentType;

        try
        {
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (MissingRowException)
        {
            // As in UpdateAsync.
            return Result.Fail(ServiceFailure.NotFound($"Candidate {id} was not found."));
        }

        return Result.Success();
    }

    public async Task<Result<CvFileDto>> GetCvAsync(int id, CancellationToken cancellationToken = default)
    {
        if (!await OwnsAsync(id, cancellationToken))
        {
            return Result<CvFileDto>.Fail(ServiceFailure.NotFound($"Candidate {id} was not found."));
        }

        var cv = await _candidates.GetCvAsync(id, _tenant.RequireId(), cancellationToken);

        return cv is null
            ? Result<CvFileDto>.Fail(ServiceFailure.NotFound("No CV found for this candidate"))
            : Result<CvFileDto>.Ok(cv);
    }

    public async Task<Result> DeleteCvAsync(int id, CancellationToken cancellationToken = default)
    {
        return await OwnsAsync(id, cancellationToken) && await _candidates.DetachCvAsync(id, _tenant.RequireId(), cancellationToken)
            ? Result.Success()
            : Result.Fail(ServiceFailure.NotFound($"Candidate {id} was not found."));
    }

    /// Asked before every write, although the write checks the owner itself. A write waits for a row
    /// that is locked, even one it then leaves alone, and that wait would show that another tenant's
    /// row exists. This read never waits.
    private Task<bool> OwnsAsync(int id, CancellationToken cancellationToken)
        => _candidates.ExistsAsync(id, _tenant.RequireId(), cancellationToken);

    private async Task<ServiceFailure?> CheckDegreeAsync(int? degreeId, CancellationToken cancellationToken)
    {
        if (!degreeId.HasValue)
        {
            return null;
        }

        return await _degrees.ExistsAsync(degreeId.Value, _tenant.RequireId(), cancellationToken)
            ? null
            : UnknownDegree();
    }

    private static ServiceFailure UnknownDegree() => ServiceFailure.Validation("Invalid degree ID");

    /// Collapses blank form input to null, keeping "not supplied" distinct from "supplied and wrong".
    private static string? NormalizeMobile(string? mobile)
        => string.IsNullOrWhiteSpace(mobile) ? null : mobile.Trim();
}
