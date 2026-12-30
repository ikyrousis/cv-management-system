namespace CVManagement.Entities;

/// An account, created only through self-service registration: an email address, a password,
/// and a verification link that must be clicked before the account can sign in. The login
/// identifier is the blind-index digest of the email, and every account owns exactly the
/// tenant created with it.
public class User
{
    public int Id { get; set; }

    /// The owning tenant. Required: an account without an owner is unrepresentable, and the
    /// tenant id travels in the access token, never in a request.
    public int TenantId { get; set; }

    /// Salted PBKDF2 hash produced by PasswordHasher, encrypted with the column machinery so a
    /// stolen database dump cannot be attacked offline without the encryption key.
    public ProtectedText PasswordHash { get; set; } = string.Empty;

    /// The account email address in its canonical (seam-normalized) form, encrypted with the
    /// column machinery so SQL Server holds only ciphertext. It is never a lookup target in SQL:
    /// equality on randomized ciphertext always answers false, so every lookup goes through
    /// EmailLookupHash. Required: registration is the only creation path and always assigns it.
    public ProtectedText Email { get; set; } = string.Empty;

    /// A 32-byte HMAC-SHA256 digest of the normalized Email under the blind-index key, stored as
    /// varbinary(32) behind a unique index. This is the login identifier and the only lookup path
    /// for the account email. Neither column is redundant with the other: the ciphertext cannot
    /// be searched and the digest cannot be reversed back to the address.
    public byte[] EmailLookupHash { get; set; } = [];

    public bool IsActive { get; set; } = true;

    /// Every account starts unverified; the verification endpoint is the only thing that flips
    /// this flag, and it flips it in the same save that consumes the credential. Login refuses
    /// an unverified account through the same bare 401 as every other failure.
    public bool IsEmailVerified { get; set; }
}
