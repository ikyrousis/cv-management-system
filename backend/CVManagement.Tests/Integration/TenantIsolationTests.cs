using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text.RegularExpressions;
using CVManagement.Abstractions;
using CVManagement.Data;
using CVManagement.DTOs;
using CVManagement.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace CVManagement.Tests.Integration;

/// Tenant isolation (S8). One tenant probes another tenant's ids over every route, and each answer must
/// be the one a missing id gets. Two layers do the work, the tenant in every statement and the query
/// filter behind it. Over HTTP either hides a fault in the other, so further down each is tested alone.
[Collection(SqlApiCollection.Name)]
public sealed partial class TenantIsolationTests : IAsyncLifetime
{
    private const int NeverUsedId = int.MaxValue - 7;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// The routes that take no id. Each has a test of its own below.
    private static readonly string[] WithoutId =
        ["GET api/Candidates", "POST api/Candidates", "GET api/Degrees", "POST api/Degrees", "DELETE api/Degrees/cleanup"];

    private readonly SqlApiFixture _fixture;
    private TwoTenants _both = null!;

    public TenantIsolationTests(SqlApiFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync() => _both = await TwoTenants.CreateAsync(_fixture);

    public Task DisposeAsync() => _both.CloseAsync();

    public static TheoryData<string> ProbesByPath => [.. Probe.ByPath.Select(p => p.Name)];

    [Fact]
    public void EveryDataRoute_NeedsASignIn_AndIsCoveredHere()
    {
        var routes = _fixture.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<ControllerActionDescriptor>() is { ControllerName: not "Auth" })
            .ToArray();

        Assert.Equal(
            Probe.ByPath.Select(p => p.Name).Concat(WithoutId).Order(),
            routes.Select(e => $"{e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Single()} {e.RoutePattern.RawText}").Order());
        Assert.All(routes, e => Assert.NotNull(e.Metadata.GetMetadata<IAuthorizeData>()));
        Assert.All(routes, e => Assert.Null(e.Metadata.GetMetadata<IAllowAnonymous>()));
    }

    [Theory]
    [MemberData(nameof(ProbesByPath))]
    public async Task AnotherTenantsId_IsAnsweredLikeAMissingOne_AndNothingChanges(string name)
    {
        var probe = Probe.ByPath.Single(p => p.Name == name);
        var id = OwnersId(probe);
        var before = await _both.OwnersRowsAsync();

        var foreign = await AnswerAsync(_both.Prober.Client, probe, id);

        Assert.StartsWith("404", foreign);
        Assert.Equal(await AnswerAsync(_both.Prober.Client, probe, NeverUsedId), foreign);
        Assert.Equal(before, await _both.OwnersRowsAsync());

        // The same request from the owner works, so the refusal was about the tenant.
        Assert.True((await probe.SendAsync(_both.Owner.Client, id)).IsSuccessStatusCode);
    }

    [Fact]
    public async Task AnotherTenantsDegree_InACandidate_IsAnsweredLikeAMissingOne()
    {
        var own = await TwoTenants.AddCandidateAsync(_both.Prober);

        foreach (var probe in Probe.ByDegreeInBody(own))
        {
            var foreign = await AnswerAsync(_both.Prober.Client, probe, _both.UsedDegreeId);

            Assert.StartsWith("400", foreign);
            Assert.Contains("Invalid degree ID", foreign);
            Assert.Equal(await AnswerAsync(_both.Prober.Client, probe, NeverUsedId), foreign);
        }

        Assert.Equal(1, await _both.ScalarAsync<int>($"SELECT COUNT(*) FROM Candidates WHERE TenantId = {_both.Prober.Id} AND DegreeId IS NULL"));
        Assert.Equal(1, await _both.ScalarAsync<int>($"SELECT COUNT(*) FROM Candidates WHERE TenantId = {_both.Prober.Id}"));
    }

