using CVManagement.Abstractions;
using CVManagement.Data;
using CVManagement.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace CVManagement.Repositories;

internal sealed class UserRepository : IUserRepository
{
    /// Registration, resend and forgot password end the same way for every address: back to a
    /// savepoint, which undoes the rows that must not stay or nothing at all, and then a commit. A
    /// plain rollback would cost less than a commit, because only a commit writes the log to disk.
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
            token.UserId = user.Id;
            await InsertCredentialAsync(token, cancellationToken);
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

    public Task ReissueVerificationAsync(int? userId, EmailVerificationToken token, User decoy, bool keep, CancellationToken cancellationToken = default)
        => IssueCredentialAsync(userId, token, id => token.UserId = id, decoy, keep, cancellationToken);

    public Task IssueResetAsync(int? userId, PasswordResetToken token, User decoy, bool keep, CancellationToken cancellationToken = default)
        => IssueCredentialAsync(userId, token, id => token.UserId = id, decoy, keep, cancellationToken);

    private async Task IssueCredentialAsync(
        int? userId, object credential, Action<int> assignTo, User decoy, bool keep, CancellationToken cancellationToken)
    {
        const string BeforeDecoy = "before_decoy";
        // An unknown address takes a lock too, because every address costs the same statements. No
        // account has the id 0.
        await using var transaction = await AccountTransaction.BeginAsync(_context, userId ?? 0, cancellationToken);
        await transaction.CreateSavepointAsync(Start, cancellationToken);

        if (userId is { } owner)
        {
            assignTo(owner);
            await InsertCredentialAsync(credential, cancellationToken);
        }

        await transaction.CreateSavepointAsync(BeforeDecoy, cancellationToken);
        await InsertAccountAsync(decoy, cancellationToken);

        if (userId is null)
        {
            assignTo(decoy.Id);
            await InsertCredentialAsync(credential, cancellationToken);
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

    private async Task InsertCredentialAsync(object credential, CancellationToken cancellationToken)
    {
        _context.Add(credential);
        await _context.SaveChangesAsync(cancellationToken);
    }

    /// Deactivation and the refresh sweep in one transaction: both commit or neither does, so an
    /// account can never end up inactive while its sessions still rotate. Neither column is
    /// protected, so the set-based statements stay inside persistence without touching
    /// ciphertext. Reached by the holder's deactivate route; the tenant's data is kept.
    public Task<bool> DeactivateWithRevocationAsync(int userId, DateTime revokedAtUtc, CancellationToken cancellationToken = default)
        => AccountTransaction.RunAsync(_context, userId, async transaction =>
        {
            var accounts = await _context.Users
                .Where(u => u.Id == userId)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false), cancellationToken);

            await AccountRows.EndSessionsAsync(_context, userId, revokedAtUtc, cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return accounts > 0;
        }, cancellationToken);

    public Task<bool> ReactivateAsync(int userId, CancellationToken cancellationToken = default)
        => AccountTransaction.RunAsync(_context, userId, async transaction =>
        {
            var accounts = await _context.Users
                .Where(u => u.Id == userId)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, true), cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return accounts > 0;
        }, cancellationToken);

    public Task<bool> TryVerifyEmailAsync(int userId, string tokenHash, DateTime nowUtc, CancellationToken cancellationToken = default)
        => AccountTransaction.RunAsync(_context, userId, async transaction =>
        {
            var consumed = await _context.EmailVerificationTokens
                .Where(t => t.TokenHash == tokenHash && t.UserId == userId && t.UsedAtUtc == null && t.ExpiresAtUtc > nowUtc)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.UsedAtUtc, nowUtc), cancellationToken) == 1;

            if (!consumed)
            {
                return false;
            }

