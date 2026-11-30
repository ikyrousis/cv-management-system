using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using CVManagement.Services;
using Microsoft.Extensions.Options;
using Xunit;

namespace CVManagement.Tests.Unit;

/// The account email seam: its normalization policy, its digest, and the shape of its public surface.
/// Every assertion runs through Create or ForLookup, never around them, so the digest is what a caller
/// would really store. Expected digests are recomputed here with a plain HMAC-SHA256 over the canonical
/// address, so the seam is checked against an independent anchor rather than against its own code path.
public sealed class EmailBlindIndexTests
{
    private static readonly byte[] TestKey = Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef");
    private static readonly byte[] OtherKey = Encoding.UTF8.GetBytes("ffffffffffffffffffffffffffffffff");

    private static readonly EmailBlindIndex Seam = NewSeam(TestKey);

    private static EmailBlindIndex NewSeam(byte[] key)
        => new(Options.Create(new BlindIndexOptions { Key = Convert.ToBase64String(key) }));

    private static byte[] IndependentDigest(string canonicalAddress)
        => HMACSHA256.HashData(TestKey, Encoding.UTF8.GetBytes(canonicalAddress));

    [Theory]
    [InlineData(" Ada@Example.COM ", "ada@example.com")]
    [InlineData("ada.lovelace@example.com", "ada.lovelace@example.com")]
    [InlineData("ada+tag@example.com", "ada+tag@example.com")]
    [InlineData("USER@DOMAIN.ORG", "user@domain.org")]
    [InlineData("first.last+label@sub.domain.co.uk", "first.last+label@sub.domain.co.uk")]
    public void Create_PinsTheCanonicalAddressAndItsDigest(string raw, string canonical)
    {
        var identity = Seam.Create(raw);

        Assert.Equal(canonical, identity.Email);
        Assert.Equal(32, identity.LookupHash.Length);
        Assert.Equal(IndependentDigest(canonical), identity.LookupHash);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ada@")]
    [InlineData("ada")]
    [InlineData("@example.com")]
    [InlineData("ada@example")]
    [InlineData("ad\u00e4@example.com")]
    public void Create_RejectsAnAddressThatCannotBeNormalized(string? raw)
    {
        Assert.ThrowsAny<ArgumentException>(() => Seam.Create(raw!));
        Assert.ThrowsAny<ArgumentException>(() => Seam.ForLookup(raw!));
    }

    [Fact]
    public void OverLengthAddress_IsRejected()
    {
        var tooLong = new string('a', 89) + "@example.com";

        Assert.Equal(101, tooLong.Length);
        Assert.ThrowsAny<ArgumentException>(() => Seam.Create(tooLong));
    }

    [Fact]
    public void AddressAtTheMaximumLength_IsAccepted()
    {
        var atLimit = new string('a', 88) + "@example.com";

        Assert.Equal(100, atLimit.Length);
        Assert.Equal(atLimit, Seam.Create(atLimit).Email);
    }

    [Fact]
    public void DotsAndPlusSuffixes_AreNeverFolded()
    {
        // Removing a dot or a '+' label would merge two distinct mailboxes, so the seam keeps them:
        // the two forms below must produce different digests.
        Assert.NotEqual(
            Seam.Create("ada.lovelace@example.com").LookupHash,
            Seam.Create("adalovelace@example.com").LookupHash);

        Assert.NotEqual(
            Seam.Create("ada+tag@example.com").LookupHash,
            Seam.Create("ada@example.com").LookupHash);
    }

    [Fact]
    public void Digest_IsDeterministicForOneAddressUnderOneKey()
    {
        Assert.Equal(Seam.Create("ada@example.com").LookupHash, Seam.Create("ada@example.com").LookupHash);
    }

    [Fact]
    public void Digest_DiffersUnderADifferentKey()
    {
        var otherSeam = NewSeam(OtherKey);

        Assert.NotEqual(
            Seam.Create("ada@example.com").LookupHash,
            otherSeam.Create("ada@example.com").LookupHash);
    }

    [Fact]
    public void CaseVariantsProduceTheSameDigest_TheNormalizationRegression()
    {
        var canonical = Seam.ForLookup("ada@example.com");

        // If ToLowerInvariant were ever dropped, these would diverge, silently splitting one mailbox
        // across two digests. The equality is the regression this test exists to catch.
        Assert.Equal(canonical, Seam.ForLookup("Ada@Example.COM"));
        Assert.Equal(canonical, Seam.ForLookup("  ada@example.com  "));
    }

    [Fact]
    public void CreateAndForLookup_AgreeOnTheSameRawInput_Pairing()
    {
        const string raw = "Ada@Example.com";

        // Registration stores Create's digest; login looks up with ForLookup's. They must be identical.
        Assert.Equal(Seam.Create(raw).LookupHash, Seam.ForLookup(raw));
    }

    [Fact]
    public void Digest_IsExactlyThirtyTwoBytes()
    {
        Assert.Equal(32, Seam.Create("ada@example.com").LookupHash.Length);
        Assert.Equal(32, Seam.ForLookup("ada@example.com").Length);
    }

    [Fact]
    public void Digest_IsNotTheUnkeyedSha256OfTheAddress()
    {
        const string canonical = "ada@example.com";

        var digest = Seam.ForLookup(canonical);
        var unkeyed = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));

        // A keyed digest cannot be answered by a precomputed table of plain SHA-256 hashes.
        Assert.NotEqual(unkeyed, digest);
    }

    [Fact]
    public void IdentityToString_RendersTheDigestAsATypeNameNotAsBytes()
    {
        var identity = Seam.Create("ada@example.com");

        var text = identity.ToString();

        Assert.Contains("System.Byte[]", text);
        Assert.DoesNotContain(Convert.ToBase64String(identity.LookupHash), text);
        Assert.DoesNotContain(Convert.ToHexString(identity.LookupHash), text);
    }

    [Fact]
    public void Seam_ExposesOnlyCreateAndForLookup_AndNoPublicNormalizer()
    {
        var operations = typeof(IEmailBlindIndex)
            .GetMethods()
            .Select(m => m.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(new[] { "Create", "ForLookup" }, operations);

        Assert.DoesNotContain(
            typeof(EmailBlindIndex).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly),
            m => m.Name.Contains("Normaliz", StringComparison.OrdinalIgnoreCase));

        // The normalization step exists but is not reachable from outside the seam.
        var normalize = typeof(EmailBlindIndex).GetMethod(
            "Normalize", BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance);

        Assert.NotNull(normalize);
        Assert.False(normalize!.IsPublic);
    }

    [Fact]
    public void Seam_TakesNoKeyPerCallAndNoLogger()
    {
        var constructor = Assert.Single(typeof(EmailBlindIndex).GetConstructors());
        var parameters = constructor.GetParameters();

        // The key reaches the singleton through bound options only, never as raw bytes and never
        // alongside a logger, so it stays confined exactly as the encryption key is confined.
        var only = Assert.Single(parameters);
        Assert.Equal(typeof(IOptions<BlindIndexOptions>), only.ParameterType);

        foreach (var operation in typeof(IEmailBlindIndex).GetMethods())
        {
            foreach (var parameter in operation.GetParameters())
            {
                Assert.NotEqual(typeof(byte[]), parameter.ParameterType);
                Assert.Equal(typeof(string), parameter.ParameterType);
            }
        }
    }
}
