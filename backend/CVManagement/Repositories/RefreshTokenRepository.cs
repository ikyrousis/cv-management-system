using CVManagement.Abstractions;
using CVManagement.Data;
using CVManagement.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace CVManagement.Repositories;

internal sealed class RefreshTokenRepository : IRefreshTokenRepository
{
    private readonly ApplicationDbContext _context;

    public RefreshTokenRepository(ApplicationDbContext context) => _context = context;

    public Task<RefreshToken?> FindByHashAsync(string tokenHash, CancellationToken cancellationToken = default)
        // Untracked: a token that lost the race is read twice in one request, and a tracked entity
        // would answer the second read with the state from the first.
        => _context.RefreshTokens.AsNoTracking().FirstOrDefaultAsync(r => r.TokenHash == tokenHash, cancellationToken);

    /// The consume is a single conditional UPDATE under the account's lock: whichever presenter runs
    /// first wins, every concurrent presenter matches zero rows. The successor's insert commits in the same transaction, so a later
    /// containment sweep always sees it and can never miss it.
    public Task<bool> TryReplaceAsync(string presentedTokenHash, DateTime revokedAtUtc, RefreshToken replacement, CancellationToken cancellationToken = default)
        => AccountTransaction.RunAsync(_context, replacement.UserId, async transaction =>
        {
            var consumed = await _context.RefreshTokens
                .Where(r => r.TokenHash == presentedTokenHash && r.RevokedAtUtc == null)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.RevokedAtUtc, revokedAtUtc)
                    .SetProperty(r => r.ReplacedByTokenHash, replacement.TokenHash), cancellationToken) == 1;

            if (!consumed)
            {
                return false;
            }

            _context.RefreshTokens.Add(replacement);
            await _context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return true;
        }, cancellationToken);

    public Task<GraceOutcome> TryUseGraceAsync(string presentedTokenHash, string unusedReplacementHash, DateTime revokedAtUtc, RefreshToken replacement, CancellationToken cancellationToken = default)
        => ContinueInsteadOfAsync(
            presentedTokenHash, unusedReplacementHash, replacement,
            presented => presented.SetProperty(r => r.ReplacedByTokenHash, (string?)null),
            unused => unused
                .SetProperty(r => r.RevokedAtUtc, revokedAtUtc)
                .SetProperty(r => r.ReplacedByTokenHash, replacement.TokenHash)
                .SetProperty(r => r.ReplacedUnused, true),
            cancellationToken);

    /// The presented row ends up exactly as an ordinary rotation leaves one, grace included. The other
    /// one gets no pointer, so presenting it from now on is a replay: two holders cannot keep taking
    /// the session from each other unnoticed.
    public Task<GraceOutcome> TryUseReplacedAsync(string presentedTokenHash, string unusedReplacementHash, DateTime revokedAtUtc, RefreshToken replacement, CancellationToken cancellationToken = default)
        => ContinueInsteadOfAsync(
            presentedTokenHash, unusedReplacementHash, replacement,
            presented => presented
                .SetProperty(r => r.RevokedAtUtc, revokedAtUtc)
                .SetProperty(r => r.ReplacedByTokenHash, replacement.TokenHash)
                .SetProperty(r => r.ReplacedUnused, false),
            unused => unused.SetProperty(r => r.RevokedAtUtc, revokedAtUtc),
            cancellationToken);

    /// The claim is the conditional UPDATE on the presented row's pointer: a second claimer waits for
    /// the account's lock and then matches zero rows. Revoking the
    /// replacement is conditional too, so a replacement used in the meantime undoes the claim instead
    /// of being taken from whoever holds it.
    private Task<GraceOutcome> ContinueInsteadOfAsync(
        string presentedTokenHash,
        string unusedReplacementHash,
        RefreshToken replacement,
        Action<UpdateSettersBuilder<RefreshToken>> claim,
        Action<UpdateSettersBuilder<RefreshToken>> revokeUnused,
        CancellationToken cancellationToken)
        => AccountTransaction.RunAsync(_context, replacement.UserId, async transaction =>
        {
            var claimed = await _context.RefreshTokens
                .Where(r => r.TokenHash == presentedTokenHash && r.ReplacedByTokenHash == unusedReplacementHash)
                .ExecuteUpdateAsync(claim, cancellationToken) == 1;

            if (!claimed)
            {
                return GraceOutcome.AlreadyTaken;
            }

            var unused = await _context.RefreshTokens
                .Where(r => r.TokenHash == unusedReplacementHash && r.RevokedAtUtc == null)
                .ExecuteUpdateAsync(revokeUnused, cancellationToken) == 1;

            if (!unused)
            {
                // Returning without a commit undoes the claim.
                return GraceOutcome.ReplacementSpent;
            }

            _context.RefreshTokens.Add(replacement);
            await _context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return GraceOutcome.Granted;
        }, cancellationToken);

    /// A single conditional UPDATE statement, so the revoked-state check and the write cannot
    /// interleave: two concurrent logout calls cannot both consume one token. The
    /// owning account is part of the predicate, so presenting somebody else's credential matches
    /// zero rows instead of ending their session. A logout that crosses a refresh presents the token
    /// that refresh just rotated; its live replacement is the same session, so that is what ends.
    public Task<bool> TryRevokeByHashForUserAsync(string tokenHash, int userId, DateTime revokedAtUtc, CancellationToken cancellationToken = default)
        => AccountTransaction.RunAsync(_context, userId, async transaction =>
        {
            var ended = await AccountRows.EndSessionAsync(_context, tokenHash, userId, revokedAtUtc, cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return ended;
        }, cancellationToken);

    public Task RevokeAllForUserAsync(int userId, DateTime revokedAtUtc, CancellationToken cancellationToken = default)
        => AccountTransaction.RunAsync(_context, userId, async transaction =>
        {
            await AccountRows.EndSessionsAsync(_context, userId, revokedAtUtc, cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return true;
        }, cancellationToken);
}
