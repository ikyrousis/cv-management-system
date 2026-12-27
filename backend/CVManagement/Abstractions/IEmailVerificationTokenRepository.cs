namespace CVManagement.Abstractions;

/// Lookups on issued email verification credentials, by plaintext SHA-256 digest only; the raw token
/// never reaches the database and the digest column carries no converter. Issuing and consuming them
/// is in IUserRepository, because both change the account in the same transaction.
public interface IEmailVerificationTokenRepository
{
    /// The account a still-redeemable token belongs to. Null covers an unknown, used and expired
    /// token identically.
    Task<int?> FindAccountAsync(string tokenHash, DateTime nowUtc, CancellationToken cancellationToken = default);

    /// When the account last received a verification credential, for the per-account cooldown.
    Task<DateTime?> LastIssuedAtAsync(int userId, CancellationToken cancellationToken = default);
}
