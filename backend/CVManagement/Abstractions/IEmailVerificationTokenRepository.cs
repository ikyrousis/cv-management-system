using CVManagement.Entities;

namespace CVManagement.Abstractions;

/// Persistence for issued email verification credentials. Lookups go by the plaintext SHA-256
/// digest only; the raw token never reaches the database and the digest column carries no
/// converter.
public interface IEmailVerificationTokenRepository
{
    void Add(EmailVerificationToken token);

    /// The tracked, still-redeemable row for a digest: unused and not expired at nowUtc, and
    /// belonging to an account that exists. Null means "nothing to consume", which covers an
    /// unknown, used and expired token identically.
    Task<EmailVerificationToken?> FindRedeemableAsync(string tokenHash, DateTime nowUtc, CancellationToken cancellationToken = default);

    /// When the account last received a verification credential, for the per-account cooldown.
    Task<DateTime?> LastIssuedAtAsync(int userId, CancellationToken cancellationToken = default);

    /// Every unused credential of the account, tracked: verifying one retires all of them in
    /// the same save, so no superseded link stays live after the account is verified.
    Task<IReadOnlyList<EmailVerificationToken>> GetUnusedForUserAsync(int userId, CancellationToken cancellationToken = default);
}
