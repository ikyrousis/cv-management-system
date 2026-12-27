namespace CVManagement.Abstractions;

/// Lookups on issued password reset credentials, by plaintext SHA-256 digest only. Issuing and
/// consuming them is in IUserRepository, because both change the account in the same transaction.
public interface IPasswordResetTokenRepository
{
    /// The verified account a still-redeemable token belongs to. Null covers an unknown, used and
    /// expired token identically.
    Task<int?> FindAccountAsync(string tokenHash, DateTime nowUtc, CancellationToken cancellationToken = default);

    /// When the account last received a reset credential, for the per-account cooldown.
    Task<DateTime?> LastIssuedAtAsync(int userId, CancellationToken cancellationToken = default);
}
