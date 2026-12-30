namespace CVManagement.Abstractions;

/// Symmetric encryption at the application boundary; the database only ever stores ciphertext.
///
/// The tenant and the column a value belongs to are additional authenticated data, so ciphertext moved to
/// another tenant's row or to another column does not verify. Neither is secret; both must be stable.
public interface IEncryptor
{
    string EncryptString(string plaintext, int tenantId, string column);

    string DecryptString(string ciphertext, int tenantId, string column);

    byte[] EncryptBytes(byte[] plaintext, int tenantId, string column);

    byte[] DecryptBytes(byte[] ciphertext, int tenantId, string column);

    /// Whether a stored value was written in today's format under today's key, judged by its first two
    /// bytes alone. False means that key rotation still has to rewrite it.
    bool IsCurrent(ReadOnlySpan<byte> start);
}
