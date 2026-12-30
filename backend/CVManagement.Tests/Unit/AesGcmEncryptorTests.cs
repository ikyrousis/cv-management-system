using System.Security.Cryptography;
using System.Text;
using CVManagement.Abstractions;
using CVManagement.Data;
using Xunit;

namespace CVManagement.Tests.Unit;

public sealed class AesGcmEncryptorTests : IDisposable
{
    private const string Context = "Candidate.Email";
    private const int Tenant = 258;

    /// Payload: version(1) | key id(1) | nonce(12) | tag(16) | ciphertext.
    private const int NonceStart = 2;
    private const int TagStart = 14;

    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly AesGcmEncryptor _encryptor;

    public AesGcmEncryptorTests() => _encryptor = new AesGcmEncryptor(_key);

    public void Dispose() => _encryptor.Dispose();

    [Fact]
    public void StringRoundTrip_ReturnsPlaintext_AndCiphertextHidesIt()
    {
        var ciphertext = _encryptor.EncryptString("jane@example.com", Tenant, Context);

        Assert.DoesNotContain("@", ciphertext);
        Assert.Equal("jane@example.com", _encryptor.DecryptString(ciphertext, Tenant, Context));
    }

    [Fact]
    public void BytesRoundTrip_ReturnsOriginal()
    {
        var content = Encoding.UTF8.GetBytes("%PDF-1.4 fake cv content");

        var ciphertext = _encryptor.EncryptBytes(content, Tenant, "Candidate.CVFile");

        Assert.NotEqual(content, ciphertext);
        Assert.Equal(content, _encryptor.DecryptBytes(ciphertext, Tenant, "Candidate.CVFile"));
    }

    [Fact]
    public void SameInputHundredTimes_ProducesDistinctCiphertexts()
    {
        var outputs = Enumerable.Range(0, 100)
            .Select(_ => _encryptor.EncryptString("same input", Tenant, Context))
            .Distinct()
            .ToList();

        Assert.Equal(100, outputs.Count);
    }

    [Theory]
    [InlineData(0, "version")]
    [InlineData(1, "key id")]
    [InlineData(NonceStart, "nonce byte")]
    [InlineData(TagStart, "tag byte")]
    [InlineData(30, "first ciphertext byte")]
    [InlineData(45, "last ciphertext byte")]
    public void SingleByteFlipAtAnySegment_IsRefused(int position, string _)
    {
        var payload = _encryptor.EncryptBytes(new byte[16], Tenant, Context);
        payload[position] ^= 0x01;

        Assert.ThrowsAny<CryptographicException>(() => _encryptor.DecryptBytes(payload, Tenant, Context));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(11)]
    [InlineData(27)]
    [InlineData(29)]
    public void TruncatedBelowTheFullHeader_Rejected(int truncateTo)
    {
        var payload = _encryptor.EncryptBytes(new byte[] { 1, 2, 3, 4 }, Tenant, Context);

        Assert.ThrowsAny<CryptographicException>(() => _encryptor.DecryptBytes(payload[..truncateTo], Tenant, Context));
    }

    [Fact]
    public void EmptyPlaintext_StoresHeaderNonceAndTag()
    {
        var payload = _encryptor.EncryptBytes(Array.Empty<byte>(), Tenant, Context);

        Assert.Equal(30, payload.Length);
        Assert.Equal([0x02, 0x01], payload[..2]);
        Assert.Empty(_encryptor.DecryptBytes(payload, Tenant, Context));
    }

    [Theory]
    [InlineData("Candidate.Email", "Candidate.FirstName")]
    [InlineData("Candidate.CVFile", "Candidate.CVFileName")]
    [InlineData("Candidate.Mobile", "Candidate.LastName")]
    public void ValueEncryptedForOneColumn_DoesNotVerifyInAnother(string written, string read)
    {
        var payload = _encryptor.EncryptBytes(Encoding.UTF8.GetBytes("ada@example.com"), Tenant, written);

        Assert.ThrowsAny<CryptographicException>(() => _encryptor.DecryptBytes(payload, Tenant, read));
    }

    /// 513 has the same bytes as 258 in the opposite order.
    [Theory]
    [InlineData(257)]
    [InlineData(513)]
    [InlineData(0)]
    [InlineData(-258)]
    public void ValueEncryptedForOneTenant_DoesNotVerifyForAnother(int other)
    {
        var text = _encryptor.EncryptString("ada@example.com", Tenant, Context);
        var bytes = _encryptor.EncryptBytes([1, 2, 3], Tenant, Context);

        Assert.Equal("authentication failed", Assert.Throws<DecryptionFailedException>(() => _encryptor.DecryptString(text, other, Context)).Reason);
        Assert.Equal("authentication failed", Assert.Throws<DecryptionFailedException>(() => _encryptor.DecryptBytes(bytes, other, Context)).Reason);
    }

    [Fact]
    public void CorruptedBase64String_ThrowsCryptographicException()
    {
        Assert.ThrowsAny<CryptographicException>(() => _encryptor.DecryptString("!!!not-base64!!!", Tenant, Context));
    }

    [Fact]
    public void ValidButForeignBase64String_IsRefused()
    {
        var foreign = Convert.ToBase64String(RandomNumberGenerator.GetBytes(60));

        Assert.ThrowsAny<CryptographicException>(() => _encryptor.DecryptString(foreign, Tenant, Context));
    }

    [Theory]
    [InlineData("")]
    [InlineData("é")]
    [InlineData("中文 èspresso")]
    [InlineData("emoji \U0001F600 \U0001F3C6")]
    [InlineData("a-long-ish.email+tag@sub.domain.example.co.uk")]
    public void AwkwardStrings_RoundTrip(string plaintext)
    {
        Assert.Equal(plaintext, _encryptor.DecryptString(_encryptor.EncryptString(plaintext, Tenant, Context), Tenant, Context));
    }

    [Fact]
    public void OneMegabyte_RoundTripsIntact()
    {
        var big = RandomNumberGenerator.GetBytes(1024 * 1024);

        Assert.Equal(big, _encryptor.DecryptBytes(_encryptor.EncryptBytes(big, Tenant, Context), Tenant, Context));
    }

    [Fact]
    public void KeyBitFlip_CannotDecryptAnotherKeysOutput()
    {
        var tamperedKey = (byte[])_key.Clone();
        tamperedKey[0] ^= 0x01;

        using var other = new AesGcmEncryptor(tamperedKey);
        var ciphertext = _encryptor.EncryptString("secret", Tenant, Context);

        Assert.ThrowsAny<CryptographicException>(() => other.DecryptString(ciphertext, Tenant, Context));
    }

    [Fact]
    public void WrongKeyLengths_Rejected()
    {
        Assert.Throws<ArgumentException>(() => new AesGcmEncryptor(new byte[16]));
        Assert.Throws<ArgumentException>(() => new AesGcmEncryptor(new byte[31]));
        Assert.Throws<ArgumentException>(() => new AesGcmEncryptor(new byte[33]));
    }

    [Fact]
    public void TwoHundredConcurrentRoundTrips_OnSharedInstance_AllSucceed()
    {
        var failures = new System.Collections.Concurrent.ConcurrentBag<int>();

        Parallel.For(0, 200, i =>
        {
            try
            {
                var text = $"concurrent payload {i}";
                if (_encryptor.DecryptString(_encryptor.EncryptString(text, Tenant, Context), Tenant, Context) != text)
                {
                    failures.Add(i);
                }
            }
            catch
            {
                failures.Add(i);
            }
        });

        Assert.Empty(failures);
    }
}
