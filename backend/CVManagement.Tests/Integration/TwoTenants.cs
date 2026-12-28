using CVManagement.DTOs;
using Microsoft.Data.SqlClient;

namespace CVManagement.Tests.Integration;

/// Two accounts on one running app. The owner has a candidate with a CV and a degree, and an unused
/// degree; the prober knows those ids and has only what a test gives it.
internal sealed class TwoTenants(SqlApiFixture fixture)
{
    private const string Password = "isolation-password-1";

    public Tenant Owner { get; private set; } = null!;

    public Tenant Prober { get; private set; } = null!;

    public int CandidateId { get; private set; }

    public int UsedDegreeId { get; private set; }

    public string UsedDegreeName { get; } = $"Used {Guid.NewGuid():N}";

    public int UnusedDegreeId { get; private set; }

    public static async Task<TwoTenants> CreateAsync(SqlApiFixture fixture, int cvBytes = 64)
    {
        var both = new TwoTenants(fixture);
        both.Owner = await both.SignUpAsync("owner");
        both.Prober = await both.SignUpAsync("prober");
        both.UsedDegreeId = await AddDegreeAsync(both.Owner, both.UsedDegreeName);
        both.UnusedDegreeId = await AddDegreeAsync(both.Owner, $"Unused {Guid.NewGuid():N}");
        both.CandidateId = await AddCandidateAsync(both.Owner, both.UsedDegreeId);
        using var cv = Cv(cvBytes);
        (await both.Owner.Client.PostAsync($"/api/candidates/{both.CandidateId}/cv", cv)).EnsureSuccessStatusCode();

        return both;
    }

    public static async Task<int> AddDegreeAsync(Tenant tenant, string name)
    {
        var response = await tenant.Client.PostAsJsonAsync("/api/degrees", new { name });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        return (await response.Content.ReadFromJsonAsync<DegreeDto>())!.Id;
    }

    public static async Task<int> AddCandidateAsync(Tenant tenant, int? degreeId = null)
    {
        var response = await tenant.Client.PostAsJsonAsync("/api/candidates", CandidateBody(degreeId));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        return (await response.Content.ReadFromJsonAsync<CandidateDto>())!.Id;
    }

    public static object CandidateBody(int? degreeId = null)
        => new { firstName = "Isolated", lastName = "Person", email = "isolated@example.test", degreeId };

    public static MultipartFormDataContent Cv(int bytes = 64)
    {
        var file = new ByteArrayContent(new byte[bytes]) { Headers = { ContentType = new MediaTypeHeaderValue("application/pdf") } };

        return new MultipartFormDataContent { { file, "file", "cv.pdf" } };
    }

    /// The owner's rows exactly as stored. Encryption uses a new nonce for every write, so even a write
    /// of the same values changes this.
    public Task<string> OwnersRowsAsync()
        => ScalarAsync<string>($"""
            SELECT CONCAT((SELECT * FROM Candidates WHERE TenantId = {Owner.Id} ORDER BY Id FOR JSON PATH),
                          (SELECT * FROM Degrees WHERE TenantId = {Owner.Id} ORDER BY Id FOR JSON PATH))
            """);

    public async Task<T> ScalarAsync<T>(string sql)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);

        return (T)(await command.ExecuteScalarAsync())!;
    }

    public async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    /// Closing the accounts removes everything a test created, whatever it was.
    public async Task CloseAsync()
    {
        foreach (var tenant in new[] { Owner, Prober })
        {
            await tenant.Client.PostAsJsonAsync("/api/auth/close", new { password = Password });
        }
    }

    private async Task<Tenant> SignUpAsync(string label)
    {
        var email = $"isolation-{label}-{Guid.NewGuid():N}@example.test";
        var userId = await fixture.SeedAccountAsync(email, Password);
        var tenantId = await ScalarAsync<int>($"SELECT TenantId FROM Users WHERE Id = {userId}");

        return new Tenant(tenantId, userId, await fixture.CreateUserClientAsync(email, Password));
    }

    internal sealed record Tenant(int Id, int UserId, HttpClient Client);
}

/// Every request that names a candidate or a degree, in its path or in its body.
internal sealed record Probe(string Method, string Route, bool OnDegree, Func<int, HttpContent?>? Body = null, bool InBody = false)
{
    public static readonly Probe[] ByPath =
    [
        new("GET", "api/Candidates/{id:int}", false),
        new("PUT", "api/Candidates/{id:int}", false, _ => JsonContent.Create(TwoTenants.CandidateBody())),
        new("GET", "api/Candidates/{id:int}/cv", false),
        new("POST", "api/Candidates/{id:int}/cv", false, _ => TwoTenants.Cv()),
        new("DELETE", "api/Candidates/{id:int}/cv", false),
        new("DELETE", "api/Candidates/{id:int}", false),
        new("GET", "api/Degrees/{id:int}", true),
        new("PUT", "api/Degrees/{id:int}", true, _ => JsonContent.Create(new { name = $"Renamed {Guid.NewGuid():N}" })),
        new("DELETE", "api/Degrees/{id:int}", true),
    ];

    /// The caller's own candidate, new or existing, given the degree in question.
    public static Probe[] ByDegreeInBody(int ownCandidateId) =>
    [
        new("POST", "api/Candidates", true, id => JsonContent.Create(TwoTenants.CandidateBody(id)), InBody: true),
        new("PUT", $"api/Candidates/{ownCandidateId}", true, id => JsonContent.Create(TwoTenants.CandidateBody(id)), InBody: true),
    ];

    public string Name => $"{Method} {Route}";

    public HttpStatusCode Refusal => InBody ? HttpStatusCode.BadRequest : HttpStatusCode.NotFound;

    public async Task<HttpResponseMessage> SendAsync(HttpClient client, int id)
    {
        using var request = new HttpRequestMessage(new HttpMethod(Method), Route.Replace("{id:int}", id.ToString()));
        request.Content = Body?.Invoke(id);

        return await client.SendAsync(request);
    }
}
