using CVManagement.Abstractions;
using CVManagement.DTOs;
using CVManagement.Entities;
using CVManagement.Results;

namespace CVManagement.Services;

public sealed class DegreeService : IDegreeService
{
    private readonly IDegreeRepository _degrees;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ICurrentTenant _tenant;

    public DegreeService(IDegreeRepository degrees, IUnitOfWork unitOfWork, ICurrentTenant tenant)
    {
        _degrees = degrees;
        _unitOfWork = unitOfWork;
        _tenant = tenant;
    }

    public async Task<PagedResult<DegreeDto>> GetAllAsync(int? page = null, int? pageSize = null, CancellationToken cancellationToken = default)
    {
        var items = await _degrees.GetAllAsync(_tenant.RequireId(), page, pageSize, cancellationToken);
        var totalCount = await _degrees.CountAsync(_tenant.RequireId(), cancellationToken);

        return new PagedResult<DegreeDto> { Items = items, TotalCount = totalCount };
    }

    public async Task<Result<DegreeDto>> GetAsync(int id, CancellationToken cancellationToken = default)
    {
        var degree = await _degrees.GetAsync(id, _tenant.RequireId(), cancellationToken);

        return degree is null
            ? Result<DegreeDto>.Fail(ServiceFailure.NotFound($"Degree {id} was not found."))
            : Result<DegreeDto>.Ok(degree);
    }

    public async Task<Result<DegreeDto>> CreateAsync(DegreeRequest request, CancellationToken cancellationToken = default)
    {
        if (await _degrees.NameTakenAsync(request.Name, _tenant.RequireId(), excludeId: null, cancellationToken))
        {
            return Result<DegreeDto>.Fail(ServiceFailure.Validation("A degree with this name already exists"));
        }

        var degree = new Degree { TenantId = _tenant.RequireId(), Name = request.Name };

        _degrees.Add(degree);

        try
        {
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (UniqueConstraintViolationException)
        {
            return Result<DegreeDto>.Fail(ServiceFailure.Validation("A degree with this name already exists"));
        }

        // Re-read through the single projection so the response always reflects persisted state.
        var created = await _degrees.GetAsync(degree.Id, _tenant.RequireId(), cancellationToken);

        return created is null
            ? Result<DegreeDto>.Fail(ServiceFailure.NotFound($"Degree {degree.Id} was not found after creation."))
            : Result<DegreeDto>.Ok(created);
    }

    public async Task<Result> UpdateAsync(int id, DegreeRequest request, CancellationToken cancellationToken = default)
    {
        var degree = await _degrees.FindAsync(id, _tenant.RequireId(), cancellationToken);
        if (degree is null)
        {
            return Result.Fail(ServiceFailure.NotFound($"Degree {id} was not found."));
        }

        if (await _degrees.NameTakenAsync(request.Name, _tenant.RequireId(), excludeId: id, cancellationToken))
        {
            return Result.Fail(ServiceFailure.Validation("A degree with this name already exists"));
        }

        degree.Name = request.Name;

        try
        {
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (UniqueConstraintViolationException)
        {
            return Result.Fail(ServiceFailure.Validation("A degree with this name already exists"));
        }

        return Result.Success();
    }

    public async Task<Result> DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        // Asked first because a delete waits for a row that is locked, even another tenant's, and that
        // wait would show that the row exists. This read never waits.
        if (!await _degrees.ExistsAsync(id, _tenant.RequireId(), cancellationToken))
        {
            return Result.Fail(ServiceFailure.NotFound($"Degree {id} was not found."));
        }

        var outcome = await _degrees.IsAssignedToCandidatesAsync(id, _tenant.RequireId(), cancellationToken)
            ? DegreeRemoval.InUse
            : await _degrees.RemoveAsync(id, _tenant.RequireId(), cancellationToken);

        return outcome switch
        {
            DegreeRemoval.Removed => Result.Success(),
            DegreeRemoval.InUse => Result.Fail(ServiceFailure.Validation("Cannot delete degree that is assigned to candidates")),
            _ => Result.Fail(ServiceFailure.NotFound($"Degree {id} was not found."))
        };
    }

    public async Task<DegreeCleanupDto> CleanupUnassignedAsync(CancellationToken cancellationToken = default)
    {
        var removed = await _degrees.RemoveUnassignedAsync(_tenant.RequireId(), cancellationToken);

        if (removed.Count == 0)
        {
            return new DegreeCleanupDto
            {
                Message = "No unused degrees found",
                DeletedCount = 0
            };
        }

        return new DegreeCleanupDto
        {
            Message = $"Successfully deleted {removed.Count} unused degrees",
            DeletedCount = removed.Count,
            DeletedDegrees = removed
                .Select(d => new DegreeRefDto { Id = d.Id, Name = d.Name })
                .ToList()
        };
    }
}
