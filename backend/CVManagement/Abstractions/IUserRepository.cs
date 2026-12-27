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
    /// Without keep the same rows are written and rolled back, so that an address which already
    /// has an account costs the same work as a new one; its digest must then be a random one.
    Task RegisterWithTenantAsync(User user, EmailVerificationToken token, bool keep, CancellationToken cancellationToken = default);

    /// Resend: stores a fresh credential for the account, or, without keep, writes it and rolls it
    /// back. A credential needs an account to point at and an unknown address has none, so every
    /// call also writes the decoy account and rolls that back. The statements are therefore the
    /// same for every address, and the decoy is never stored.
    Task ReissueVerificationAsync(int? userId, EmailVerificationToken token, User decoy, bool keep, CancellationToken cancellationToken = default);

    /// Forgot password: the same as ReissueVerificationAsync, for a password reset credential.
    Task IssueResetAsync(int? userId, PasswordResetToken token, User decoy, bool keep, CancellationToken cancellationToken = default);

    /// Atomically deactivates the account and revokes every refresh credential it holds: both
    /// effects commit together or neither does. Reached by the holder through
    /// POST /api/auth/deactivate.
    Task<bool> DeactivateWithRevocationAsync(int userId, DateTime revokedAtUtc, CancellationToken cancellationToken = default);

    /// Reopens a deactivated account. False when it is gone.
    Task<bool> ReactivateAsync(int userId, CancellationToken cancellationToken = default);

    /// Consumes the verification token, retires every other unused one and marks the address as
    /// verified, together. False, and nothing changed, when the token is no longer redeemable.
    Task<bool> TryVerifyEmailAsync(int userId, string tokenHash, DateTime nowUtc, CancellationToken cancellationToken = default);

    /// Closure: in one transaction deletes the tenant's candidates and degrees, the account's
    /// refresh and email credentials, the account and the tenant. Every predicate keys on an id,
    /// so no protected column is read or decrypted to remove its row. Retention, recorded:
    /// deactivation keeps the tenant's data until the holder closes the account; closure deletes
    /// it permanently and cannot be undone.
    Task CloseWithTenantAsync(int userId, int tenantId, CancellationToken cancellationToken = default);

    /// Login: stores the new session, and the renewed hash if there is one. False, and nothing
    /// stored, when the account is not active or its hash is no longer the one the password was
    /// checked against. Without that, a login overlapping a reset or a deactivation could leave a
    /// session behind that nothing revokes.
    Task<bool> TryStartSessionAsync(int userId, string checkedPasswordHash, string? renewedPasswordHash, RefreshToken session, CancellationToken cancellationToken = default);

    /// Consumes the reset token and replaces the password hash. Every other unused reset token and
    /// every refresh credential of the account ends in the same transaction. False, and nothing
    /// changed, when the token is no longer redeemable; two resets can never consume one token.
    Task<bool> TryResetPasswordAsync(int userId, string tokenHash, string newPasswordHash, DateTime nowUtc, CancellationToken cancellationToken = default);

    /// The same replacement for a signed-in caller, with the caller's new session stored in the
    /// same transaction. False, and nothing changed, when the account is not active or its hash is
    /// no longer the one the caller's current password was checked against.
    Task<bool> TryChangePasswordAsync(int userId, string checkedPasswordHash, string newPasswordHash, RefreshToken session, DateTime nowUtc, CancellationToken cancellationToken = default);
}
