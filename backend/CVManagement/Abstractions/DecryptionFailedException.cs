using System.Security.Cryptography;

namespace CVManagement.Abstractions;

/// A stored value that was refused. The reason never contains the value or a key.
public sealed class DecryptionFailedException(string column, string reason, Exception? inner = null)
    : CryptographicException($"{column} could not be decrypted: {reason}.", inner)
{
    public string Column { get; } = column;

    public string Reason { get; } = reason;
}
