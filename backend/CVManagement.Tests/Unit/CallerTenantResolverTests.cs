using System.Security.Claims;
using CVManagement.Abstractions;
using CVManagement.Services;
using NSubstitute;
using Xunit;

namespace CVManagement.Tests.Unit;

public sealed class CallerTenantResolverTests
{
    private readonly IUserRepository _users = Substitute.For<IUserRepository>();

    private CallerTenantResolver CreateSut() => new(_users);

    private static ClaimsPrincipal PrincipalWith(params Claim[] claims)
        => new(new ClaimsIdentity(claims, authenticationType: "test"));

    [Fact]
    public async Task KnownCaller_ResolvesOwnTenant()
    {
        _users.GetTenantIdAsync(4, Arg.Any<CancellationToken>()).Returns(9);

        var tenantId = await CreateSut().ResolveTenantIdAsync(
            PrincipalWith(new Claim(ClaimTypes.NameIdentifier, "4")));

        Assert.Equal(9, tenantId);
    }

    [Fact]
    public async Task PrincipalWithoutCallerId_ResolvesNothing()
    {
        var tenantId = await CreateSut().ResolveTenantIdAsync(PrincipalWith());

        Assert.Null(tenantId);
        await _users.DidNotReceiveWithAnyArgs().GetTenantIdAsync(default);
    }

    [Fact]
    public async Task UnknownCaller_ResolvesNothing()
    {
        // A stale or tampered sub: the row is gone, so nothing resolves, and the caller fails closed.
        _users.GetTenantIdAsync(404, Arg.Any<CancellationToken>()).Returns((int?)null);

        var tenantId = await CreateSut().ResolveTenantIdAsync(
            PrincipalWith(new Claim(ClaimTypes.NameIdentifier, "404")));

        Assert.Null(tenantId);
    }

    [Fact]
    public async Task AccountWithoutOwner_ResolvesNothing()
    {
        _users.GetTenantIdAsync(5, Arg.Any<CancellationToken>()).Returns(0);

        var tenantId = await CreateSut().ResolveTenantIdAsync(
            PrincipalWith(new Claim(ClaimTypes.NameIdentifier, "5")));

        Assert.Null(tenantId);
    }
}
