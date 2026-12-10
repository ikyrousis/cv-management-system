using System.Security.Claims;
using CVManagement.Extensions;
using CVManagement.DTOs;
using CVManagement.Services;
using CVManagement.Validation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace CVManagement.Controllers;

/// Login, refresh, reactivation and the registration trio are anonymous by design; each concern
/// carries its own throttle budget so one flow cannot exhaust another's. Logout, deactivation and
/// closure require a live access token and take the account from its claim only; logout is exempt
/// from the throttle, while closure shares the login budget, because a wrong confirmation
/// password repeated indefinitely is the same guessing risk the login policy exists to bound.
[ApiController]
[Route("api/[controller]")]
public sealed class AuthController : ControllerBase
{
    private readonly IAuthService _auth;

    public AuthController(IAuthService auth) => _auth = auth;

    [HttpPost("login")]
    [EnableRateLimiting(RateLimitPolicy.Login)]
    public async Task<ActionResult<TokenResponse>> Login(LoginRequest request, CancellationToken cancellationToken)
        => this.AsResult(await _auth.LoginAsync(request, cancellationToken));

    /// Anonymous by design: the access token is expected to be expired or absent here, so only
    /// the refresh credential authenticates the exchange.
    [HttpPost("refresh")]
    [EnableRateLimiting(RateLimitPolicy.Auth)]
    public async Task<ActionResult<TokenResponse>> Refresh(RefreshRequest request, CancellationToken cancellationToken)
        => this.AsResult(await _auth.RefreshAsync(request, cancellationToken));

    /// Requires a live access token: logout is the holder ending their own session, so it must not
    /// burn the anonymous throttle budget that guards the guessing surface. The account is taken
    /// from the authenticated principal, never from the request body, so a caller can only revoke
    /// a credential that is already theirs.
    [HttpPost("logout")]
    [Authorize]
    [DisableRateLimiting]
    public async Task<IActionResult> Logout(RefreshRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCallerId(out var callerId))
        {
            return Unauthorized();
        }

        return this.AsNoContent(await _auth.RevokeAsync(callerId, request.RefreshToken, cancellationToken));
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
    public async Task<IActionResult> Reactivate(LoginRequest request, CancellationToken cancellationToken)
    {
        return this.AsNoContent(await _auth.ReactivateAsync(request, cancellationToken));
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
    public async Task<IActionResult> Register(RegisterRequest request, CancellationToken cancellationToken)
    {
        var result = await _auth.RegisterAsync(request, cancellationToken);

        return result.IsSuccess
            ? StatusCode(StatusCodes.Status202Accepted, result.Value)
            : this.AsError(result.Failure);
    }

    [HttpPost("verify")]
    [EnableRateLimiting(RateLimitPolicy.Verification)]
    public async Task<ActionResult<MessageDto>> Verify(VerifyRequest request, CancellationToken cancellationToken)
        => this.AsResult(await _auth.VerifyEmailAsync(request.Token, cancellationToken));

    [HttpPost("resend")]
    [EnableRateLimiting(RateLimitPolicy.Verification)]
    public async Task<IActionResult> Resend(ResendRequest request, CancellationToken cancellationToken)
    {
        var result = await _auth.ResendVerificationAsync(request, cancellationToken);

        return result.IsSuccess
            ? StatusCode(StatusCodes.Status202Accepted, result.Value)
            : this.AsError(result.Failure);
    }

    /// The account the access token was issued to. The bearer middleware maps the short-form sub
    /// claim onto NameIdentifier, the mapping every authenticated endpoint reads through,
    /// so a principal without it names no account and no session can be scoped to it.
    private bool TryGetCallerId(out int callerId)
        => int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out callerId);
}
