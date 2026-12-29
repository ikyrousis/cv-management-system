using System.Security.Cryptography;
using CVManagement.Abstractions;
using CVManagement.Data;
using CVManagement.DTOs;
using CVManagement.Entities;
using Microsoft.EntityFrameworkCore;

namespace CVManagement.Repositories;

internal sealed class CandidateRepository : ICandidateRepository
{
    private readonly ApplicationDbContext _context;
    private readonly ILogger<CandidateRepository> _logger;

    public CandidateRepository(ApplicationDbContext context, ILogger<CandidateRepository> logger)
    {
        _context = context;
        _logger = logger;
    }

    public async Task<IReadOnlyList<CandidateDto>> GetAllAsync(int tenantId, int? page = null, int? pageSize = null, CancellationToken cancellationToken = default)
    {
        var query = Paging.Apply(
            Owned(tenantId).OrderBy(c => c.Id).Select(Projections.CandidateToDto),
            page,
            pageSize);

        List<CandidateDto> items;

        try
        {
            items = await query.ToListAsync(cancellationToken);
        }
        catch (Exception ex) when (IsUnreadableData(ex))
        {
            // A page-level failure names no row, so the rows of this page are probed by key to find
            // the ones that are actually unreadable. Reached only on the failure path.
            var culprits = await FindUnreadableRowsAsync(tenantId, page, pageSize, cancellationToken);

            foreach (var id in culprits)
            {
                _logger.LogError(ex, "Candidate {CandidateId} could not be decrypted", id);
            }

            throw new UnreadableStoredDataException(
                "Stored candidate data could not be decrypted.",
                culprits.Count > 0 ? culprits[0] : null,
                ex);
        }

        foreach (var item in items)
        {
            item.FullName = $"{item.FirstName} {item.LastName}";
        }

        return items;
    }

    public Task<int> CountAsync(int tenantId, CancellationToken cancellationToken = default)
        => Owned(tenantId).CountAsync(cancellationToken);

    public async Task<CandidateDto?> GetAsync(int id, int tenantId, CancellationToken cancellationToken = default)
    {
        var candidate = await ReadAsync(id, cancellationToken, () => Owned(tenantId)
            .Where(c => c.Id == id)
            .Select(Projections.CandidateToDto)
            .FirstOrDefaultAsync(cancellationToken));

        if (candidate is not null)
        {
            candidate.FullName = $"{candidate.FirstName} {candidate.LastName}";
        }

        return candidate;
    }

    public Task<Candidate?> FindAsync(int id, int tenantId, CancellationToken cancellationToken = default)
        => ReadAsync(id, cancellationToken, () => Owned(tenantId).FirstOrDefaultAsync(c => c.Id == id, cancellationToken));

    public Task<CvFileDto?> GetCvAsync(int id, int tenantId, CancellationToken cancellationToken = default)
        => ReadAsync(id, cancellationToken, () => Owned(tenantId)
            .Where(c => c.Id == id && c.CVFile != null)
            .Select(c => new CvFileDto
            {
                Content = c.CVFile!,
                FileName = c.CVFileName,
                ContentType = c.CVContentType
            })
            .FirstOrDefaultAsync(cancellationToken));

    public Task<bool> ExistsAsync(int id, int tenantId, CancellationToken cancellationToken = default)
        => Owned(tenantId).AnyAsync(c => c.Id == id, cancellationToken);

    public void Add(Candidate candidate) => _context.Candidates.Add(candidate);

    public async Task<bool> RemoveAsync(int id, int tenantId, CancellationToken cancellationToken = default)
        => await Owned(tenantId).Where(c => c.Id == id).ExecuteDeleteAsync(cancellationToken) == 1;

    public async Task<bool> DetachCvAsync(int id, int tenantId, CancellationToken cancellationToken = default)
        => await Owned(tenantId).Where(c => c.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(c => c.CVFile, (byte[]?)null)
            .SetProperty(c => c.CVFileName, (string?)null)
            .SetProperty(c => c.CVContentType, (string?)null), cancellationToken) == 1;

    /// Every statement here starts from this, so none names a candidate by id alone. The context's
    /// query filter says the same again; it is the backstop and not the check.
    private IQueryable<Candidate> Owned(int tenantId) => _context.Candidates.Where(c => c.TenantId == tenantId);

    /// Reads that touch protected columns report the row by numeric id, never by content.
    private async Task<T> ReadAsync<T>(int id, CancellationToken cancellationToken, Func<Task<T>> read)
    {
        try
        {
            return await read();
        }
        catch (Exception ex) when (IsUnreadableData(ex))
        {
            _logger.LogError(ex, "Candidate {CandidateId} could not be decrypted", id);

            throw new UnreadableStoredDataException("Stored candidate data could not be decrypted.", id, ex);
        }
    }

    private async Task<IReadOnlyList<int>> FindUnreadableRowsAsync(int tenantId, int? page, int? pageSize, CancellationToken cancellationToken)
    {
        var pageIds = await Paging.Apply(Owned(tenantId).OrderBy(c => c.Id).Select(c => c.Id), page, pageSize)
            .ToListAsync(cancellationToken);

        var culprits = new List<int>();

        foreach (var id in pageIds)
        {
            try
            {
                await Owned(tenantId)
                    .Where(c => c.Id == id)
                    .Select(Projections.CandidateToDto)
                    .FirstOrDefaultAsync(cancellationToken);
            }
            catch (Exception ex) when (IsUnreadableData(ex))
            {
                culprits.Add(id);
            }
        }

        return culprits;
    }

    private static bool IsUnreadableData(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is CryptographicException)
            {
                return true;
            }
        }

        return false;
    }
}
