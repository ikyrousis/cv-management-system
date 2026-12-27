using CVManagement.Abstractions;
using CVManagement.DTOs;
using CVManagement.Entities;
using CVManagement.Results;

namespace CVManagement.Services;

public interface IAuthService
{
    /// Fails with the same bare Unauthorized outcome for an unknown address, a wrong password,
    /// an unverified account and a deactivated account, and every failure costs one password
    /// derivation, so neither the body nor the clock reveals which one it was. A success ends the
    /// session behind the refresh credential the browser held until now, if it sent one, whichever
    /// account that belonged to; a failure leaves it alone.
    Task<Result<IssuedSession>> LoginAsync(LoginRequest request, string? replacedRefreshToken = null, CancellationToken cancellationToken = default);

    /// Exchanges a valid, unrevoked refresh credential for a new access and refresh pair. The
    /// credential arrives through the HttpOnly cookie, never a request body: the controller
    /// reads it and passes the value here. The presented token is revoked on first use;
    /// replaying a revoked one revokes the account's whole chain, because only an attacker can
    /// be holding a used token.
    Task<Result<IssuedSession>> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default);

    /// Logout: revokes the refresh credential the caller presents, and only if it belongs to the
    /// caller. Idempotent and oracle-free, because the caller is already authenticated and a token
    /// that is unknown or somebody else's leaves nothing for them to revoke.
    Task<Result> RevokeAsync(int userId, string refreshToken, CancellationToken cancellationToken = default);

    /// Self-service registration: canonical address and digest from one seam Create call, then
    /// tenant, unverified account and verification credential in one transaction. The response
    /// is identical whether or not the address already existed, and mail goes out only for a
    /// new account. No session is issued by this endpoint.
    Task<Result<MessageDto>> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken = default);

    /// Consumes the presented credential and sets the verified flag in one step, retiring every
    /// other unused credential of the account. Unknown, used and expired tokens answer identically.
    Task<Result<MessageDto>> VerifyEmailAsync(string token, CancellationToken cancellationToken = default);

    /// The holder deactivates their own account: the flag and the refresh sweep commit together
    /// through the retained repository operation. Idempotent, and it answers the same success for
    /// an already-inactive account: the caller is authenticated against their own row, so there
    /// is nothing to disclose. Access tokens issued to the account stop being accepted from the
    /// next request; the bearer validation path checks the account's state per request.
    Task<Result> DeactivateAsync(int userId, CancellationToken cancellationToken = default);

    /// The holder reopens a deactivated account with its own credentials. Success requires the
    /// verified, deactivated account and the correct password; every failure answers the same
    /// bare 401 as login and costs exactly one password derivation, and no session comes out of
    /// this endpoint - the holder logs in afterwards.
    Task<Result> ReactivateAsync(LoginRequest request, CancellationToken cancellationToken = default);

    /// Permanent closure, confirmed by the current password: one transaction deletes the tenant's
    /// candidates and degrees, the account's credentials, the account and the tenant. A wrong
    /// password answers 400 with one fixed message and changes nothing, so a live bearer never
    /// reads the refusal as a dead token.
    Task<Result> CloseAccountAsync(int userId, string password, CancellationToken cancellationToken = default);

    /// Queues a reset link for the account behind the address. The answer is one fixed message for
    /// every address: whether a mail goes out is decided later, by the worker.
    Task<Result<MessageDto>> ForgotPasswordAsync(ForgotPasswordRequest request, CancellationToken cancellationToken = default);

    /// Consumes the token from a reset link and sets the new password, ending every session and every
    /// other reset link of the account. Unknown, used and expired tokens answer identically. No
    /// session comes out of this, and a deactivated account stays deactivated.
    Task<Result<MessageDto>> ResetPasswordAsync(ResetPasswordRequest request, CancellationToken cancellationToken = default);

    /// Replaces the caller's password after checking the current one, ends every session and reset
    /// link of the account, and hands the caller a new session. A wrong current password answers 400
    /// with one fixed message and changes nothing, as for closure.
    Task<Result<IssuedSession>> ChangePasswordAsync(int userId, ChangePasswordRequest request, CancellationToken cancellationToken = default);

    /// Reissues and resends for the account behind the address, subject to the per-account
    /// cooldown. Answers one fixed message for every outcome (unknown, already verified,
    /// cooldown suppressed, sent), so the response cannot enumerate accounts.
    Task<Result<MessageDto>> ResendVerificationAsync(ResendRequest request, CancellationToken cancellationToken = default);
}
