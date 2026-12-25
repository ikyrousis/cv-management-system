namespace CVManagement.Entities;

/// A single-use refresh credential. The API stores only the SHA-256 hash of the raw token, so a
/// stolen database file cannot be replayed against the API. Every use rotates the credential, and
/// replaying a revoked one revokes every token the account holds, outside a short grace right after
/// the rotation.
public class RefreshToken
{
    public int Id { get; set; }

    public int UserId { get; set; }

    public User? User { get; set; }

    /// Plaintext by design: it is the unique lookup key, and it is already a
    /// one-way digest of a 256-bit random value, so there is nothing to protect by encrypting it.
    public string TokenHash { get; set; } = string.Empty;

    /// When the chain's login happened, copied unchanged by every rotation. It bounds the whole
    /// session however often it is renewed; CreatedAtUtc only dates this one credential.
    public DateTime SessionStartedAtUtc { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public DateTime ExpiresAtUtc { get; set; }

    /// Set at first use, at logout and at deactivation. A replay while the token is unexpired is
    /// theft-shaped, and containment revokes the account's whole chain.
    public DateTime? RevokedAtUtc { get; set; }

    /// Digest of the credential that replaced this one, set by rotation or by the grace: a token ended
    /// by logout, deactivation or containment has none. It is also the rotation's single grace use, so
    /// taking the grace clears it.
    public string? ReplacedByTokenHash { get; set; }

    /// True when the grace replaced this credential before it was ever used. The browser may still be
    /// the one holding it, if its answer landed after the later one, so presenting it is not a replay
    /// until the credential that replaced it has been used.
    public bool ReplacedUnused { get; set; }
}
