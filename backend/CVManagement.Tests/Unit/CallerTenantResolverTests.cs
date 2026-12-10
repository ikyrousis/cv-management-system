using System.Security.Claims;
using CVManagement.Services;
using Xunit;

namespace CVManagement.Tests.Unit;

public sealed class CallerTenantResolverTests
{
    private static ClaimsPrincipal PrincipalWith(params Claim[] claims)
        => new(new ClaimsIdentity(claims, authenticationType: "test"));

    [Fact]
    public async Task PrincipalWithTenantClaim_ResolvesIt()
    {
        var tenantId = await new CallerTenantResolver().ResolveTenantIdAsync(
            PrincipalWith(new Claim("tenant_id", "9")));

        Assert.Equal(9, tenantId);
    }

    [Fact]
    public async Task PrincipalWithoutTenantClaim_ResolvesNothing()
    {
        var tenantId = await new CallerTenantResolver().ResolveTenantIdAsync(PrincipalWith());

        Assert.Null(tenantId);
    }

    [Fact]
    public async Task TenantClaimOfZeroOrGarbage_ResolvesNothing()
    {
        var sut = new CallerTenantResolver();

        Assert.Null(await sut.ResolveTenantIdAsync(PrincipalWith(new Claim("tenant_id", "0"))));
        Assert.Null(await sut.ResolveTenantIdAsync(PrincipalWith(new Claim("tenant_id", "not-a-number"))));
    }
}
