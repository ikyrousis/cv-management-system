using CVManagement.Extensions;
using CVManagement.DTOs;
using System.ComponentModel.DataAnnotations;
using CVManagement.Services;
using CVManagement.Validation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CVManagement.Controllers;

/// Account management is the only surface with a role requirement.
[ApiController]
[Route("api/[controller]")]
[Authorize(Roles = AuthLimits.AdminRole)]
public sealed class UsersController : ControllerBase
{
    private readonly IAuthService _auth;
    private readonly ICallerTenantResolver _tenantResolver;

    public UsersController(IAuthService auth, ICallerTenantResolver tenantResolver)
    {
        _auth = auth;
        _tenantResolver = tenantResolver;
    }

    [HttpGet]
    public async Task<ActionResult<IEnumerable<UserDto>>> GetUsers(
        [FromQuery][Range(1, int.MaxValue)] int? page,
        [FromQuery][Range(1, PagingLimits.MaxPageSize)] int? pageSize,
        CancellationToken cancellationToken)
    {
        var result = await _auth.GetAllAsync(page, pageSize, cancellationToken);

        Response.Headers["X-Total-Count"] = result.TotalCount.ToString();

        return Ok(result.Items);
    }

    [HttpPost]
    public async Task<IActionResult> CreateUser(CreateUserRequest request, CancellationToken cancellationToken)
    {
        // New accounts join the creating administrator's tenant; the value never comes from the body.
        var tenantId = await _tenantResolver.ResolveTenantIdAsync(User, cancellationToken);
        if (tenantId is null)
        {
            return Unauthorized();
        }

        var result = await _auth.CreateUserAsync(request, tenantId.Value, cancellationToken);

        return result.IsSuccess
            ? StatusCode(StatusCodes.Status201Created, result.Value)
            : this.AsError(result.Failure);
    }

    [HttpPost("{id:int}/deactivate")]
    public async Task<IActionResult> DeactivateUser(int id, CancellationToken cancellationToken)
        => this.AsNoContent(await _auth.DeactivateAsync(id, cancellationToken));

    /// Password reset carries no session in its response: the admin's authorization is the
    /// proof, and login material for another account must never change hands.
    [HttpPost("{id:int}/password")]
    public async Task<IActionResult> ResetPassword(int id, ResetPasswordRequest request, CancellationToken cancellationToken)
        => this.AsNoContent(await _auth.ResetPasswordAsync(id, request, cancellationToken));
}
