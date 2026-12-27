using CVManagement.Abstractions;
using CVManagement.Data;
using CVManagement.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace CVManagement.Repositories;

internal sealed class UserRepository : IUserRepository
{
    /// Registration and resend end the same way for every address: back to a savepoint, which undoes
    /// the rows that must not stay or nothing at all, and then a commit. A plain rollback would cost
    /// less than a commit, because only a commit writes the log to disk.
    private const string Start = "start";

    private readonly ApplicationDbContext _context;

    public UserRepository(ApplicationDbContext context) => _context = context;

    public Task<User?> FindAsync(int id, CancellationToken cancellationToken = default)
        => _context.Users.FirstOrDefaultAsync(u => u.Id == id, cancellationToken);

    public Task<User?> GetByLookupHashAsync(byte[] lookupHash, CancellationToken cancellationToken = default)
        => _context.Users.FirstOrDefaultAsync(u => u.EmailLookupHash == lookupHash, cancellationToken);

    public async Task RegisterWithTenantAsync(User user, EmailVerificationToken token, bool keep, CancellationToken cancellationToken = default)
    {
        const string Inserted = "inserted";
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        await transaction.CreateSavepointAsync(Start, cancellationToken);

        // The tenant id is needed before the account row, so the tenant saves first inside the
        // same transaction; account and credential save together after it. If the address digest
        // collides the unique index rejects the save, the transaction rolls back, and nothing
        // half-created survives. The concurrency mechanism is the unique digest index itself:
        // two racing registrations of one address serialise on it, the loser's save throws, and
        // this method translates that violation into the typed exception callers expect. There
        // is no lock hint here by design - the index is the guarantee.
        try
        {
            await InsertAccountAsync(user, cancellationToken);
            await InsertCredentialAsync(token, user.Id, cancellationToken);
            await transaction.CreateSavepointAsync(Inserted, cancellationToken);
            await transaction.RollbackToSavepointAsync(keep ? Inserted : Start, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new UniqueConstraintViolationException("A database uniqueness constraint was violated.", ex);
        }
    }

    public async Task ReissueVerificationAsync(int? userId, EmailVerificationToken token, User decoy, bool keep, CancellationToken cancellationToken = default)
    {
        const string BeforeDecoy = "before_decoy";
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        await transaction.CreateSavepointAsync(Start, cancellationToken);

        if (userId is { } owner)
        {
            await InsertCredentialAsync(token, owner, cancellationToken);
        }

        await transaction.CreateSavepointAsync(BeforeDecoy, cancellationToken);
        await InsertAccountAsync(decoy, cancellationToken);

        if (userId is null)
        {
            await InsertCredentialAsync(token, decoy.Id, cancellationToken);
        }

        await transaction.RollbackToSavepointAsync(keep && userId is not null ? BeforeDecoy : Start, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// The tenant saves first because the account row needs its id.
    private async Task InsertAccountAsync(User user, CancellationToken cancellationToken)
    {
        var tenant = new Tenant { CreatedAtUtc = DateTime.UtcNow };
        _context.Tenants.Add(tenant);
        await _context.SaveChangesAsync(cancellationToken);

        user.TenantId = tenant.Id;
        _context.Users.Add(user);
        await _context.SaveChangesAsync(cancellationToken);
    }

    private async Task InsertCredentialAsync(EmailVerificationToken token, int userId, CancellationToken cancellationToken)
    {
        token.UserId = userId;
        _context.EmailVerificationTokens.Add(token);
        await _context.SaveChangesAsync(cancellationToken);
    }

    /// Deactivation and the refresh sweep in one transaction: both commit or neither does, so an
    /// account can never end up inactive while its sessions still rotate. Neither column is
    /// protected, so the set-based statements stay inside persistence without touching
    /// ciphertext. Reached by the holder's deactivate route; the tenant's data is kept.
    public async Task<bool> DeactivateWithRevocationAsync(int userId, DateTime revokedAtUtc, CancellationToken cancellationToken = default)
    {
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

        var accounts = await _context.Users
            .Where(u => u.Id == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false), cancellationToken);

        await _context.RefreshTokens
            .Where(r => r.UserId == userId && r.RevokedAtUtc == null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.RevokedAtUtc, revokedAtUtc), cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return accounts > 0;
    }

    /// Closure deletes a whole tenant in one transaction: candidates and degrees by tenant, the
    /// account's credentials and the account by id, the tenant last. Every predicate keys on an
    /// id, so no protected column is read or decrypted to remove its row. Retention, recorded:
    /// deactivation keeps tenant data until the holder closes the account; closure is permanent.
    public async Task CloseWithTenantAsync(int userId, int tenantId, CancellationToken cancellationToken = default)
    {
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

        // One owner of one tenant: children first (the candidate-degree FK goes SetNull, and the
        // candidates are gone anyway), then the account's credentials and the account, and the
        // tenant last because every other row restricts on it. ExecuteDelete issues set-based
        // DELETEs whose only predicates are id columns: no protected column is read, decrypted
        // or even named in the statement. If any statement fails, the transaction rolls back and
        // the tenant is whole again; partial closure is not reachable.
        await _context.Candidates
            .Where(c => c.TenantId == tenantId)
            .ExecuteDeleteAsync(cancellationToken);

        await _context.Degrees
            .Where(d => d.TenantId == tenantId)
            .ExecuteDeleteAsync(cancellationToken);

        await _context.RefreshTokens
            .Where(r => r.UserId == userId)
            .ExecuteDeleteAsync(cancellationToken);

        await _context.EmailVerificationTokens
            .Where(t => t.UserId == userId)
            .ExecuteDeleteAsync(cancellationToken);

        await _context.PasswordResetTokens
            .Where(t => t.UserId == userId)
            .ExecuteDeleteAsync(cancellationToken);

        await _context.Users
            .Where(u => u.Id == userId)
            .ExecuteDeleteAsync(cancellationToken);

        await _context.Tenants
            .Where(t => t.Id == tenantId)
            .ExecuteDeleteAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);
    }

    /// One transaction for both effects: the tracked hash update (encrypted at SaveChanges by the
    /// column's converter, the proven write path) and the revocation sweep commit together or not
    /// at all, so a reset can never kill every session while leaving the old password usable,
    /// or the reverse. Retained for the recovery package; unreachable from endpoints.
    public async Task ResetPasswordAsync(int userId, string newPasswordHash, DateTime revokedAtUtc, CancellationToken cancellationToken = default)
    {
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

        var user = await _context.Users.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken)
            ?? throw new InvalidOperationException($"User {userId} was not found for the password reset.");

        user.PasswordHash = newPasswordHash;

        await _context.RefreshTokens
            .Where(r => r.UserId == userId && r.RevokedAtUtc == null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.RevokedAtUtc, revokedAtUtc), cancellationToken);

        await _context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
