namespace CVManagement.Entities;

/// A back-office account. There is no self-registration: the first account arrives through the
/// bootstrap endpoint, the rest are created by an administrator.
public class User
{
    public int Id { get; set; }

    /// The owning tenant. Required: an account without an owner is unrepresentable, and the
    /// tenant id comes from the account row, never from a request.
    public int TenantId { get; set; }

    /// Stored in plaintext by design: it is the login identifier, must support a unique index and
    /// an equality lookup, and is not personal data. The password hash is what stays protected.
    public string Username { get; set; } = string.Empty;

    /// Salted PBKDF2 hash produced by PasswordHasher, encrypted with the column machinery so a
    /// stolen database dump cannot be attacked offline without the encryption key.
    public string PasswordHash { get; set; } = string.Empty;

    /// The account email address, encrypted with the column machinery so SQL Server holds only
    /// ciphertext. Nullable because login still resolves accounts by Username and nothing assigns an
    /// address yet. It is never a lookup target in SQL: equality on randomized ciphertext always
    /// answers false, so every lookup goes through EmailLookupHash.
    public string? Email { get; set; }

    /// A 32-byte HMAC-SHA256 digest of the normalized Email under the blind-index key, stored as
    /// varbinary(32) and carrying the filtered unique index. This is the only lookup path for the
    /// account email and the constraint that allows one account per address. Neither column is
    /// redundant with the other: the ciphertext cannot be searched and the digest cannot be reversed
    /// back to the address.
    public byte[]? EmailLookupHash { get; set; }

    public string Role { get; set; } = string.Empty;

    public bool IsActive { get; set; } = true;

    /// Registration starts every new account unverified; the verification endpoint is the only
    /// thing that flips this flag, and it flips it in the same transaction that consumes the
    /// token. Accounts created before email registration (bootstrap, admin-created) carry no
    /// address to verify, so their creation paths set this to true; the login-side gate on this
    /// flag arrives with the email-login package.
    public bool IsEmailVerified { get; set; }
}
