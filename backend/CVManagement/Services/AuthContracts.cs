using CVManagement.DTOs;
using CVManagement.Entities;

namespace CVManagement.Services;

/// The access half of a session, as minted by the token provider.
public interface ITokenProvider
{
    AccessTokenResponse IssueToken(User user);
}

/// The full session as the service layer hands it to the controller: the access half, plus
/// the raw refresh credential for the cookie writer to wrap. Never serialized to the wire;
/// the browser-visible TokenResponse carries no token at all. RefreshLifetime is what the cookie
/// should live for: the refresh window, or less when the session's absolute end comes first.
public sealed record IssuedSession(
    string Token,
    DateTime ExpiresAtUtc,
    string RefreshToken,
    DateTime RefreshExpiresAtUtc,
    TimeSpan RefreshLifetime);

/// Raw material for one refresh credential: the value the cookie carries, the digest that
/// is stored, and the validity window.
public sealed record RefreshTokenMaterial(
    string Token,
    string TokenHash,
    DateTime CreatedAtUtc,
    DateTime ExpiresAtUtc);

/// Issues the rotating refresh credential. Implementations read their own lifetime configuration;
/// email credentials use EmailTokenService, which takes the lifetime per call instead.
public interface IRefreshTokenGenerator
{
    RefreshTokenMaterial Generate();

    string Hash(string rawToken);
}
