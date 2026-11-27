namespace CVManagement.Services;

/// Bound from the CvBlindIndex configuration section. The key is a third secret, distinct from the
/// encryption key and the signing key, validated at startup and held only by the blind-index seam.
/// A different key produces a different digest over the same address, so it can never be shared with
/// another secret without letting anything that signs or decrypts also forge lookup digests.
public sealed class BlindIndexOptions
{
    public const string SectionName = "CvBlindIndex";

    /// Base64-encoded, exactly 32 bytes; generated with 'openssl rand -base64 32'.
    public string Key { get; set; } = string.Empty;

    public byte[] KeyBytes => Convert.FromBase64String(Key);
}
