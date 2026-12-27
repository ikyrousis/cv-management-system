using CVManagement.Abstractions;
using CVManagement.Data;
using Microsoft.EntityFrameworkCore;

namespace CVManagement.Repositories;

internal sealed class PasswordResetTokenRepository : IPasswordResetTokenRepository
{
    private readonly ApplicationDbContext _context;

    public PasswordResetTokenRepository(ApplicationDbContext context) => _context = context;

    public async Task<int?> FindAccountAsync(string tokenHash, DateTime nowUtc, CancellationToken cancellationToken = default)
        => await _context.PasswordResetTokens
            .Where(t => t.TokenHash == tokenHash && t.UsedAtUtc == null && t.ExpiresAtUtc > nowUtc
                && _context.Users.Any(u => u.Id == t.UserId && u.IsEmailVerified))
            .Select(t => (int?)t.UserId)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<DateTime?> LastIssuedAtAsync(int userId, CancellationToken cancellationToken = default)
        => await _context.PasswordResetTokens
            .Where(t => t.UserId == userId)
            .MaxAsync(t => (DateTime?)t.CreatedAtUtc, cancellationToken);
}
