using System.Security.Claims;
using CVManagement.Abstractions;
using CVManagement.Extensions;
using Xunit;

namespace CVManagement.Tests.Unit;

public sealed class CurrentTenantTests
{
    [Theory]
    [InlineData("9", 9)]
    [InlineData("0", null)]
    [InlineData("-9", null)]
    [InlineData("not-a-number", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void OnlyAUsableTenantClaim_SetsATenant(string? claim, int? expected)
    {
        var tenant = new CurrentTenant();

        Assert.Equal(expected is not null, tenant.TrySet(PrincipalWith(claim)));
        Assert.Equal(expected, tenant.Id);
    }

    [Fact]
    public void AnUnusableClaim_LeavesNoEarlierTenantBehind()
    {
        var tenant = new CurrentTenant();
        tenant.TrySet(PrincipalWith("9"));

        Assert.False(tenant.TrySet(PrincipalWith(null)));
        Assert.Null(tenant.Id);
    }

    [Fact]
    public void WithoutATenant_RequiringOneFails()
        => Assert.Throws<InvalidOperationException>(() => new CurrentTenant().RequireId());

    private static ClaimsPrincipal PrincipalWith(string? tenant)
        => new(new ClaimsIdentity(tenant is null ? [] : [new Claim("tenant_id", tenant)], "test"));
}
