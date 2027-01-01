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

    public CandidateRepository(ApplicationDbContext context) => _context = context;

    public async Task<IReadOnlyList<CandidateDto>> GetAllAsync(int tenantId, int? page = null, int? pageSize = null, CancellationToken cancellationToken = default)
    {
        var query = Paging.Apply(
            Owned(tenantId).OrderBy(c => c.Id).Select(Projections.CandidateToSealed),
            page,
            pageSize);

        var items = new List<CandidateDto>();
        UnreadableStoredDataException? unreadable = null;

        // Goes on after a refused row, so that the log names every one of the page.
        foreach (var row in await query.ToListAsync(cancellationToken))
        {
            try
            {
                items.Add(Projections.ToDto(row, Row(row.Id, tenantId)));
            }
            catch (DecryptionFailedException ex)
            {
                unreadable ??= Unreadable(row.Id, ex);
            }
        }

        return unreadable is null ? items : throw unreadable;
    }

    public Task<int> CountAsync(int tenantId, CancellationToken cancellationToken = default)
        => Owned(tenantId).CountAsync(cancellationToken);

    public Task<CandidateDto?> GetAsync(int id, int tenantId, CancellationToken cancellationToken = default)
        => ReadAsync(id, async () => await Owned(tenantId)
            .Where(c => c.Id == id)
            .Select(Projections.CandidateToSealed)
            .FirstOrDefaultAsync(cancellationToken) is { } candidate
                ? Projections.ToDto(candidate, Row(id, tenantId))
                : null);

    public Task<Candidate?> FindAsync(int id, int tenantId, CancellationToken cancellationToken = default)
        => ReadAsync(id, async () =>
        {
            var candidate = await Owned(tenantId)
                .Where(c => c.Id == id)
                .Select(Projections.CandidateWithoutCv)
                .FirstOrDefaultAsync(cancellationToken);
            if (candidate is null)
            {
                return null;
            }

            // Opened before it is attached, so that opening it is not taken for an edit.
            Row(id, tenantId).Open(candidate);
            _context.Attach(candidate);

            return candidate;
        });

    public Task<CvFileDto?> GetCvAsync(int id, int tenantId, CancellationToken cancellationToken = default)
        => ReadAsync(id, async () =>
        {
            if (await CvReader.ReadAsync(_context, Owned(tenantId).Where(c => c.Id == id), cancellationToken) is not { } cv)
            {
                return null;
            }

            var row = Row(id, tenantId);

            return new CvFileDto
            {
                Content = row.OptionalBytes(cv.Content)!.Value,
                FileName = row.OptionalText(cv.FileName)?.Value,
                ContentType = cv.ContentType
            };
        });

    public Task<bool> ExistsAsync(int id, int tenantId, CancellationToken cancellationToken = default)
        => Owned(tenantId).AnyAsync(c => c.Id == id, cancellationToken);

    public void Add(Candidate candidate) => _context.Candidates.Add(candidate);

    public async Task<bool> RemoveAsync(int id, int tenantId, CancellationToken cancellationToken = default)
        => await Owned(tenantId).Where(c => c.Id == id).ExecuteDeleteAsync(cancellationToken) == 1;

    public async Task<bool> DetachCvAsync(int id, int tenantId, CancellationToken cancellationToken = default)
        => await Owned(tenantId).Where(c => c.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(c => c.CVFile, (ProtectedBytes?)null)
            .SetProperty(c => c.CVFileName, (ProtectedText?)null)
            .SetProperty(c => c.CVContentType, (string?)null), cancellationToken) == 1;

    /// Every statement here starts from this, so none names a candidate by id alone. The context's
    /// query filter says the same again; it is the backstop and not the check.
    private IQueryable<Candidate> Owned(int tenantId) => _context.Candidates.Where(c => c.TenantId == tenantId);

    private RowOpener Row(int id, int tenantId) => new(_context, "Candidates", id, tenantId);

    /// The row is named by its id, never by content. What was refused in it is already in the log.
    private static async Task<T> ReadAsync<T>(int id, Func<Task<T>> read)
    {
        try
        {
            return await read();
        }
        catch (Exception ex) when (IsUnreadableData(ex))
        {
            throw Unreadable(id, ex);
        }
    }

    private static UnreadableStoredDataException Unreadable(int id, Exception ex)
        => new("Stored candidate data could not be decrypted.", id, ex);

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
