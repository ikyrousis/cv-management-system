namespace CVManagement.Entities;

/// Single-use, time-limited verification credential. Only its SHA-256 digest is stored, as
/// plaintext with a unique index: a lookup key is never encrypted, because equality on randomized
/// ciphertext always answers false. The raw value travels in the email link and never persists.
public class EmailVerificationToken
{
    public int Id { get; set; }

    public int UserId { get; set; }

    public string TokenHash { get; set; } = string.Empty;

    public DateTime CreatedAtUtc { get; set; }

    public DateTime ExpiresAtUtc { get; set; }

    public DateTime? UsedAtUtc { get; set; }
}