    /// Whatever a clock could show starts here: the same statements, and never one that writes.
    [Fact]
    public async Task AnotherTenantsId_CostsTheStatementsOfAMissingOne()
    {
        var statements = new StatementRecorder();
        await using var factory = _fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<ApplicationDbContext>(options => options.AddInterceptors(statements))));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = _both.Prober.Client.DefaultRequestHeaders.Authorization;
        var own = await TwoTenants.AddCandidateAsync(_both.Prober);

        foreach (var probe in Probe.ByPath.Concat(Probe.ByDegreeInBody(own)))
        {
            var foreign = await StatementsAsync(OwnersId(probe));

            Assert.Equal(await StatementsAsync(NeverUsedId), foreign);
            // The account check of the token, then at least one look at the data.
            Assert.True(foreign.Length >= 2, probe.Name);
            Assert.All(foreign, s => Assert.StartsWith("SELECT", s));

            async Task<string[]> StatementsAsync(int id)
            {
                statements.Seen.Clear();
                Assert.Equal(probe.Refusal, (await probe.SendAsync(client, id)).StatusCode);

                return [.. statements.Seen];
            }
        }
    }

    /// A probe that waited for a row somebody is changing would show that the row exists.
    [Fact]
    public async Task AProbe_NeverWaitsForAnotherTenantsLockedRow()
    {
        var own = await TwoTenants.AddCandidateAsync(_both.Prober);
        await using var outside = await OutsideTransaction.BeginAsync(_fixture.ConnectionString);
        await outside.ExecuteAsync("UPDATE Candidates SET CreationTime = CreationTime WHERE TenantId = @id", _both.Owner.Id);
        await outside.ExecuteAsync("UPDATE Degrees SET CreationTime = CreationTime WHERE TenantId = @id", _both.Owner.Id);

        foreach (var probe in Probe.ByPath.Concat(Probe.ByDegreeInBody(own)))
        {
            Assert.Equal(probe.Refusal, (await probe.SendAsync(_both.Prober.Client, OwnersId(probe)).WaitAsync(Timeout)).StatusCode);
        }
    }

    /// Both tenants at once on one app, which has one cached model for all of them.
    [Fact]
    public async Task TwoTenantsOnOneRunningApp_SeeOnlyTheirOwnData()
    {
        var degree = await TwoTenants.AddDegreeAsync(_both.Prober, _both.UsedDegreeName);
        var candidate = await TwoTenants.AddCandidateAsync(_both.Prober, degree);

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => i % 2 == 0
            ? SeesOnlyAsync(_both.Owner, [_both.CandidateId], [_both.UsedDegreeId, _both.UnusedDegreeId])
            : SeesOnlyAsync(_both.Prober, [candidate], [degree])));

        async Task SeesOnlyAsync(TwoTenants.Tenant tenant, int[] candidates, int[] degrees)
        {
            Assert.Equal(candidates, await ListAsync<CandidateDto>(tenant, "candidates", c => c.Id));
            Assert.Equal(degrees, await ListAsync<DegreeDto>(tenant, "degrees", d => d.Id));
        }
    }

    [Fact]
    public async Task NoRequestValue_ChoosesTheTenant()
    {
        var asOwner = _both.Owner.Id;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/degrees?tenantId={asOwner}&tenant_id={asOwner}")
        {
            Content = JsonContent.Create(new { id = 1, name = "Planted", tenantId = asOwner, tenant_id = asOwner }),
            Headers = { { "X-Tenant-Id", asOwner.ToString() }, { "tenant_id", asOwner.ToString() } },
        };
        var degree = (await (await _both.Prober.Client.SendAsync(request)).Content.ReadFromJsonAsync<DegreeDto>())!.Id;
        var candidate = await _both.Prober.Client.PostAsJsonAsync($"/api/candidates?tenantId={asOwner}",
            new { firstName = "Planted", lastName = "Person", email = "planted@example.test", degreeId = degree, tenantId = asOwner });
        var candidateId = (await candidate.Content.ReadFromJsonAsync<CandidateDto>())!.Id;
        var update = await _both.Prober.Client.PutAsJsonAsync($"/api/candidates/{candidateId}?tenantId={asOwner}",
            new { firstName = "Moved", lastName = "Person", email = "planted@example.test", degreeId = degree, tenantId = asOwner });

        Assert.Equal(HttpStatusCode.NoContent, update.StatusCode);
        Assert.Equal(_both.Prober.Id, await _both.ScalarAsync<int>($"SELECT TenantId FROM Degrees WHERE Id = {degree}"));
        Assert.Equal(_both.Prober.Id, await _both.ScalarAsync<int>($"SELECT TenantId FROM Candidates WHERE Id = {candidateId}"));
    }

    [Fact]
    public async Task DegreeNames_AreUniqueWithinATenantOnly()
    {
        var taken = new { name = _both.UsedDegreeName };
        var other = await TwoTenants.AddDegreeAsync(_both.Prober, "Another name");

        Assert.Equal(HttpStatusCode.Created, (await _both.Prober.Client.PostAsJsonAsync("/api/degrees", taken)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _both.Prober.Client.PostAsJsonAsync("/api/degrees", taken)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _both.Prober.Client.PutAsJsonAsync($"/api/degrees/{other}", taken)).StatusCode);
    }

    [Fact]
    public async Task Cleanup_RemovesOnlyTheCallersUnusedDegrees()
    {
        var before = await _both.OwnersRowsAsync();
        var nothing = await CleanUpAsync(_both.Prober);
        var used = await TwoTenants.AddDegreeAsync(_both.Prober, "Used");
        await TwoTenants.AddCandidateAsync(_both.Prober, used);
        var unused = await TwoTenants.AddDegreeAsync(_both.Prober, "Unused");

        var cleaned = await CleanUpAsync(_both.Prober);

        Assert.Equal(0, nothing.DeletedCount);
        Assert.Equal([unused], cleaned.DeletedDegrees.Select(d => d.Id));
        Assert.Equal([used], await ListAsync<DegreeDto>(_both.Prober, "degrees", d => d.Id));
        Assert.Equal(before, await _both.OwnersRowsAsync());
    }

    /// Another tenant's row that cannot be decrypted is none of the caller's business either.
    [Fact]
    public async Task AnotherTenantsUnreadableRow_IsNotNoticed()
    {
        var own = await TwoTenants.AddCandidateAsync(_both.Prober);
        await _both.ExecuteAsync($"UPDATE Candidates SET Email = N'not-ciphertext' WHERE Id = {_both.CandidateId}");

        Assert.Equal([own], await ListAsync<CandidateDto>(_both.Prober, "candidates", c => c.Id));
        Assert.Equal(HttpStatusCode.NotFound, (await _both.Prober.Client.GetAsync($"/api/candidates/{_both.CandidateId}")).StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, (await _both.Owner.Client.GetAsync("/api/candidates")).StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("not-a-number")]
    public async Task ATokenWithoutAUsableTenant_IsRefusedEverywhere(string? tenant)
    {
        var claims = new List<Claim> { new(JwtRegisteredClaimNames.Sub, _both.Owner.UserId.ToString()) };
        if (tenant is not null)
        {
            claims.Add(new Claim("tenant_id", tenant));
        }

        var client = _fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Sign(claims));

        foreach (var route in Probe.ByPath.Select(p => p.Name).Concat(WithoutId).Append("POST api/auth/deactivate"))
        {
            var parts = route.Replace("{id:int}", _both.CandidateId.ToString()).Split(' ');
            using var request = new HttpRequestMessage(new HttpMethod(parts[0]), parts[1]);
            Assert.True(HttpStatusCode.Unauthorized == (await client.SendAsync(request)).StatusCode, route);
        }

        // The same token with the tenant is accepted, so the refusal was about the claim.
        claims = [claims[0], new Claim("tenant_id", _both.Owner.Id.ToString())];
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Sign(claims));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/candidates")).StatusCode);
    }

    private int OwnersId(Probe probe)
        => !probe.OnDegree ? _both.CandidateId : probe.InBody ? _both.UsedDegreeId : _both.UnusedDegreeId;

    /// Everything the caller can see of an answer. Only the trace id differs, as on any two requests.
    internal static async Task<string> AnswerAsync(HttpClient client, Probe probe, int id)
    {
        var response = await probe.SendAsync(client, id);
        var headers = response.Headers.Concat(response.Content.Headers).OrderBy(h => h.Key).Select(h => $"{h.Key}: {string.Join(",", h.Value)}");
        var body = TraceId().Replace(await response.Content.ReadAsStringAsync(), "");

        return $"{(int)response.StatusCode}\n{string.Join("\n", headers)}\n{body}";
    }

    [GeneratedRegex("\"traceId\":\"[^\"]+\"")]
    private static partial Regex TraceId();

    private static async Task<int[]> ListAsync<T>(TwoTenants.Tenant tenant, string what, Func<T, int> id)
    {
        var response = await tenant.Client.GetAsync($"/api/{what}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var ids = (await response.Content.ReadFromJsonAsync<List<T>>())!.Select(id).ToArray();
        Assert.Equal(ids.Length.ToString(), response.Headers.GetValues("X-Total-Count").Single());

        return ids;
    }

    private static async Task<DegreeCleanupDto> CleanUpAsync(TwoTenants.Tenant tenant)
    {
        var response = await tenant.Client.DeleteAsync("/api/degrees/cleanup");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return (await response.Content.ReadFromJsonAsync<DegreeCleanupDto>())!;
    }

    private string Sign(IEnumerable<Claim> claims)
        => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            "cv-management-api", "cv-management-client", claims, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(5),
            new SigningCredentials(new SymmetricSecurityKey(_fixture.AuthSigningKeyBytes), SecurityAlgorithms.HmacSha256)));
}
