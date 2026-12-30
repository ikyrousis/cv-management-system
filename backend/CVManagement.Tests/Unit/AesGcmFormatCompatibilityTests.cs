using System.Security.Cryptography;
using System.Text;
using CVManagement.Abstractions;
using CVManagement.Data;
using Xunit;

namespace CVManagement.Tests.Unit;

/// Freezes the stored-data formats with known-answer vectors produced by an independent AES-256-GCM
/// implementation, so a change to the container layout, the encoding or the additional authenticated
/// data fails loudly instead of silently orphaning stored ciphertext.
///
/// One layout is in force: version 0x02 | key id | nonce | tag | ciphertext. Anything else is refused.
public sealed class AesGcmFormatCompatibilityTests
{
    // Fixed inputs used to derive the vectors below: key = 32 zero bytes (base64), nonce = 000102...0B.
    private static readonly byte[] Key = Convert.FromBase64String("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=");

    /// 0x00000102, so a change of its byte order shows as well.
    private const int Tenant = 258;

    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int HeaderBytes = 2;
    private const int VersionedOverhead = HeaderBytes + NonceBytes + TagBytes;

    // The AAD is the version byte, the key id, the tenant as four bytes, highest first, and the column name.
    // All of these are written under key id 1.
    public static IEnumerable<object[]> VersionedPayloadVectors()
    {
        yield return new object[] { "", "Candidate.Email", "AgEAAQIDBAUGBwgJCgtTMY7cr32UJyydDgKe3ohp" };
        yield return new object[] { "jane@example.com", "Candidate.Email", "AgEAAQIDBAUGBwgJCguLW733fHB8ZYM4uKKqBw+64qpdN0CY95ivCD6A02CxYQ==" };
        yield return new object[] { "The quick brown fox jumps over the lazy dog. 0123456789", "Candidate.FirstName", "AgEAAQIDBAUGBwgJCguMx9gnXW8ti77fqCPr3EGm3KNWcnGI5pqpWDCXknSwLDID0LrV6OKGvOuLfehHLxuEkpzJLR1I3Fy/qqSOjX8wB8CizNC1tA==" };
        yield return new object[] { "wrong column", "Candidate.Mobile", "AgEAAQIDBAUGBwgJCgutQQyCEcO0DZ2RQUXEK8Sf/7lcPGfd7JauDT+L" };
    }

    [Theory]
    [MemberData(nameof(VersionedPayloadVectors))]
    public void DecryptString_VersionedKnownAnswerVector_ReturnsExpectedPlaintext(string expectedPlaintext, string context, string payloadBase64)
    {
        using var encryptor = new AesGcmEncryptor(Key);

        Assert.Equal(expectedPlaintext, encryptor.DecryptString(payloadBase64, Tenant, context));
    }

    /// Both hold jane@example.com and were written correctly, by layouts that are gone.
    [Theory]
    [InlineData("AAECAwQFBgcICQoLwsRWmOsF8JLqvvQnQ3FH/uKqXTdAmPeYrwg+gNNgsWE=", "no version byte")]
    [InlineData("AQABAgMEBQYHCAkKC6jGpxXKA9X0yDsyn3F8ndDiql03QJj3mK8IPoDTYLFh", "version 0x01, without a key id")]
    public void AnEarlierLayout_IsRefused(string payload, string _)
    {
        using var encryptor = new AesGcmEncryptor(Key);

        var failure = Assert.Throws<DecryptionFailedException>(() => encryptor.DecryptString(payload, Tenant, "Candidate.Email"));

        Assert.Equal("unknown format version", failure.Reason);
        Assert.Equal("Candidate.Email", failure.Column);
    }

    // jane@example.com in Candidate.Email under key id 2, whose key is 32 bytes of 0x01.
    private const string SecondPayload = "AgIAAQIDBAUGBwgJCgtpMaYAhOv0YQpQyTmG2RmV0cf7Q2CbfhiTGouhDgqnzg==";
    private static readonly byte[] KeyTwo = Enumerable.Repeat((byte)1, 32).ToArray();

