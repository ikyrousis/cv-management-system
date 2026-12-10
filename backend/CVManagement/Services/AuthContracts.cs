using CVManagement.DTOs;
using CVManagement.Entities;

namespace CVManagement.Services;

/// The access half of a session, as minted by the token provider.
public interface ITokenProvider
{
    AccessTokenResponse IssueToken(User user);
}

/// Raw material for one refresh credential: the value shown once on the wire, the digest that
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
