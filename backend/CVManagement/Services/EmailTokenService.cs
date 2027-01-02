using System.Security.Cryptography;
using System.Text;

namespace CVManagement.Services;

/// The issued email credential: the raw value goes into the link, only its SHA-256 digest is
/// ever stored, and the expiry is computed from the lifetime the caller passed in.
public sealed record EmailTokenMaterial(
    string Raw,
    string Hash,
    DateTime CreatedAtUtc,
    DateTime ExpiresAtUtc);

/// Issues single-use email credentials for verification and password reset. Separate from
/// RefreshTokenGenerator because the lifetimes differ: here the caller passes it, and none is read
/// from options.
public sealed class EmailTokenService
{
    private const int TokenByteLength = 32;
    private readonly TimeProvider _clock;

    public EmailTokenService(TimeProvider clock) => _clock = clock;

    public EmailTokenMaterial Issue(TimeSpan lifetime)
    {
        var now = _clock.GetUtcNow();

        // 256 bits of CSPRNG, base64url on the wire, same shape as the refresh credential.
        var raw = Convert.ToBase64String(RandomNumberGenerator.GetBytes(TokenByteLength))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

        return new EmailTokenMaterial(raw, Hash(raw), now.UtcDateTime, now.Add(lifetime).UtcDateTime);
    }

    /// The plaintext digest that is stored and looked up. Never attach a converter to this
    /// column: it is a lookup key.
    public static string Hash(string rawToken) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken)));
}
