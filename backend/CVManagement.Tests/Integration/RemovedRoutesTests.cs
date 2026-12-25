using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CVManagement.Tests.Integration;

/// The first-run bootstrap and the administrator's account routes were removed together with roles.
/// Bootstrap was anonymous and created an administrator, so its return must not go unnoticed.
[Collection(SqlApiCollection.Name)]
public sealed class RemovedRoutesTests
{
    private static readonly string[] RemovedSegments = ["bootstrap", "user", "users", "role", "roles", "admin"];

    private readonly SqlApiFixture _fixture;

    public RemovedRoutesTests(SqlApiFixture fixture) => _fixture = fixture;

    [Theory]
    [InlineData("POST", "/api/auth/bootstrap")]
    [InlineData("GET", "/api/users")]
    [InlineData("POST", "/api/users")]
    [InlineData("POST", "/api/users/1/deactivate")]
    [InlineData("POST", "/api/users/1/password")]
    public async Task ARemovedRoute_AnswersNotFound(string method, string path)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { });
        }

        var response = await _fixture.Factory.CreateClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public void NoBootstrapUserOrRoleRoute_IsMapped()
    {
        var routes = _fixture.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Select(endpoint => endpoint.RoutePattern.RawText ?? string.Empty)
            .ToArray();

        // Proves the list is the real one, so the assertion below cannot pass on an empty set.
        Assert.Contains("api/Auth/login", routes, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(routes, route => route.Split('/')
            .Any(segment => RemovedSegments.Contains(segment, StringComparer.OrdinalIgnoreCase)));
    }
}
