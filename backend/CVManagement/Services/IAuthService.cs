using CVManagement.DTOs;
using CVManagement.Entities;
using CVManagement.Results;

namespace CVManagement.Services;

public interface IAuthService
{
    /// Fails with the same Unauthorized outcome for an unknown user, a wrong password and a
    /// deactivated account, so the response reveals nothing about which one it was.
    Task<Result<TokenResponse>> LoginAsync(LoginRequest request, CancellationToken cancellationToken = default);

    /// Creates the first and only administrator when no user exists; refuses afterwards.
    Task<Result<TokenResponse>> BootstrapAsync(BootstrapRequest request, CancellationToken cancellationToken = default);

    /// Exchanges a valid, unrevoked refresh credential for a new access and refresh pair. The
    /// presented token is revoked on first use; replaying a revoked one revokes the account's
    /// whole chain, because only an attacker can be holding a used token.
    Task<Result<TokenResponse>> RefreshAsync(RefreshRequest request, CancellationToken cancellationToken = default);

    /// Logout: revokes the refresh credential the caller presents, and only if it belongs to the
    /// caller. Idempotent and oracle-free, because the caller is already authenticated and a token
    /// that is unknown or somebody else's leaves nothing for them to revoke.
    Task<Result> RevokeAsync(int userId, string refreshToken, CancellationToken cancellationToken = default);

    /// Admin-only password reset: replaces the account's stored hash and revokes every refresh
    /// credential it holds in one transaction. Answers 204 and never a session, so the admin
    /// never receives login material for another account.
    Task<Result> ResetPasswordAsync(int id, ResetPasswordRequest request, CancellationToken cancellationToken = default);

    Task<PagedResult<UserDto>> GetAllAsync(int? page = null, int? pageSize = null, CancellationToken cancellationToken = default);

    /// Admin-created accounts join the creating administrator's tenant, which the caller resolves
    /// before the service sees the request; the service never trusts an id from the body.
    Task<Result<UserDto>> CreateUserAsync(CreateUserRequest request, int tenantId, CancellationToken cancellationToken = default);

    Task<Result> DeactivateAsync(int id, CancellationToken cancellationToken = default);

    /// Self-service registration: canonical address and digest from one seam Create call, then
    /// tenant, unverified account and verification credential in one transaction. The response
    /// is identical whether or not the address already existed, and mail goes out only for a
    /// new account. No session is issued by this endpoint.
    Task<Result<MessageDto>> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken = default);

    /// Consumes the presented credential and sets the verified flag in one save (one implicit
    /// transaction). Unknown, used and expired tokens answer identically.
    Task<Result<MessageDto>> VerifyEmailAsync(string token, CancellationToken cancellationToken = default);

    /// Reissues and resends for the account behind the address, subject to the per-account
    /// cooldown. Answers one fixed message for every outcome (unknown, verified, suppressed,
    /// sent), so the response cannot enumerate accounts.
    Task<Result<MessageDto>> ResendVerificationAsync(ResendRequest request, CancellationToken cancellationToken = default);
}

public interface ITokenProvider
{
    AccessTokenResponse IssueToken(User user);
}

/// The freshly minted refresh credential: the raw token, its storage hash and its lifetime
/// window. The raw value crosses the wire once and never reaches persistence.
public sealed record RefreshTokenMaterial(string Token, string TokenHash, DateTime CreatedAtUtc, DateTime ExpiresAtUtc);

public interface IRefreshTokenGenerator
{
    RefreshTokenMaterial Generate();

    /// The storage digest of a presented raw token, so a lookup uses exactly the value that
    /// was hashed when the credential was issued.
    string Hash(string rawToken);
}
