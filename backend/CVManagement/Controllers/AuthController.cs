using System.Security.Claims;
using CVManagement.Extensions;
using CVManagement.DTOs;
using CVManagement.Results;
using CVManagement.Services;
using CVManagement.Validation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace CVManagement.Controllers;

/// Login, refresh, reactivation, the registration trio and password recovery are anonymous by design;
/// each concern carries its own throttle budget so one flow cannot exhaust another's. Logout,
/// deactivation, password change and closure require a live access token and take the account from its
/// claim only; logout throttles only callers without one, while password change, closure and
/// reactivation share the login budget, because a wrong password repeated indefinitely is the same
/// guessing risk the login policy exists to bound.
[ApiController]
[Route("api/[controller]")]
public sealed class AuthController : ControllerBase
{
    private readonly IAuthService _auth;
    private readonly AuthOptions _cookieOptions;

    public AuthController(IAuthService auth, IOptions<AuthOptions> cookieOptions)
    {
        _auth = auth;
        _cookieOptions = cookieOptions.Value;
    }

    // The cookie-carrying routes (login, refresh, logout, change-password) are guarded by the Origin
    // check, which runs ahead of the rate limiter: ambient credentials replace the body as the refresh
    // credential's transport, so a foreign page must not be able to make the browser spend them. The
    // other anonymous routes (reactivate, register, verify, resend, forgot-password, reset-password)
    // read and set no cookie, but each spends a budget held by the visitor's address, so they carry
    // the check to keep a foreign page from exhausting it.

    /// Login hands the access token to the script and the refresh credential to the browser:
    /// the body carries only the access half, and the credential travels back as the HttpOnly
    /// cookie every later refresh rides on. That cookie overwrites the one the browser held, so the
    /// session behind the old one is ended rather than left alive with nobody holding it.
    [HttpPost("login")]
    [EnableRateLimiting(RateLimitPolicy.Login)]
    [RequireAllowedOrigin]
    public async Task<IActionResult> Login(LoginRequest request, CancellationToken cancellationToken)
    {
        var replaced = Request.Cookies[RefreshCookie.NameFor(_cookieOptions)];
        var result = await _auth.LoginAsync(request, replaced, cancellationToken);

        return result.IsSuccess ? IssueWithCookie(result.Value!) : this.AsError(result.Failure);
    }

    /// Anonymous by design: the access token is expected to be expired or absent here, so only
    /// the cookie's refresh credential authenticates the exchange. There is no request body.
    /// Any refusal - no cookie, unknown, revoked, expired, wrong account state - clears the
    /// cookie and answers the same bare 401 as every other refresh failure. One refusal leaves the
    /// cookie alone: a request overtaken by a parallel one, whose answer carries the browser's new
    /// cookie and may land before this one.
    [HttpPost("refresh")]
    [EnableRateLimiting(RateLimitPolicy.Session)]
    [RequireAllowedOrigin]
    public async Task<IActionResult> Refresh(CancellationToken cancellationToken)
    {
        var credential = Request.Cookies[RefreshCookie.NameFor(_cookieOptions)] ?? string.Empty;
        var result = await _auth.RefreshAsync(credential, cancellationToken);

        if (!result.IsSuccess)
        {
            if (result.Failure.Kind != FailureKind.Overtaken)
            {
                ClearRefreshCookie();
            }

            return this.AsError(result.Failure);
        }

        return IssueWithCookie(result.Value!);
    }

    private IActionResult IssueWithCookie(IssuedSession session)
    {
        Response.Cookies.Append(
            RefreshCookie.NameFor(_cookieOptions),
            session.RefreshToken,
            RefreshCookie.Build(_cookieOptions, session.RefreshLifetime));

        return Ok(new TokenResponse(session.Token, session.ExpiresAtUtc));
    }

    private void ClearRefreshCookie()
        => Response.Cookies.Delete(RefreshCookie.NameFor(_cookieOptions), RefreshCookie.Build(_cookieOptions));

    /// Requires a live access token: logout is the holder ending their own session, so a signed-in
    /// caller is exempt from rate limiting - ending a session must never be refused with a 429, and it
    /// must never spend the budget refresh needs. The token is checked here and not by [Authorize],
    /// which runs before the rate limiter: it would answer an anonymous caller before the limiter
    /// could count the request. Challenge gives the same 401 that [Authorize] does. The account is taken
    /// from the authenticated principal, never from the request body, so a caller can only revoke
    /// a credential that is already theirs.
    [HttpPost("logout")]
    [EnableRateLimiting(RateLimitPolicy.Logout)]
    [RequireAllowedOrigin]
    public async Task<IActionResult> Logout(CancellationToken cancellationToken)
    {
        if (!TryGetCallerId(out var callerId))
        {
            return Challenge();
        }

        // The credential comes from the cookie, not the request. No cookie is the state after
        // any other device's logout already burned it, or a plain visit to the app's entry
        // point: revoking nothing and clearing nothing still answers 204, so logout stays
        // oracle-free.
        var credential = Request.Cookies[RefreshCookie.NameFor(_cookieOptions)];
        if (credential is not null)
        {
            // The operation always completes successfully for an authenticated caller; there is
            // no result to render here, so it is awaited directly.
            await _auth.RevokeAsync(callerId, credential, cancellationToken);
        }

        ClearRefreshCookie();
        return NoContent();
    }