    [Fact]
    public void DuringARotation_BothKeysRead_AndTheNewOneWrites()
    {
        using var encryptor = new AesGcmEncryptor(KeyTwo, 2, Key, 1);

        Assert.Equal("jane@example.com", encryptor.DecryptString(SecondPayload, Tenant, "Candidate.Email"));
        Assert.Equal("jane@example.com", encryptor.DecryptString((string)VersionedPayloadVectors().ElementAt(1)[2], Tenant, "Candidate.Email"));
        Assert.Equal([0x02, 0x02], encryptor.EncryptBytes([1], Tenant, "Candidate.Email")[..2]);
    }

    [Fact]
    public void AKeyIdThatIsNotConfigured_IsRefused_WithoutTryingAnotherKey()
    {
        // Written with this very key, but under the id 3.
        const string UnderIdThree = "AgMAAQIDBAUGBwgJCgtkTCQCOGv92abHXFRqj7z/4qpdN0CY95ivCD6A02CxYQ==";
        using var encryptor = new AesGcmEncryptor(Key);

        Assert.Equal("unknown key id 3", Assert.Throws<DecryptionFailedException>(() => encryptor.DecryptString(UnderIdThree, Tenant, "Candidate.Email")).Reason);
        Assert.Equal("unknown key id 2", Assert.Throws<DecryptionFailedException>(() => encryptor.DecryptString(SecondPayload, Tenant, "Candidate.Email")).Reason);

        using var configured = new AesGcmEncryptor(Key, 3);
        Assert.Equal("jane@example.com", configured.DecryptString(UnderIdThree, Tenant, "Candidate.Email"));
    }

    /// The same key under both ids, so only the authenticated key id can refuse the exchange.
    [Fact]
    public void AKeyIdExchangedForAnotherConfiguredOne_IsRefused()
    {
        using var encryptor = new AesGcmEncryptor(Key, 1, Key, 2);
        var payload = encryptor.EncryptBytes([1, 2, 3], Tenant, "Candidate.Email");
        payload[1] = 2;

        Assert.Equal("authentication failed", Assert.Throws<DecryptionFailedException>(() => encryptor.DecryptBytes(payload, Tenant, "Candidate.Email")).Reason);
    }

    [Theory]
    [InlineData(new byte[] { 2, 2 }, true)]
    [InlineData(new byte[] { 2, 2, 9 }, true)]
    [InlineData(new byte[] { 2, 1 }, false)]
    [InlineData(new byte[] { 1, 2 }, false)]
    [InlineData(new byte[] { 2 }, false)]
    [InlineData(new byte[0], false)]
    public void OnlyTodaysFormatUnderTodaysKey_IsCurrent(byte[] start, bool current)
    {
        using var encryptor = new AesGcmEncryptor(KeyTwo, 2, Key, 1);

        Assert.Equal(current, encryptor.IsCurrent(start));
    }

    [Theory]
    [MemberData(nameof(VersionedPayloadVectors))]
    public void DecryptBytes_VersionedKnownAnswerVector_ReturnsExpectedPlaintext(string expectedPlaintext, string context, string payloadBase64)
    {
        using var encryptor = new AesGcmEncryptor(Key);

        Assert.Equal(Encoding.UTF8.GetBytes(expectedPlaintext), encryptor.DecryptBytes(Convert.FromBase64String(payloadBase64), Tenant, context));
    }

    [Theory]
    [MemberData(nameof(VersionedPayloadVectors))]
    public void DecryptBytes_VersionedPayload_VerifiesOnlyForItsOwnColumn(string expectedPlaintext, string context, string payloadBase64)
    {
        var other = context == "Candidate.Email" ? "Candidate.FirstName" : "Candidate.Email";

        using var encryptor = new AesGcmEncryptor(Key);

        Assert.Equal(Encoding.UTF8.GetBytes(expectedPlaintext), encryptor.DecryptBytes(Convert.FromBase64String(payloadBase64), Tenant, context));
        Assert.ThrowsAny<CryptographicException>(() => encryptor.DecryptBytes(Convert.FromBase64String(payloadBase64), Tenant, other));
    }

