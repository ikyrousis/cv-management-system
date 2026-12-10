using CVManagement.Entities;

namespace CVManagement.Abstractions;

public interface IUserRepository
{
    /// Tracked user for the login path, found by the blind-index digest of the account email;
    /// decrypts the stored hash for verification. The email itself is never a SQL predicate.
    Task<User?> GetByLookupHashAsync(byte[] lookupHash, CancellationToken cancellationToken = default);

    Task<User?> FindAsync(int id, CancellationToken cancellationToken = default);

    /// Registration: tenant, unverified account and its verification credential are inserted in
    /// one transaction, so a committed account is always owned and always has a live link. A
    /// duplicate address loses on the unique digest index and surfaces as
    /// UniqueConstraintViolationException, which the caller answers identically to success.
    Task RegisterWithTenantAsync(User user, EmailVerificationToken token, CancellationToken cancellationToken = default);

    /// Atomically deactivates the account and revokes every refresh credential it holds: both
    /// effects commit together or neither does. Reached by the holder through
    /// POST /api/auth/deactivate.
    Task<bool> DeactivateWithRevocationAsync(int userId, DateTime revokedAtUtc, CancellationToken cancellationToken = default);

    /// Closure: in one transaction deletes the tenant's candidates and degrees, the account's
    /// refresh and email credentials, the account and the tenant. Every predicate keys on an id,
    /// so no protected column is read or decrypted to remove its row. Retention, recorded:
    /// deactivation keeps the tenant's data until the holder closes the account; closure deletes
    /// it permanently and cannot be undone.
    Task CloseWithTenantAsync(int userId, int tenantId, CancellationToken cancellationToken = default);

    /// Atomically replaces the account's stored hash and revokes every refresh credential it
    /// holds: both effects commit together or neither does. Retained for the recovery package;
    /// unreachable from any endpoint until then.
    Task ResetPasswordAsync(int userId, string newPasswordHash, DateTime revokedAtUtc, CancellationToken cancellationToken = default);
}