    /// The holder closes their own sessions' future: the account goes inactive and every refresh
    /// credential is revoked in the same transaction. Idempotent; the tenant's data stays, and the
    /// holder can reactivate with their password or close the account for good.
    [HttpPost("deactivate")]
    [Authorize]
    [DisableRateLimiting]
    public async Task<IActionResult> Deactivate(CancellationToken cancellationToken)
    {
        if (!TryGetCallerId(out var callerId))
        {
            return Unauthorized();
        }

        return this.AsNoContent(await _auth.DeactivateAsync(callerId, cancellationToken));
    }

    /// Reopens a deactivated account with its own email and password. Anonymous, on the login
    /// budget: it proves the same thing login does, and refuses every failure with the same bare
    /// 401 and the same single derivation. It issues no session; the holder logs in afterwards.
    [HttpPost("reactivate")]
    [EnableRateLimiting(RateLimitPolicy.Login)]
    [RequireAllowedOrigin]
    public async Task<IActionResult> Reactivate(LoginRequest request, CancellationToken cancellationToken)
    {
        return this.AsNoContent(await _auth.ReactivateAsync(request, cancellationToken));
    }

    /// Replaces the caller's password. Every session of the account ends, this one included, so the
    /// answer carries a new one, exactly as login does. A wrong current password answers 400 with one
    /// fixed message. The route shares the login budget: a stolen access token must not become a way
    /// to guess the password.
    [HttpPost("change-password")]
    [Authorize]
    [EnableRateLimiting(RateLimitPolicy.Login)]
    [RequireAllowedOrigin]
    public async Task<IActionResult> ChangePassword(ChangePasswordRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCallerId(out var callerId))
        {
            return Unauthorized();
        }

        var result = await _auth.ChangePasswordAsync(callerId, request, cancellationToken);

        return result.IsSuccess ? IssueWithCookie(result.Value!) : this.AsError(result.Failure);
    }

    /// Permanent closure, confirmed by the current password: the account, its tenant and every
    /// candidate, CV, degree and credential they own are deleted in one transaction. A wrong
    /// password answers 400 with one fixed message and changes nothing. The route shares the
    /// login budget: repeated wrong confirmations are credential guessing.
    [HttpPost("close")]
    [Authorize]
    [EnableRateLimiting(RateLimitPolicy.Login)]
    public async Task<IActionResult> CloseAccount(CloseAccountRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCallerId(out var callerId))
        {
            return Unauthorized();
        }

        return this.AsNoContent(await _auth.CloseAccountAsync(callerId, request.Password, cancellationToken));
    }

    /// 202 with the same body whether or not the address was new; no session comes out of this
    /// endpoint, and mail goes out only for a genuinely new account.
    [HttpPost("register")]
    [EnableRateLimiting(RateLimitPolicy.Registration)]
    [RequireAllowedOrigin]
    public async Task<IActionResult> Register(RegisterRequest request, CancellationToken cancellationToken)
    {
        return AsAccepted(await _auth.RegisterAsync(request, cancellationToken));
    }

    [HttpPost("verify")]
    [EnableRateLimiting(RateLimitPolicy.Verification)]
    [RequireAllowedOrigin]
    public async Task<ActionResult<MessageDto>> Verify(VerifyRequest request, CancellationToken cancellationToken)
        => this.AsResult(await _auth.VerifyEmailAsync(request.Token, cancellationToken));

    [HttpPost("resend")]
    [EnableRateLimiting(RateLimitPolicy.Verification)]
    [RequireAllowedOrigin]
    public async Task<IActionResult> Resend(ResendRequest request, CancellationToken cancellationToken)
    {
        return AsAccepted(await _auth.ResendVerificationAsync(request, cancellationToken));
    }

    /// 202 with the same body for every address. The request never looks the address up; the worker
    /// does, and sends the mail only to a verified account.
    [HttpPost("forgot-password")]
    [EnableRateLimiting(RateLimitPolicy.Recovery)]
    [RequireAllowedOrigin]
    public async Task<IActionResult> ForgotPassword(ForgotPasswordRequest request, CancellationToken cancellationToken)
    {
        return AsAccepted(await _auth.ForgotPasswordAsync(request, cancellationToken));
    }

    /// Sets a new password with the token from a reset link. It ends every session and starts none:
    /// the holder signs in with the new password.
    [HttpPost("reset-password")]
    [EnableRateLimiting(RateLimitPolicy.Recovery)]
    [RequireAllowedOrigin]
    public async Task<ActionResult<MessageDto>> ResetPassword(ResetPasswordRequest request, CancellationToken cancellationToken)
        => this.AsResult(await _auth.ResetPasswordAsync(request, cancellationToken));

    private IActionResult AsAccepted(Result<MessageDto> result)
        => result.IsSuccess
            ? StatusCode(StatusCodes.Status202Accepted, result.Value)
            : this.AsError(result.Failure);

    /// The account the access token was issued to. The bearer middleware maps the short-form sub
    /// claim onto NameIdentifier, the mapping every authenticated endpoint reads through,
    /// so a principal without it names no account and no session can be scoped to it.
    private bool TryGetCallerId(out int callerId)
        => int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out callerId);
}
