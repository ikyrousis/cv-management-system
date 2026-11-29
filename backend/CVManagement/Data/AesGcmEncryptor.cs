using System.Security.Cryptography;
using System.Text;
using CVManagement.Abstractions;

namespace CVManagement.Data;

/// AES-256-GCM with a random nonce per value.
///
/// One instance serves the whole process, and the runtime's GCM implementations do not tolerate
/// concurrent calls on a single AesGcm, so every operation holds the lock for its whole call: the
/// critical section is only the symmetric operation itself.
///
/// Payload: marker(1) | nonce(12) | tag(16) | ciphertext, as base64 for strings and raw for bytes.
/// The context string is additional authenticated data, so a value copied into another column fails to
/// verify. The marker identifies the layout; a payload without it is refused.
internal sealed class AesGcmEncryptor : IEncryptor, IDisposable
{
    private const int KeyBytes = 32;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const byte VersionMarker = 0x01;

    private readonly AesGcm _aes;
    private readonly object _gate = new();

    public AesGcmEncryptor(byte[] key)
    {
        if (key.Length != KeyBytes)
        {
            throw new ArgumentException($"Encryption key must be {KeyBytes} bytes (base64-encoded in configuration).", nameof(key));
        }

        _aes = new AesGcm(key, TagBytes);
    }

    public string EncryptString(string plaintext, string context)
        => Convert.ToBase64String(EncryptBytes(Encoding.UTF8.GetBytes(plaintext), context));

    public string DecryptString(string ciphertext, string context)
    {
        byte[] payload;
        try
        {
            payload = Convert.FromBase64String(ciphertext);
        }
        catch (FormatException ex)
        {
            throw new CryptographicException("Stored value is not valid base64.", ex);
        }

        return Encoding.UTF8.GetString(DecryptBytes(payload, context));
    }

    public byte[] EncryptBytes(byte[] plaintext, string context)
    {
        lock (_gate)
        {
            var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[TagBytes];

            _aes.Encrypt(nonce, plaintext, ciphertext, tag, AdditionalData(context));

            var result = new byte[1 + NonceBytes + TagBytes + ciphertext.Length];
            result[0] = VersionMarker;
            nonce.CopyTo(result, 1);
            tag.CopyTo(result.AsSpan(1 + NonceBytes));
            ciphertext.CopyTo(result.AsSpan(1 + NonceBytes + TagBytes));

            return result;
        }
    }

    public byte[] DecryptBytes(byte[] payload, string context)
    {
        if (payload.Length < 1 + NonceBytes + TagBytes)
        {
            throw new CryptographicException("Payload is too short to contain a marker, nonce and tag.");
        }

        if (payload[0] != VersionMarker)
        {
            throw new CryptographicException("Payload does not start with a known format marker.");
        }

        lock (_gate)
        {
            var nonce = payload.AsSpan(1, NonceBytes);
            var tag = payload.AsSpan(1 + NonceBytes, TagBytes);
            var ciphertext = payload.AsSpan(1 + NonceBytes + TagBytes);
            var plaintext = new byte[ciphertext.Length];

            _aes.Decrypt(nonce, ciphertext, tag, plaintext, AdditionalData(context));

            return plaintext;
        }
    }

    private static byte[] AdditionalData(string context) => Encoding.UTF8.GetBytes(context);

    public void Dispose() => _aes.Dispose();
}
