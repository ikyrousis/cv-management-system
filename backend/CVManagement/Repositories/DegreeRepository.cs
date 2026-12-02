using CVManagement.Abstractions;
using CVManagement.Data;
using CVManagement.DTOs;
using CVManagement.Entities;
using Microsoft.EntityFrameworkCore;

namespace CVManagement.Repositories;

internal sealed class DegreeRepository : IDegreeRepository
{
    private readonly ApplicationDbContext _context;

    public DegreeRepository(ApplicationDbContext context) => _context = context;

    public async Task<IReadOnlyList<DegreeDto>> GetAllAsync(int? page = null, int? pageSize = null, CancellationToken cancellationToken = default)
    {
        var query = _context.Degrees
            .OrderBy(d => d.Id)
            .Select(Projections.DegreeToDto);

        query = Paging.Apply(query, page, pageSize);

        return await query.ToListAsync(cancellationToken);
    }

    public Task<int> CountAsync(CancellationToken cancellationToken = default)
        => _context.Degrees.CountAsync(cancellationToken);

    public async Task<DegreeDto?> GetAsync(int id, CancellationToken cancellationToken = default)
        => await _context.Degrees
            .Where(d => d.Id == id)
            .Select(Projections.DegreeToDto)
            .FirstOrDefaultAsync(cancellationToken);

    public Task<Degree?> FindAsync(int id, CancellationToken cancellationToken = default)
        => _context.Degrees.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);

    public Task<bool> ExistsAsync(int id, CancellationToken cancellationToken = default)
        => _context.Degrees.AnyAsync(d => d.Id == id, cancellationToken);

    public Task<bool> NameTakenAsync(string name, int tenantId, int? excludeId = null, CancellationToken cancellationToken = default)
    {
        var normalized = name.ToLower();

        var query = _context.Degrees.Where(d => d.TenantId == tenantId && d.Name.ToLower() == normalized);

        if (excludeId.HasValue)
        {
            query = query.Where(d => d.Id != excludeId.Value);
        }

        return query.AnyAsync(cancellationToken);
    }

    public Task<bool> IsAssignedToCandidatesAsync(int id, CancellationToken cancellationToken = default)
        => _context.Candidates.AnyAsync(c => c.DegreeId == id, cancellationToken);

    public async Task<IReadOnlyList<Degree>> GetUnassignedAsync(int tenantId, CancellationToken cancellationToken = default)
        => await _context.Degrees
            .Where(d => d.TenantId == tenantId && !d.Candidates.Any())
            .ToListAsync(cancellationToken);

    public void Add(Degree degree) => _context.Degrees.Add(degree);

    public void Remove(Degree degree) => _context.Degrees.Remove(degree);

    public void RemoveRange(IEnumerable<Degree> degrees) => _context.Degrees.RemoveRange(degrees);
}
