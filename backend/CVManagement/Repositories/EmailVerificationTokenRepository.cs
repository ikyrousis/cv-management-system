using CVManagement.Abstractions;
using CVManagement.Data;
using Microsoft.EntityFrameworkCore;

namespace CVManagement.Repositories;

internal sealed class EmailVerificationTokenRepository : IEmailVerificationTokenRepository
{
    private readonly ApplicationDbContext _context;

    public EmailVerificationTokenRepository(ApplicationDbContext context) => _context = context;

    public async Task<int?> FindAccountAsync(string tokenHash, DateTime nowUtc, CancellationToken cancellationToken = default)
        => await _context.EmailVerificationTokens
            .Where(t => t.TokenHash == tokenHash && t.UsedAtUtc == null && t.ExpiresAtUtc > nowUtc)
            .Select(t => (int?)t.UserId)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<DateTime?> LastIssuedAtAsync(int userId, CancellationToken cancellationToken = default)
        => await _context.EmailVerificationTokens
            .Where(t => t.UserId == userId)
            .MaxAsync(t => (DateTime?)t.CreatedAtUtc, cancellationToken);
}
