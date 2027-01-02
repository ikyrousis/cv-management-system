using CVManagement.Abstractions;
using CVManagement.Extensions;
using CVManagement.Tests.Doubles;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CVManagement.Tests.Integration;

/// The request budget of a signed-in tenant, on a host where it is 3 requests and comes back at 1 per
/// minute, so that none comes back while a test runs. That it does come back is not tested here.
[Collection(SqlApiCollection.Name)]
public sealed class TenantRequestLimitTests(SqlApiFixture fixture) : IAsyncLifetime
{
    private const int Burst = 3;
    private const string Password = "tenant-limit-password-1";

    /// The routes that need a token and do not spend the budget: two spend the login budget, and nobody
    /// may be kept from deactivating their account.
    private static readonly string[] NotCovered =
        ["POST api/Auth/change-password", "POST api/Auth/close", "POST api/Auth/deactivate"];

    private readonly CapturingProvider _log = new();
    private readonly List<HttpClient> _tenants = [];
    private WebApplicationFactory<Program> _host = null!;

    public Task InitializeAsync()
    {
        _host = StartHost(Burst);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var tenant in _tenants)
        {
            await tenant.PostAsJsonAsync("/api/auth/close", new { password = Password });
        }

        await _host.DisposeAsync();
    }

    [Fact]
    public async Task FourthRequestOfATenant_IsRefused_AndAnotherTenantIsNot()
    {
        var (tenant, _) = await SignUpAsync(_host);
        var (other, _) = await SignUpAsync(_host);
        await SpendAsync(tenant);

        using var refused = await tenant.GetAsync("/api/candidates");

        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.InRange(refused.Headers.RetryAfter!.Delta!.Value, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.OK, await GetAsync(other, "/api/candidates"));
    }

    /// The counterpart of the test above: without the limit, nothing else refuses these requests.
    [Fact]
    public async Task WithTheLimitLifted_TheSameRequestsAllSucceed()
    {
        await using var host = StartHost(burst: 1000);
        var (tenant, _) = await SignUpAsync(host);

        await SpendAsync(tenant);

        Assert.Equal(HttpStatusCode.OK, await GetAsync(tenant, "/api/candidates"));
    }

    [Fact]
    public async Task EveryRouteThatNeedsAToken_SpendsTheBudget_ExceptTheListedOnes()
    {
        var (tenant, _) = await SignUpAsync(_host);
        await SpendAsync(tenant);
        var routes = _host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<IAuthorizeData>() is not null)
            .Select(e => (Method: e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Single(), Path: e.RoutePattern.RawText!))
            .ToArray();
        Assert.All(NotCovered, name => Assert.Contains(name, routes.Select(r => $"{r.Method} {r.Path}")));

        var served = new List<string>();
        foreach (var (method, path) in routes.Where(r => !NotCovered.Contains($"{r.Method} {r.Path}")))
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path.Replace("{id:int}", "1"));
            using var response = await tenant.SendAsync(request);
            if (response.StatusCode != HttpStatusCode.TooManyRequests)
            {
                served.Add($"{method} {path}: {(int)response.StatusCode}");
            }
        }

        Assert.Empty(served);
    }

    [Fact]
    public async Task ATenantOverItsBudget_CanStillLeave_AndBlocksNobodyElse()
    {
        var (tenant, email) = await SignUpAsync(_host);
        await SpendAsync(tenant);
        Assert.Equal(HttpStatusCode.TooManyRequests, await GetAsync(tenant, "/api/candidates"));
        var anonymous = _host.CreateClient();

        Assert.Equal(HttpStatusCode.OK, await GetAsync(tenant, "/health"));
        Assert.Equal(HttpStatusCode.Unauthorized, await GetAsync(anonymous, "/api/candidates"));
        Assert.Equal(HttpStatusCode.OK, await PostAsync(anonymous, "login", new { email, password = Password }));
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync(tenant, "change-password",
            new { currentPassword = "not-the-password", newPassword = "another-long-password" }));
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync(tenant, "close", new { password = "not-the-password" }));
        Assert.Equal(HttpStatusCode.NoContent, await PostAsync(tenant, "logout", null));
        Assert.Equal(HttpStatusCode.NoContent, await PostAsync(tenant, "deactivate", null));

        // Only so that the account can be closed afterwards.
        Assert.Equal(HttpStatusCode.NoContent, await PostAsync(anonymous, "reactivate", new { email, password = Password }));
    }

    [Fact]
    public async Task UploadsRefusedOverTheBudget_TakeNoUploadPlace()
    {
        var (tenant, _) = await SignUpAsync(_host);
        var (other, _) = await SignUpAsync(_host);
        var id = await TwoTenants.AddCandidateAsync(new(0, 0, other));
        await SpendAsync(tenant);

        // More than the 10 places there are for all tenants together.
        for (var i = 0; i < 12; i++)
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, await UploadAsync(tenant, 1));
        }

        Assert.Equal(HttpStatusCode.OK, await UploadAsync(other, id));
    }

    [Fact]
    public async Task ManyRefusals_WriteOneWarning_NamingOnlyTheTenant()
    {
        var (tenant, _) = await SignUpAsync(_host);
        await SpendAsync(tenant);

        for (var i = 0; i < 25; i++)
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, await GetAsync(tenant, "/api/candidates"));
        }

        var line = Assert.Single(_log.Snapshot(), e => e.Category == typeof(TenantRequestLimit).FullName);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Matches(@"^Security event: tenant \d+ is over its request limit$", line.Message.Trim());
    }

    private WebApplicationFactory<Program> StartHost(int burst)
    {
        // The host reads the environment once, while it starts.
        var before = Environment.GetEnvironmentVariable("RateLimit__Tenant__TokenLimit");
        Environment.SetEnvironmentVariable("RateLimit__Tenant__TokenLimit", burst.ToString());
        Environment.SetEnvironmentVariable("RateLimit__Tenant__TokensPerMinute", "1");
        try
        {
            var host = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IEmailService>(new RecordingEmailService());
                services.AddSingleton<ILoggerFactory>(new LoggerFactory([_log]));
            }));
            _ = host.Services;

            return host;
        }
        finally
        {
            Environment.SetEnvironmentVariable("RateLimit__Tenant__TokenLimit", before);
            Environment.SetEnvironmentVariable("RateLimit__Tenant__TokensPerMinute", null);
        }
    }

    /// Signed in on the fixture's own host, so the budget on the given one is still whole.
    private async Task<(HttpClient Tenant, string Email)> SignUpAsync(WebApplicationFactory<Program> host)
    {
        var email = $"tenant-limit-{Guid.NewGuid():N}@example.test";
        await fixture.SeedAccountAsync(email, Password);
        var signedIn = await fixture.CreateUserClientAsync(email, Password);
        _tenants.Add(signedIn);

        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = signedIn.DefaultRequestHeaders.Authorization;

        return (client, email);
    }

    private static async Task SpendAsync(HttpClient tenant)
    {
        for (var i = 0; i < Burst; i++)
        {
            Assert.Equal(HttpStatusCode.OK, await GetAsync(tenant, "/api/candidates"));
        }
    }

    private static async Task<HttpStatusCode> GetAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);

        return response.StatusCode;
    }

    private static async Task<HttpStatusCode> PostAsync(HttpClient client, string action, object? body)
    {
        using var response = await client.PostAsync($"/api/auth/{action}", body is null ? null : JsonContent.Create(body));

        return response.StatusCode;
    }

    private static async Task<HttpStatusCode> UploadAsync(HttpClient client, int id)
    {
        using var cv = TwoTenants.Cv();
        using var response = await client.PostAsync($"/api/candidates/{id}/cv", cv);

        return response.StatusCode;
    }
}
