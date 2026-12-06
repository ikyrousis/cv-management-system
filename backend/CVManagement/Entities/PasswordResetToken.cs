namespace CVManagement.Entities;

/// Single-use, time-limited password reset credential, stored exactly like the verification
/// token: plaintext SHA-256 digest behind a unique index, raw value only in the email link.
/// The reset flow itself arrives with the recovery package; the table exists now so the
/// schema and its guards are complete.
public class PasswordResetToken
{
    public int Id { get; set; }

    public int UserId { get; set; }

    public string TokenHash { get; set; } = string.Empty;

    public DateTime CreatedAtUtc { get; set; }

    public DateTime ExpiresAtUtc { get; set; }

    public DateTime? UsedAtUtc { get; set; }
}
