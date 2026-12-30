using System.Globalization;

namespace CVManagement.Validation;

/// The CvEncryption section: the key that writes, its id, and during a rotation the key before it, which
/// only reads. The id is stored with every value, so an id must never be used again for another key.
public sealed class EncryptionKeys
{
    private const int KeyBytes = 32;

    private EncryptionKeys(byte[] key, byte keyId, byte[]? previousKey, byte? previousKeyId)
    {
        Key = key;
        KeyId = keyId;
        PreviousKey = previousKey;
        PreviousKeyId = previousKeyId;
    }

    public byte[] Key { get; }

    public byte KeyId { get; }

    public byte[]? PreviousKey { get; }

    public byte? PreviousKeyId { get; }

    public bool Contains(byte[] other)
        => Key.AsSpan().SequenceEqual(other) || (PreviousKey is not null && PreviousKey.AsSpan().SequenceEqual(other));

    public static EncryptionKeys Parse(string? key, string? keyId, string? previousKey, string? previousKeyId)
    {
        var current = ParseKey("CvEncryption:Key", key ?? throw new InvalidOperationException(
            "Encryption key 'CvEncryption:Key' is not configured. Set it with " +
            "'dotnet user-secrets set CvEncryption:Key <base64>' (Development) " +
            "or the CvEncryption__Key environment variable. Generate one with 'openssl rand -base64 32'."));
        var currentId = ParseId("CvEncryption:KeyId", keyId);

        // Compose passes an unset variable on as an empty value.
        if (string.IsNullOrWhiteSpace(previousKey) && string.IsNullOrWhiteSpace(previousKeyId))
        {
            return new EncryptionKeys(current, currentId, null, null);
        }

        if (string.IsNullOrWhiteSpace(previousKey) || string.IsNullOrWhiteSpace(previousKeyId))
        {
            throw new InvalidOperationException(
                "CvEncryption:PreviousKey and CvEncryption:PreviousKeyId must be set together, or both left out.");
        }

        var previous = ParseKey("CvEncryption:PreviousKey", previousKey);
        var previousId = ParseId("CvEncryption:PreviousKeyId", previousKeyId);

        if (previousId == currentId)
        {
            throw new InvalidOperationException(
                "CvEncryption:PreviousKeyId must differ from CvEncryption:KeyId. A new key needs an id that was never used.");
        }

        if (previous.AsSpan().SequenceEqual(current))
        {
            throw new InvalidOperationException("CvEncryption:PreviousKey must differ from CvEncryption:Key.");
        }

        return new EncryptionKeys(current, currentId, previous, previousId);
    }

    private static byte[] ParseKey(string setting, string value)
    {
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(value);
        }
        catch (FormatException)
        {
            throw new InvalidOperationException($"{setting} must be a base64-encoded 32-byte key.");
        }

        return bytes.Length == KeyBytes
            ? bytes
            : throw new InvalidOperationException($"{setting} must decode to exactly 32 bytes for AES-256.");
    }

    /// No default: a changed key under an unchanged id makes every older value look tampered with.
    private static byte ParseId(string setting, string? value)
        => byte.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id
            : throw new InvalidOperationException(
                $"{setting} must be a number from 1 to 255. It names the key inside every stored value.");
}
