using CVManagement.Abstractions;
using CVManagement.Data;
using CVManagement.Entities;
using Microsoft.EntityFrameworkCore;

namespace CVManagement.Repositories;

internal sealed class EmailVerificationTokenRepository : IEmailVerificationTokenRepository
{
    private readonly ApplicationDbContext _context;

    public EmailVerificationTokenRepository(ApplicationDbContext context) => _context = context;

    public void Add(EmailVerificationToken token) => _context.EmailVerificationTokens.Add(token);

    public async Task<EmailVerificationToken?> FindRedeemableAsync(string tokenHash, DateTime nowUtc, CancellationToken cancellationToken = default)
        // Used and expired rows answer exactly like unknown ones: a single null, a single failure.
        => await _context.EmailVerificationTokens
            .Where(t => t.TokenHash == tokenHash && t.UsedAtUtc == null && t.ExpiresAtUtc > nowUtc)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<DateTime?> LastIssuedAtAsync(int userId, CancellationToken cancellationToken = default)
        => await _context.EmailVerificationTokens
            .Where(t => t.UserId == userId)
            .MaxAsync(t => (DateTime?)t.CreatedAtUtc, cancellationToken);

    public async Task<IReadOnlyList<EmailVerificationToken>> GetUnusedForUserAsync(int userId, CancellationToken cancellationToken = default)
        => await _context.EmailVerificationTokens
            .Where(t => t.UserId == userId && t.UsedAtUtc == null)
            .ToListAsync(cancellationToken);
}
