using CVManagement.Abstractions;
using CVManagement.Data;
using CVManagement.DTOs;
using CVManagement.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace CVManagement.Repositories;

internal sealed class UserRepository : IUserRepository
{
    private readonly ApplicationDbContext _context;

    public UserRepository(ApplicationDbContext context) => _context = context;

    public Task<User?> GetByUsernameAsync(string username, CancellationToken cancellationToken = default)
        => _context.Users.FirstOrDefaultAsync(u => u.Username == username, cancellationToken);

    public Task<User?> FindAsync(int id, CancellationToken cancellationToken = default)
        => _context.Users.FirstOrDefaultAsync(u => u.Id == id, cancellationToken);

    public async Task<int?> GetTenantIdAsync(int userId, CancellationToken cancellationToken = default)
        => await _context.Users
            .Where(u => u.Id == userId)
            .Select(u => u.TenantId)
            .FirstOrDefaultAsync(cancellationToken);

    public Task<User?> GetByLookupHashAsync(byte[] lookupHash, CancellationToken cancellationToken = default)
        => _context.Users.FirstOrDefaultAsync(u => u.EmailLookupHash == lookupHash, cancellationToken);

    public async Task<IReadOnlyList<UserDto>> GetAllAsync(int? page = null, int? pageSize = null, CancellationToken cancellationToken = default)
        => await Paging.Apply(_context.Users.OrderBy(u => u.Id), page, pageSize)
            .Select(u => new UserDto(u.Id, u.Username, u.Role, u.IsActive))
            .ToListAsync(cancellationToken);

    public Task<int> CountAsync(CancellationToken cancellationToken = default)
        => _context.Users.CountAsync(cancellationToken);

    public Task<int> CountActiveInRoleAsync(string role, CancellationToken cancellationToken = default)
        => _context.Users.CountAsync(u => u.IsActive && u.Role == role, cancellationToken);

    public void Add(User user) => _context.Users.Add(user);

    public async Task<bool> AddWhenEmptyAsync(User user, CancellationToken cancellationToken = default)
    {
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

        // UPDLOCK with HOLDLOCK serializes concurrent bootstraps on the Users table: the second
        // transaction blocks until the first commits, then sees a non-empty table and refuses.
        var existing = await _context.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM Users WITH (UPDLOCK, HOLDLOCK)")
            .SingleAsync(cancellationToken);

        if (existing != 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        // The tenant is created inside the same transaction as the account: the first account
        // cannot commit without its owner, so no bootstrap leaves an ownerless row behind.
        var tenant = new Tenant { CreatedAtUtc = DateTime.UtcNow };
        _context.Tenants.Add(tenant);
        await _context.SaveChangesAsync(cancellationToken);

        user.TenantId = tenant.Id;
        _context.Users.Add(user);
        await _context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return true;
    }

    public async Task RegisterWithTenantAsync(User user, EmailVerificationToken token, CancellationToken cancellationToken = default)
    {
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

        // The tenant id is needed before the account row, so the tenant saves first inside the
        // same transaction; account and credential save together after it. If the address digest
        // collides the filtered unique index rejects the save, the transaction rolls back, and
        // nothing half-created survives.
        var tenant = new Tenant { CreatedAtUtc = DateTime.UtcNow };
        _context.Tenants.Add(tenant);
        await _context.SaveChangesAsync(cancellationToken);

        user.TenantId = tenant.Id;
        _context.Users.Add(user);
        token.UserId = 0; // assigned below, once the account has its id

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
            token.UserId = user.Id;
            _context.EmailVerificationTokens.Add(token);
            await _context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new UniqueConstraintViolationException("A database uniqueness constraint was violated.", ex);
        }
    }

    /// One transaction for both effects: the tracked hash update (encrypted at SaveChanges by the
    /// column's converter, the proven write path) and the revocation sweep commit together or not
    /// at all, so a reset can never kill every session while leaving the old password usable,
    /// or the reverse.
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
