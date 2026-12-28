using CVManagement.Abstractions;
using CVManagement.Data;
using CVManagement.DTOs;
using CVManagement.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace CVManagement.Repositories;

internal sealed class DegreeRepository : IDegreeRepository
{
    /// SQL Server's error for a statement that a foreign key refuses.
    private const int ReferenceViolation = 547;

    private readonly ApplicationDbContext _context;

    public DegreeRepository(ApplicationDbContext context) => _context = context;

    public async Task<IReadOnlyList<DegreeDto>> GetAllAsync(int tenantId, int? page = null, int? pageSize = null, CancellationToken cancellationToken = default)
    {
        var query = Owned(tenantId)
            .OrderBy(d => d.Id)
            .Select(Projections.DegreeToDto);

        query = Paging.Apply(query, page, pageSize);

        return await query.ToListAsync(cancellationToken);
    }

    public Task<int> CountAsync(int tenantId, CancellationToken cancellationToken = default)
        => Owned(tenantId).CountAsync(cancellationToken);

    public async Task<DegreeDto?> GetAsync(int id, int tenantId, CancellationToken cancellationToken = default)
        => await Owned(tenantId)
            .Where(d => d.Id == id)
            .Select(Projections.DegreeToDto)
            .FirstOrDefaultAsync(cancellationToken);

    public Task<Degree?> FindAsync(int id, int tenantId, CancellationToken cancellationToken = default)
        => Owned(tenantId).FirstOrDefaultAsync(d => d.Id == id, cancellationToken);

    public Task<bool> ExistsAsync(int id, int tenantId, CancellationToken cancellationToken = default)
        => Owned(tenantId).AnyAsync(d => d.Id == id, cancellationToken);

    public Task<bool> NameTakenAsync(string name, int tenantId, int? excludeId = null, CancellationToken cancellationToken = default)
    {
        var normalized = name.ToLower();

        var query = Owned(tenantId).Where(d => d.Name.ToLower() == normalized);

        if (excludeId.HasValue)
        {
            query = query.Where(d => d.Id != excludeId.Value);
        }

        return query.AnyAsync(cancellationToken);
    }

    public Task<bool> IsAssignedToCandidatesAsync(int id, int tenantId, CancellationToken cancellationToken = default)
        => _context.Candidates.AnyAsync(c => c.TenantId == tenantId && c.DegreeId == id, cancellationToken);

    public void Add(Degree degree) => _context.Degrees.Add(degree);

    /// A delete locks the degree and then looks for candidates that have it; giving a candidate the
    /// degree locks in the other order. The two can deadlock, and the retry then finds what the other
    /// one did.
    public Task<DegreeRemoval> RemoveAsync(int id, int tenantId, CancellationToken cancellationToken = default)
        => DeadlockRetry.RunAsync(() => TryRemoveAsync(id, tenantId, cancellationToken));

    public Task<IReadOnlyList<Degree>> RemoveUnassignedAsync(int tenantId, CancellationToken cancellationToken = default)
        => DeadlockRetry.RunAsync(() => TryRemoveUnassignedAsync(tenantId, cancellationToken));

    private async Task<DegreeRemoval> TryRemoveAsync(int id, int tenantId, CancellationToken cancellationToken)
    {
        try
        {
            return await Owned(tenantId).Where(d => d.Id == id).ExecuteDeleteAsync(cancellationToken) == 1
                ? DegreeRemoval.Removed
                : DegreeRemoval.NotFound;
        }
        catch (SqlException ex) when (ex.Number == ReferenceViolation)
        {
            return DegreeRemoval.InUse;
        }
    }

    private async Task<IReadOnlyList<Degree>> TryRemoveUnassignedAsync(int tenantId, CancellationToken cancellationToken)
    {
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        var unassigned = await Owned(tenantId)
            .Where(d => !d.Candidates.Any())
            .OrderBy(d => d.Id)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var removed = new List<Degree>();

        // One at a time: a refusal undoes the whole statement, but not the transaction.
        foreach (var degree in unassigned)
        {
            if (await TryRemoveAsync(degree.Id, tenantId, cancellationToken) == DegreeRemoval.Removed)
            {
                removed.Add(degree);
            }
        }

        await transaction.CommitAsync(cancellationToken);

        return removed;
    }

    /// As in CandidateRepository: the check, with the context's query filter behind it.
    private IQueryable<Degree> Owned(int tenantId) => _context.Degrees.Where(d => d.TenantId == tenantId);
}
