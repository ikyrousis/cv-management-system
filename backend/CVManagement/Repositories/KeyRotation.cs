using System.Runtime.CompilerServices;
using CVManagement.Abstractions;
using CVManagement.Data;
using Microsoft.EntityFrameworkCore;

namespace CVManagement.Repositories;

internal sealed class KeyRotation : IKeyRotation
{
    private const int BatchSize = 500;

    /// Four base64 characters hold the first three bytes of a value.
    private const int StartChars = 4;

    private readonly ApplicationDbContext _context;
    private readonly IEncryptor _encryptor;

    public KeyRotation(ApplicationDbContext context, IEncryptor encryptor)
    {
        _context = context;
        _encryptor = encryptor;
    }

    public async Task<IReadOnlyList<int>> GetTenantsAsync(CancellationToken cancellationToken = default)
        => await _context.Tenants.OrderBy(t => t.Id).Select(t => t.Id).ToListAsync(cancellationToken);

    public Task<int> RewriteAccountsAsync(CancellationToken cancellationToken = default)
        => RewriteAsync(OldAccountsAsync(cancellationToken), id => RewriteAccountAsync(id, cancellationToken));

    public Task<int> RewriteCandidatesAsync(int tenantId, CancellationToken cancellationToken = default)
        => RewriteAsync(OldCandidatesAsync(tenantId, cancellationToken), id => RewriteCandidateAsync(tenantId, id, cancellationToken));

    public async Task<int> CountOldAccountsAsync(CancellationToken cancellationToken = default)
        => await OldAccountsAsync(cancellationToken).CountAsync(cancellationToken);

    public async Task<int> CountOldCandidatesAsync(int tenantId, CancellationToken cancellationToken = default)
        => await OldCandidatesAsync(tenantId, cancellationToken).CountAsync(cancellationToken);

    private async Task<int> RewriteAsync(IAsyncEnumerable<int> ids, Func<int, Task<bool>> rewrite)
    {
        var rewritten = 0;

        await foreach (var id in ids)
        {
            try
            {
                rewritten += await rewrite(id) ? 1 : 0;
            }
            catch (Exception ex) when (IsRefusedValue(ex))
            {
                // Logged where it was read. The row stays as it is and the others go on.
            }
        }

        return rewritten;
    }

    private Task<bool> RewriteAccountAsync(int id, CancellationToken cancellationToken)
        => AccountTransaction.RunAsync(_context, id, async transaction =>
        {
            var row = _context.Users.Where(u => u.Id == id);
            var account = await row.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
            if (account is null)
            {
                return false;
            }

            await row.ExecuteUpdateAsync(s => s
                .SetProperty(u => u.Email, account.Email)
                .SetProperty(u => u.PasswordHash, account.PasswordHash), cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return true;
        }, cancellationToken);

    private Task<bool> RewriteCandidateAsync(int tenantId, int id, CancellationToken cancellationToken)
        => DeadlockRetry.RunAsync(async () =>
        {
            await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
            var row = _context.Candidates.Where(c => c.TenantId == tenantId && c.Id == id);

            // Changes nothing but locks the row, so that an edit made from here on waits and is not
            // overwritten with what is read below.
            if (await row.ExecuteUpdateAsync(s => s.SetProperty(c => c.CreationTime, c => c.CreationTime), cancellationToken) == 0)
            {
                return false;
            }

            // Synchronous on purpose: this loads the CV too, and SqlClient takes seconds to read a large value
            // asynchronously.
            var candidate = row.AsNoTracking().Single();
            await row.ExecuteUpdateAsync(s => s
                .SetProperty(c => c.FirstName, candidate.FirstName)
                .SetProperty(c => c.LastName, candidate.LastName)
                .SetProperty(c => c.Email, candidate.Email)
                .SetProperty(c => c.Mobile, candidate.Mobile)
                .SetProperty(c => c.CVFileName, candidate.CVFileName)
                .SetProperty(c => c.CVFile, candidate.CVFile), cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return true;
        });

    private IAsyncEnumerable<int> OldAccountsAsync(CancellationToken cancellationToken)
        => OldRowsAsync(async after =>
            (await _context.Set<StoredUser>()
                .Where(u => u.Id > after)
                .OrderBy(u => u.Id)
                .Take(BatchSize)
                .Select(u => new
                {
                    u.Id,
                    Email = u.Email.Substring(0, StartChars),
                    PasswordHash = u.PasswordHash.Substring(0, StartChars)
                })
                .ToListAsync(cancellationToken))
            .Select(u => (u.Id, IsCurrent(u.Email) && IsCurrent(u.PasswordHash)))
            .ToList(), cancellationToken);

    private IAsyncEnumerable<int> OldCandidatesAsync(int tenantId, CancellationToken cancellationToken)
        => OldRowsAsync(async after =>
            (await _context.Set<StoredCandidate>()
                .Where(c => c.TenantId == tenantId && c.Id > after)
                .OrderBy(c => c.Id)
                .Take(BatchSize)
                .Select(c => new
                {
                    c.Id,
                    FirstName = c.FirstName.Substring(0, StartChars),
                    LastName = c.LastName.Substring(0, StartChars),
                    Email = c.Email.Substring(0, StartChars),
                    Mobile = c.Mobile!.Substring(0, StartChars),
                    CVFileName = c.CVFileName!.Substring(0, StartChars),
                    HasCV = c.CVFile != null,
                    CVVersion = (byte?)c.CVFile![0],
                    CVKeyId = (byte?)c.CVFile![1]
                })
                .ToListAsync(cancellationToken))
            .Select(c => (c.Id, IsCurrent(c.FirstName) && IsCurrent(c.LastName) && IsCurrent(c.Email)
                && IsCurrent(c.Mobile) && IsCurrent(c.CVFileName)
                && (!c.HasCV || _encryptor.IsCurrent([c.CVVersion ?? 0, c.CVKeyId ?? 0]))))
            .ToList(), cancellationToken);

    /// Walks the table by id, a batch at a time, and yields the rows that are not current.
    private static async IAsyncEnumerable<int> OldRowsAsync(
        Func<int, Task<List<(int Id, bool IsCurrent)>>> readBatch, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (var after = 0; ;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = await readBatch(after);
            foreach (var row in batch.Where(row => !row.IsCurrent))
            {
                yield return row.Id;
            }

            if (batch.Count < BatchSize)
            {
                yield break;
            }

            after = batch[^1].Id;
        }
    }

    /// An empty column needs no rewriting.
    private bool IsCurrent(string? start)
    {
        Span<byte> bytes = stackalloc byte[3];

        return start is null || (Convert.TryFromBase64String(start, bytes, out var written) && _encryptor.IsCurrent(bytes[..written]));
    }

    private static bool IsRefusedValue(Exception? exception)
        => exception is not null && (exception is DecryptionFailedException || IsRefusedValue(exception.InnerException));
}
