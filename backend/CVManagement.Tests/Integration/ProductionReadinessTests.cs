using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using CVManagement.DTOs;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Xunit;

namespace CVManagement.Tests.Integration;

/// Production-posture pins over what is actually implemented: the API must not expose debug
/// surfaces in production, and must answer faults without internals.
///
/// Not covered because not implemented, deliberately deferred: rate limiting, HTTPS redirection,
/// HSTS, and security headers. They belong to the deployment decision, not to this codebase yet.
[Collection(SqlApiCollection.Name)]
public sealed class ProductionReadinessTests
{
    private readonly SqlApiFixture _fixture;

    public ProductionReadinessTests(SqlApiFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task ProductionMode_ServesNoSwaggerAndLeaksNoInternalsInFailures()
    {
        using var factory = _fixture.Factory.WithWebHostBuilder(builder => builder.UseEnvironment("Production"));

        var token = await LoginAsync(factory);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // No debug surfaces in production.
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/swagger/index.html")).StatusCode);

        // A candidate whose stored Email no longer decrypts is the fault the sanitized 500 exists for.
        var created = await client.PostAsJsonAsync("/api/candidates",
            new CandidateRequest { FirstName = "Broken", LastName = "Record", Email = "broken@example.com" });
        var candidate = (await created.Content.ReadFromJsonAsync<CandidateDto>())!;

        try
        {
            await ExecuteAsync("UPDATE Candidates SET Email = @value WHERE Id = @id", candidate.Id, "tampered-not-a-ciphertext");

            var faulted = await client.GetAsync($"/api/candidates/{candidate.Id}");

            Assert.Equal(HttpStatusCode.InternalServerError, faulted.StatusCode);

            var body = await faulted.Content.ReadAsStringAsync();

            // The body is a ProblemDetails shell; it must carry none of the internals.
            Assert.Contains("500", body);
            Assert.DoesNotContain("CryptographicException", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("UnreadableStoredData", body);
            Assert.DoesNotContain("AesGcm", body);
            Assert.DoesNotContain("at CVManagement", body);
        }
        finally
        {
            // Leave the shared database clean: a row that no longer decrypts would fault every
            // later list probe, so it is removed by key.
            await ExecuteAsync("DELETE FROM Candidates WHERE Id = @id", candidate.Id);
        }
    }

    private static async Task<string> LoginAsync(WebApplicationFactory<Program> factory)
    {
        var response = await factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { email = SqlApiFixture.FixtureEmail, password = SqlApiFixture.FixturePassword });

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Fixture login failed with {response.StatusCode}.");
        }

        return (await response.Content.ReadFromJsonAsync<TokenResponse>())!.Token;
    }

    private async Task ExecuteAsync(string sql, int id, string? value = null)
    {
        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@id", id);

        if (value is not null)
        {
            command.Parameters.AddWithValue("@value", value);
        }

        await command.ExecuteNonQueryAsync();
    }
}
