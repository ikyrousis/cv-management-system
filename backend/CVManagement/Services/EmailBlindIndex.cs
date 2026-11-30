using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CVManagement.Validation;
using Microsoft.Extensions.Options;

namespace CVManagement.Services;

/// The frozen account email normalization policy and its blind index, private to this one seam.
///
/// The normalization step is exactly: reject null, empty and over-length, trim, validate against
/// Patterns.Email, then lowercase with ToLowerInvariant. Nothing else. Dots, a '+' suffix and every
/// other character are kept as they are, so two distinct addresses are never merged. Patterns.Email
/// is ASCII only, which is what makes ToLowerInvariant sufficient and removes any need for Unicode
/// normalization.
///
/// The digest is HMAC-SHA256 of the normalized address under the blind-index key, returned as 32 raw
/// bytes for the varbinary(32) column. The key is confined to this singleton and never appears in a
/// method signature.
///
/// CHANGING Normalize REQUIRES A REWRITE PASS OVER EVERY STORED DIGEST, NOT A CODE TIDY. The digest
/// cannot be recomputed from the stored container alone, so a change forces one deployment that reads
/// every account, decrypts its address under the unchanged encryption key, re-normalizes it and
/// rewrites User.EmailLookupHash.
public sealed class EmailBlindIndex : IEmailBlindIndex
{
    private const int MaxLength = 100;

    private static readonly Regex EmailPattern = new(Patterns.Email, RegexOptions.CultureInvariant);

    private readonly byte[] _key;

    public EmailBlindIndex(IOptions<BlindIndexOptions> options) => _key = options.Value.KeyBytes;

    public EmailIdentity Create(string rawAddress)
    {
        var canonical = Normalize(rawAddress);

        return new EmailIdentity(canonical, Digest(canonical));
    }

    public byte[] ForLookup(string rawAddress) => Digest(Normalize(rawAddress));

    private static string Normalize(string? rawAddress)
    {
        if (rawAddress is null)
        {
            throw new ArgumentException("An email address is required.", nameof(rawAddress));
        }

        var trimmed = rawAddress.Trim();

        if (trimmed.Length is 0 or > MaxLength)
        {
            throw new ArgumentException(
                $"An email address must be between 1 and {MaxLength} characters.", nameof(rawAddress));
        }

        if (!EmailPattern.IsMatch(trimmed))
        {
            throw new ArgumentException("The value is not a valid email address.", nameof(rawAddress));
        }

        return trimmed.ToLowerInvariant();
    }

    private byte[] Digest(string canonicalAddress)
        => HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(canonicalAddress));
}