            await AccountRows.CancelVerificationLinksAsync(_context, userId, nowUtc, cancellationToken);
            await _context.Users
                .Where(u => u.Id == userId)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.IsEmailVerified, true), cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return true;
        }, cancellationToken);

    /// Closure deletes a whole tenant in one transaction: candidates and degrees by tenant, the
    /// account's credentials and the account by id, the tenant last. Every predicate keys on an
    /// id, so no protected column is read or decrypted to remove its row. Retention, recorded:
    /// deactivation keeps tenant data until the holder closes the account; closure is permanent.
    public Task CloseWithTenantAsync(int userId, int tenantId, CancellationToken cancellationToken = default)
        => AccountTransaction.RunAsync(_context, userId, async transaction =>
        {
            // One owner of one tenant: candidates first, because a degree that
            // one of them has cannot be deleted, then the degrees, the account's credentials and the account, and the
            // tenant last because every other row restricts on it. The deletes are set-based and
            // their only predicates are id columns: no protected column is read, decrypted or even
            // named in them. If any statement fails, the transaction rolls back and the tenant is
            // whole again; partial closure is not reachable.
            await _context.Candidates
                .Where(c => c.TenantId == tenantId)
                .ExecuteDeleteAsync(cancellationToken);

            await _context.Degrees
                .Where(d => d.TenantId == tenantId)
                .ExecuteDeleteAsync(cancellationToken);

            await AccountRows.DeleteSessionsAndLinksAsync(_context, userId, cancellationToken);

            await _context.Users
                .Where(u => u.Id == userId)
                .ExecuteDeleteAsync(cancellationToken);

            await _context.Tenants
                .Where(t => t.Id == tenantId)
                .ExecuteDeleteAsync(cancellationToken);

            await transaction.CommitAsync(cancellationToken);

            return true;
        }, cancellationToken);

    public Task<bool> TryStartSessionAsync(int userId, string checkedPasswordHash, string? renewedPasswordHash, RefreshToken session, CancellationToken cancellationToken = default)
        => AccountTransaction.RunAsync(_context, userId, async transaction =>
        {
            if (!IsStill(checkedPasswordHash, await ReadAccountAsync(userId, cancellationToken)))
            {
                return false;
            }

            if (renewedPasswordHash is not null)
            {
                await SetPasswordHashAsync(userId, renewedPasswordHash, cancellationToken);
            }

            _context.RefreshTokens.Add(session);
            await _context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return true;
        }, cancellationToken);

    public Task<bool> TryResetPasswordAsync(int userId, string tokenHash, string newPasswordHash, DateTime nowUtc, CancellationToken cancellationToken = default)
        => AccountTransaction.RunAsync(_context, userId, async transaction =>
        {
            // Judged again here: of two resets with one token, the second waited for the lock and now
            // matches no row. Returning without a commit rolls back.
            var consumed = await _context.PasswordResetTokens
                .Where(t => t.TokenHash == tokenHash && t.UserId == userId && t.UsedAtUtc == null && t.ExpiresAtUtc > nowUtc)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.UsedAtUtc, nowUtc), cancellationToken) == 1;

            if (!consumed)
            {
                return false;
            }

            await ReplacePasswordAsync(userId, newPasswordHash, nowUtc, cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return true;
        }, cancellationToken);

    public Task<bool> TryChangePasswordAsync(int userId, string checkedPasswordHash, string newPasswordHash, RefreshToken session, DateTime nowUtc, CancellationToken cancellationToken = default)
        => AccountTransaction.RunAsync(_context, userId, async transaction =>
        {
            if (!IsStill(checkedPasswordHash, await ReadAccountAsync(userId, cancellationToken)))
            {
                return false;
            }

            await ReplacePasswordAsync(userId, newPasswordHash, nowUtc, cancellationToken);
            _context.RefreshTokens.Add(session);
            await _context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return true;
        }, cancellationToken);

    /// Read under the account's lock, so whatever changed the account last has committed. Untracked,
    /// because the context may already hold the account as it was before.
    private Task<User?> ReadAccountAsync(int userId, CancellationToken cancellationToken)
        => _context.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId, cancellationToken);

    private static bool IsStill(string checkedPasswordHash, User? account)
        => account is { IsActive: true } && account.PasswordHash.Value == checkedPasswordHash;

    private async Task ReplacePasswordAsync(int userId, string newPasswordHash, DateTime nowUtc, CancellationToken cancellationToken)
    {
        await AccountRows.CancelResetLinksAsync(_context, userId, nowUtc, cancellationToken);
        await AccountRows.EndSessionsAsync(_context, userId, nowUtc, cancellationToken);
        await SetPasswordHashAsync(userId, newPasswordHash, cancellationToken);
    }

    /// Not a tracked save, so nothing adds the tenant to the value but this. The account is there: its row
    /// or its reset token was just read under the lock.
    private async Task SetPasswordHashAsync(int userId, string passwordHash, CancellationToken cancellationToken)
    {
        var row = _context.Users.Where(u => u.Id == userId);
        var stored = ((ProtectedText)passwordHash).For(await row.Select(u => u.TenantId).SingleAsync(cancellationToken));
        await row.ExecuteUpdateAsync(s => s.SetProperty(u => u.PasswordHash, stored), cancellationToken);
    }
}
