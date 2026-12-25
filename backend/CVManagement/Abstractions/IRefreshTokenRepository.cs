using CVManagement.Entities;

namespace CVManagement.Abstractions;

/// What became of a replaced token's claim to continue its session.
public enum GraceOutcome
{
    /// This call got it: the unused replacement is revoked and the new one stored.
    Granted,

    /// Another call got it first.
    AlreadyTaken,

    /// The replacement has been used or ended, so the token presented is a replay.
    ReplacementSpent
}

public interface IRefreshTokenRepository
{
    /// The stored record for a presented hash as it is now, or null. No expiry or revocation
    /// filtering: the service decides what each stored state means.
    Task<RefreshToken?> FindByHashAsync(string tokenHash, CancellationToken cancellationToken = default);

    /// Atomic first-use consumption with replacement: the revoke and the successor's insert commit
    /// as one unit, and the consume is a single conditional UPDATE evaluated under the row lock,
    /// so two concurrent presentations cannot both succeed and a replay cannot race past the
    /// containment that follows it.
    Task<bool> TryReplaceAsync(string presentedTokenHash, DateTime revokedAtUtc, RefreshToken replacement, CancellationToken cancellationToken = default);

    /// Atomic single use of the grace a rotation leaves behind: claims it from the presented token,
    /// revokes the replacement that was never used, and stores the new one, as one unit. Whichever
    /// call claims it first wins, and any failure leaves every row as it was. The revoked
    /// replacement is marked as replaced unused, because the browser may yet present it.
    Task<GraceOutcome> TryUseGraceAsync(string presentedTokenHash, string unusedReplacementHash, DateTime revokedAtUtc, RefreshToken replacement, CancellationToken cancellationToken = default);

    /// Atomic first use of a credential the grace had replaced unused: rotates it as if it had never
    /// been replaced, and revokes the one that replaced it, for good. Same outcomes and the same
    /// all-or-nothing rule as the grace.
    Task<GraceOutcome> TryUseReplacedAsync(string presentedTokenHash, string unusedReplacementHash, DateTime revokedAtUtc, RefreshToken replacement, CancellationToken cancellationToken = default);

    /// Atomic single-session revocation, used by logout: one conditional UPDATE over the digest and
    /// the owning account, so the outcome reports whether this call was the one that revoked it
    /// and a credential belonging to somebody else simply matches no row. When the presented token
    /// has just been rotated, its unused replacement is what gets revoked, which ends the grace too.
    Task<bool> TryRevokeByHashForUserAsync(string tokenHash, int userId, DateTime revokedAtUtc, CancellationToken cancellationToken = default);

    /// Containment: kills every token the account holds, used when a revoked token is replayed.
    Task RevokeAllForUserAsync(int userId, DateTime revokedAtUtc, CancellationToken cancellationToken = default);

    void Add(RefreshToken token);
}
