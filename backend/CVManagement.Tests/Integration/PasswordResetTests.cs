using System.Net;
using System.Net.Http.Json;
using CVManagement.Abstractions;
using CVManagement.Data;
using CVManagement.Services;
using CVManagement.DTOs;
using CVManagement.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CVManagement.Tests.Integration;

/// The atomic reset-and-revoke repository operation: kept at the persistence layer and
/// reached directly here until the recovery package gives it an endpoint.
/// Covers credential replacement, hashing at rest, session revocation and concurrent resets
/// against the running schema with a real SQL Server.
[Collection(SqlApiCollection.Name)]
public sealed class PasswordResetTests
{
    private readonly SqlApiFixture _fixture;

    public PasswordResetTests(SqlApiFixture fixture) => _fixture = fixture;

    private readonly Dictionary<string, int> _accountIds = new();

    private async Task ResetViaRepositoryAsync(int userId, string newPassword)
    {
        using var scope = _fixture.Factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<IUserRepository>();
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<User>>();

        var target = await users.FindAsync(userId);
        Assert.NotNull(target);
        var hash = hasher.HashPassword(target!, newPassword);
        await users.ResetPasswordAsync(userId, hash, DateTime.UtcNow);
    }

    private async Task<HttpStatusCode> LoginAsync(string email, string password)
        => (await _fixture.Factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { email, password })).StatusCode;

    [Fact]
    public async Task ResetPassword_ReplacesTheCredential()
    {
        var email = $"reset-replace-{Guid.NewGuid():N}@example.test";
        _accountIds[email] = await _fixture.SeedAccountAsync(email, "initial-password-1");

        await ResetViaRepositoryAsync(_accountIds[email], "replacement-password");

        Assert.Equal(HttpStatusCode.Unauthorized, await LoginAsync(email, "initial-password-1"));
        Assert.Equal(HttpStatusCode.OK, await LoginAsync(email, "replacement-password"));
    }

    [Fact]
    public async Task ResetPassword_StoresAnEncryptedHash_NeverThePlaintext()
    {
        var email = $"reset-atrest-{Guid.NewGuid():N}@example.test";
        _accountIds[email] = await _fixture.SeedAccountAsync(email, "initial-password-1");

        await ResetViaRepositoryAsync(_accountIds[email], "replacement-password");

        var stored = await ReadStoredHashAsync(_accountIds[email]);

        Assert.NotNull(stored);
        Assert.NotEqual("replacement-password", stored);
        Assert.DoesNotContain("replacement-password", stored!);
        Assert.DoesNotContain("initial-password-1", stored!);

        // The stored value is usable ciphertext: login runs the decrypt-verify path.
        Assert.Equal(HttpStatusCode.OK, await LoginAsync(email, "replacement-password"));
    }

    [Fact]
    public async Task ResetPassword_RevokesEveryRefreshTokenOfTheAccount()
    {
        var email = $"reset-revoke-{Guid.NewGuid():N}@example.test";
        _accountIds[email] = await _fixture.SeedAccountAsync(email, "initial-password-1");

        var firstLogin = await _fixture.Factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { email, password = "initial-password-1" });
        Assert.Equal(HttpStatusCode.OK, firstLogin.StatusCode);
        var (firstCredential, _) = AuthCookieTestKit.Read(firstLogin);

        await ResetViaRepositoryAsync(_accountIds[email], "replacement-password");

        // The pre-reset refresh credential is dead: the reset killed every session's refresh path.
        var client = AuthCookieTestKit.Attach(_fixture.Factory.CreateClient(), firstCredential!);
        var refreshAttempt = await client.PostAsync("/api/auth/refresh", null);
        Assert.Equal(HttpStatusCode.Unauthorized, refreshAttempt.StatusCode);

        // The new password opens a fresh session whose refresh credential works normally.
        var newLogin = await client.PostAsJsonAsync("/api/auth/login",
            new { email, password = "replacement-password" });
        var (newCredential, _) = AuthCookieTestKit.Read(newLogin);
        Assert.Equal(HttpStatusCode.OK, newLogin.StatusCode);

        // The new password's session must use its own freshly issued cookie, not the old one
        // the client still carries.
        client = AuthCookieTestKit.Attach(_fixture.Factory.CreateClient(), newCredential!);
        var newRefresh = await client.PostAsync("/api/auth/refresh", null);
        Assert.Equal(HttpStatusCode.OK, newRefresh.StatusCode);
    }

    [Fact]
    public async Task ResetPassword_UnknownAccount_FailsLoudlyInCode()
    {
        using var scope = _fixture.Factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<IUserRepository>();

        // The retained operation is reached directly, not through an endpoint: a missing
        // account is a programmer-visible failure, not a silent no-op.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            users.ResetPasswordAsync(999999, "hash", DateTime.UtcNow));
    }

    [Fact]
    public async Task ConcurrentResets_ProduceExactlyOneConsistentCredential()
    {
        var email = $"reset-race-{Guid.NewGuid():N}@example.test";
        var userId = _accountIds[email] = await _fixture.SeedAccountAsync(email, "initial-password-1");
        var passwords = Enumerable.Range(1, 5).Select(i => $"racing-password-{i}").ToList();

        // Five concurrent resets of the same account: the transactions serialize on the row,
        // so the final stored hash is exactly one of the five, never a mix.
        await Task.WhenAll(passwords.Select(p => Task.Run(async () =>
            await ResetViaRepositoryAsync(userId, p))));

        var outcomes = new List<(string Password, HttpStatusCode Status)>();
        foreach (var candidate in passwords)
        {
            outcomes.Add((candidate, await LoginAsync(email, candidate)));
        }

        var working = outcomes.Where(o => o.Status == HttpStatusCode.OK).ToList();

        Assert.True(working.Count == 1,
            "Exactly one of the submitted passwords must remain valid. Observed: "
            + string.Join(", ", outcomes.Select(o => $"{o.Password}:{(int)o.Status}")));

        Assert.All(outcomes.Where(o => o.Status != HttpStatusCode.OK),
            o => Assert.Equal(HttpStatusCode.Unauthorized, o.Status));
    }

    private async Task<string?> ReadStoredHashAsync(int userId)
    {
        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT PasswordHash FROM Users WHERE Id = @id";
        command.Parameters.AddWithValue("@id", userId);

        return await command.ExecuteScalarAsync() as string;
    }
}