    [Theory]
    [InlineData("")]
    [InlineData("hi")]
    [InlineData("jane@example.com")]
    [InlineData("The quick brown fox jumps over the lazy dog. 0123456789")]
    public void EncryptBytes_ProducedPayload_IsDecryptableByReferenceAesGcm_WithTheDocumentedLayout(string plaintext)
    {
        const string context = "Candidate.Email";
        using var encryptor = new AesGcmEncryptor(Key);
        var produced = encryptor.EncryptBytes(Encoding.UTF8.GetBytes(plaintext), Tenant, context);

        // Split the payload exactly as the documented format prescribes and decrypt it with a plain BCL
        // AesGcm instance. Reordering the segments, dropping the header or changing the authenticated
        // context makes the reference tag check fail here.
        Assert.Equal([0x02, 0x01], produced[..HeaderBytes]);
        var nonce = produced.AsSpan(HeaderBytes, NonceBytes);
        var tag = produced.AsSpan(HeaderBytes + NonceBytes, TagBytes);
        var ciphertext = produced.AsSpan(VersionedOverhead);

        using var referenceAes = new AesGcm(Key, TagBytes);
        var recovered = new byte[ciphertext.Length];
        referenceAes.Decrypt(nonce, ciphertext, tag, recovered, [0x02, 0x01, 0, 0, 1, 2, .. Encoding.UTF8.GetBytes(context)]);

        Assert.Equal(Encoding.UTF8.GetBytes(plaintext), recovered);
    }

    [Fact]
    public void Payload_IsThirtyBytesLongerThanThePlaintext_AndNeverTheSameTwice()
    {
        using var encryptor = new AesGcmEncryptor(Key);
        var plaintext = Encoding.UTF8.GetBytes(new string('x', 100));

        var payload = encryptor.EncryptBytes(plaintext, Tenant, "Candidate.Email");

        Assert.Equal(30 + plaintext.Length, payload.Length);
        // The nonce is random per call, and because the GCM keystream is derived from the nonce, the
        // ciphertext differs across calls for identical plaintext as well.
        var payload2 = encryptor.EncryptBytes(plaintext, Tenant, "Candidate.Email");
        Assert.NotEqual(payload[HeaderBytes..(HeaderBytes + NonceBytes)], payload2[HeaderBytes..(HeaderBytes + NonceBytes)]);
        Assert.NotEqual(payload[VersionedOverhead..], payload2[VersionedOverhead..]);
    }

    [Fact]
    public void DecryptString_StringProducedByDifferentInstanceSameKey_Succeeds()
    {
        using var first = new AesGcmEncryptor(Key);
        using var second = new AesGcmEncryptor((byte[])Key.Clone());

        var ciphertext = first.EncryptString("portable@acme.test", Tenant, "Candidate.Email");

        Assert.Equal("portable@acme.test", second.DecryptString(ciphertext, Tenant, "Candidate.Email"));
    }

    [Fact]
    public void DecryptBytes_BytesProducedByDifferentInstanceSameKey_Succeeds()
    {
        using var first = new AesGcmEncryptor(Key);
        using var second = new AesGcmEncryptor((byte[])Key.Clone());
        var content = Encoding.UTF8.GetBytes("%PDF-1.4 portable");

        var ciphertext = first.EncryptBytes(content, Tenant, "Candidate.CVFile");

        Assert.Equal(content, second.DecryptBytes(ciphertext, Tenant, "Candidate.CVFile"));
    }

    [Fact]
    public void EncryptString_OutputIsStandardBase64_NoLineBreaksNoUrlAlphabet()
    {
        using var encryptor = new AesGcmEncryptor(Key);

        var ciphertext = encryptor.EncryptString(new string('ä', 500), Tenant, "Candidate.Email");

        Assert.Matches("^[A-Za-z0-9+/]+={0,2}$", ciphertext);
        Assert.Equal(Convert.ToBase64String(Convert.FromBase64String(ciphertext)), ciphertext);
    }
}
