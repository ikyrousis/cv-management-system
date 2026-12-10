using CVManagement.Abstractions;
using CVManagement.DTOs;
using CVManagement.Entities;
using CVManagement.Results;

namespace CVManagement.Services;

public interface IAuthService
{
    /// Fails with the same bare Unauthorized outcome for an unknown address, a wrong password,
    /// an unverified account and a deactivated account, and every failure costs one password
    /// derivation, so neither the body nor the clock reveals which one it was.
    Task<Result<TokenResponse>> LoginAsync(LoginRequest request, CancellationToken cancellationToken = default);

    /// Exchanges a valid, unrevoked refresh credential for a new access and refresh pair. The
    /// presented token is revoked on first use; replaying a revoked one revokes the account's
    /// whole chain, because only an attacker can be holding a used token.
    Task<Result<TokenResponse>> RefreshAsync(RefreshRequest request, CancellationToken cancellationToken = default);

    /// Logout: revokes the refresh credential the caller presents, and only if it belongs to the
    /// caller. Idempotent and oracle-free, because the caller is already authenticated and a token
    /// that is unknown or somebody else's leaves nothing for them to revoke.
    Task<Result> RevokeAsync(int userId, string refreshToken, CancellationToken cancellationToken = default);

    /// Self-service registration: canonical address and digest from one seam Create call, then
    /// tenant, unverified account and verification credential in one transaction. The response
    /// is identical whether or not the address already existed, and mail goes out only for a
    /// new account. No session is issued by this endpoint.
    Task<Result<MessageDto>> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken = default);

    /// Consumes the presented credential and sets the verified flag in one save, retiring every
    /// other unused credential of the account. Unknown, used and expired tokens answer identically.
    Task<Result<MessageDto>> VerifyEmailAsync(string token, CancellationToken cancellationToken = default);

    /// Reissues and resends for the account behind the address, subject to the per-account
    /// cooldown. Answers one fixed message for every outcome (unknown, already verified,
    /// cooldown suppressed, sent), so the response cannot enumerate accounts.
    Task<Result<MessageDto>> ResendVerificationAsync(ResendRequest request, CancellationToken cancellationToken = default);
}
