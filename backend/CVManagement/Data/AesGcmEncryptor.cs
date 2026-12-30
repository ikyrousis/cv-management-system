using System.Buffers.Binary;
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
/// Payload: version(1) | key id(1) | nonce(12) | tag(16) | ciphertext, as base64 for strings and raw
/// for bytes. The version, the key id, the tenant and the column are additional authenticated data, so a
/// value copied to another tenant or column fails to verify. Another version or an unknown key id is refused.
///
/// Values are written under one key. The previous key only reads, until key rotation has rewritten
/// what it wrote.
internal sealed class AesGcmEncryptor : IEncryptor, IDisposable
{
    private const int KeyBytes = 32;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int HeaderBytes = 2;
    private const int OverheadBytes = HeaderBytes + NonceBytes + TagBytes;
    private const byte FormatVersion = 0x02;

    private readonly byte _keyId;
    private readonly Dictionary<byte, AesGcm> _keys = [];
    private readonly object _gate = new();

    public AesGcmEncryptor(byte[] key, byte keyId = 1, byte[]? previousKey = null, byte? previousKeyId = null)
    {
        _keyId = keyId;
        AddKey(keyId, key);

        if (previousKey is not null && previousKeyId is { } id)
        {
            AddKey(id, previousKey);
        }
    }

    private void AddKey(byte id, byte[] key)
    {
        if (key.Length != KeyBytes)
        {
            throw new ArgumentException($"Encryption key must be {KeyBytes} bytes (base64-encoded in configuration).", nameof(key));
        }

        _keys.Add(id, new AesGcm(key, TagBytes));
    }

    public bool IsCurrent(ReadOnlySpan<byte> start)
        => start.Length >= HeaderBytes && start[0] == FormatVersion && start[1] == _keyId;

    public string EncryptString(string plaintext, int tenantId, string column)
        => Convert.ToBase64String(EncryptBytes(Encoding.UTF8.GetBytes(plaintext), tenantId, column));

    public string DecryptString(string ciphertext, int tenantId, string column)
    {
        byte[] payload;
        try
        {
            payload = Convert.FromBase64String(ciphertext);
        }
        catch (FormatException ex)
        {
            throw new DecryptionFailedException(column, "not valid base64", ex);
        }

        return Encoding.UTF8.GetString(DecryptBytes(payload, tenantId, column));
    }

    public byte[] EncryptBytes(byte[] plaintext, int tenantId, string column)
    {
        lock (_gate)
        {
            var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[TagBytes];

            _keys[_keyId].Encrypt(nonce, plaintext, ciphertext, tag, AdditionalData(_keyId, tenantId, column));

            var result = new byte[OverheadBytes + ciphertext.Length];
            result[0] = FormatVersion;
            result[1] = _keyId;
            nonce.CopyTo(result, HeaderBytes);
            tag.CopyTo(result.AsSpan(HeaderBytes + NonceBytes));
            ciphertext.CopyTo(result.AsSpan(OverheadBytes));

            return result;
        }
    }

    public byte[] DecryptBytes(byte[] payload, int tenantId, string column)
    {
        if (payload.Length < OverheadBytes)
        {
            throw new DecryptionFailedException(column, "too short");
        }

        if (payload[0] != FormatVersion)
        {
            throw new DecryptionFailedException(column, "unknown format version");
        }

        if (!_keys.TryGetValue(payload[1], out var key))
        {
            throw new DecryptionFailedException(column, $"unknown key id {payload[1]}");
        }

        lock (_gate)
        {
            var nonce = payload.AsSpan(HeaderBytes, NonceBytes);
            var tag = payload.AsSpan(HeaderBytes + NonceBytes, TagBytes);
            var ciphertext = payload.AsSpan(OverheadBytes);
            var plaintext = new byte[ciphertext.Length];

            try
            {
                key.Decrypt(nonce, ciphertext, tag, plaintext, AdditionalData(payload[1], tenantId, column));
            }
            catch (AuthenticationTagMismatchException ex)
            {
                throw new DecryptionFailedException(column, "authentication failed", ex);
            }

            return plaintext;
        }
    }

    /// The tenant has a fixed length, so no other tenant and column can give the same bytes.
    private static byte[] AdditionalData(byte keyId, int tenantId, string column)
    {
        Span<byte> tenant = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(tenant, tenantId);

        return [FormatVersion, keyId, .. tenant, .. Encoding.UTF8.GetBytes(column)];
    }

    public void Dispose()
    {
        foreach (var key in _keys.Values)
        {
            key.Dispose();
        }
    }
}
