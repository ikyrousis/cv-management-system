using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace CVManagement.Tests.Integration;

/// Which connecting peer may state a client address, through the running API. The framework trusts
/// loopback peers unless told otherwise; Program clears that default, so even the machine the API runs
/// on is trusted only when configuration names it.
[Collection(SqlApiCollection.Name)]
public sealed class TrustedProxyPeerTests
{
    private readonly SqlApiFixture _fixture;

    public TrustedProxyPeerTests(SqlApiFixture fixture) => _fixture = fixture;

    [Theory]
    [InlineData("172.28.0.2", "127.0.0.1", false)]
    [InlineData("172.28.0.2", "::1", false)]
    [InlineData("172.28.0.0/24", "172.28.1.9", false)]
    [InlineData("172.28.0.0/24", "172.28.0.9", true)]
    public async Task OnlyAConfiguredPeer_MayStateTheClientAddress(string configured, string peer, bool believed)
    {
        var settings = new Dictionary<string, string>
        {
            ["TrustedProxy__Proxies__0"] = configured,
            ["RateLimit__SessionPermitLimit"] = "2",
            ["RateLimit__SessionWindowSeconds"] = "600",
        };
        var previous = settings.Keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
        WebApplicationFactory<Program> factory;

        try
        {
            foreach (var (key, value) in settings)
            {
                Environment.SetEnvironmentVariable(key, value);
            }

            factory = _fixture.Factory.WithWebHostBuilder(builder => builder.UseEnvironment("Development"));
            await factory.CreateClient().GetAsync("/health"); // pins the host while these values are live
        }
        finally
        {
            foreach (var (key, value) in previous)
            {
                Environment.SetEnvironmentVariable(key, value);
            }
        }

        // Three requests, each naming a new client, against a budget of two. Believed, every client has
        // its own budget; otherwise all three are the peer's.
        var statuses = new List<int>();
        for (var client = 1; client <= 3; client++)
        {
            var context = await factory.Server.SendAsync(request =>
            {
                request.Connection.RemoteIpAddress = IPAddress.Parse(peer);
                request.Request.Method = HttpMethods.Post;
                request.Request.Scheme = "https";
                request.Request.Host = new HostString("localhost");
                request.Request.Path = "/api/auth/refresh";
                request.Request.Headers.Origin = "http://localhost:3000";
                request.Request.Headers["X-Forwarded-For"] = $"203.0.113.{client}";
            });
            statuses.Add(context.Response.StatusCode);
        }

        Assert.Equal([401, 401, believed ? 401 : 429], statuses);
    }
}
