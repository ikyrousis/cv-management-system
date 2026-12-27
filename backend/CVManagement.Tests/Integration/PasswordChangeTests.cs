using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using CVManagement.DTOs;
using CVManagement.Tests.Doubles;
using Microsoft.Data.SqlClient;
using Xunit;

namespace CVManagement.Tests.Integration;

/// Changing the password while signed in: the current password is required, every session and reset
/// link of the account ends, and the caller goes on with a new session.
[Collection(SqlApiCollection.Name)]
public sealed class PasswordChangeTests
{
    private const string OldPassword = "initial-password-1";
    private const string NewPassword = "replacement-password";

    private readonly SqlApiFixture _fixture;

    public PasswordChangeTests(SqlApiFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task AChange_EndsEverySessionAndResetLink_AndGivesTheCallerANewSession()
    {
        await using var mail = new MailHost(_fixture);
        var (email, userId, client, own) = await SignInAsync("change");
        var otherDevice = AuthCookieTestKit.Read(await LoginAsync(email, OldPassword)).Value!;
        var link = MailQueueTests.ExtractToken(await mail.RequestLinkAsync(email));

        var change = await ChangeAsync(client, OldPassword, NewPassword);

        Assert.Equal(HttpStatusCode.OK, change.StatusCode);
        var fresh = AuthCookieTestKit.Read(change).Value!;
        var access = (await change.Content.ReadFromJsonAsync<TokenResponse>())!.Token;
        Assert.Equal(1, await LiveSessionsAsync(userId));
        Assert.Equal(HttpStatusCode.OK, (await WithToken(access).GetAsync("/api/candidates")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(fresh)).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await _fixture.Factory.CreateClient().PostAsJsonAsync(
            "/api/auth/reset-password", new { token = link, newPassword = "password-from-the-link" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(email, OldPassword)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(email, NewPassword)).StatusCode);

        // Last, because presenting an ended credential counts as a replay and ends every session.
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(own)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(otherDevice)).StatusCode);
    }

    [Fact]
    public async Task AWrongCurrentPassword_IsRefused_AndChangesNothing()
    {
        var (email, userId, client, own) = await SignInAsync("wrong");

        var refused = await ChangeAsync(client, "not-the-current-password", NewPassword);

        // 400 and not 401, which a client would read as its access token having died.
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.False(refused.Headers.Contains("Set-Cookie"));
        Assert.Equal(1, await LiveSessionsAsync(userId));
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(own)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(email, OldPassword)).StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://evil.example")]
    public async Task WithoutTheFrontendsOrigin_NothingIsChanged(string? origin)
    {
        // The answer sets the session cookie, so it carries the same check as login.
        var (email, _, client, _) = await SignInAsync("origin");
        client.DefaultRequestHeaders.Remove("Origin");
        if (origin is not null)
        {
            client.DefaultRequestHeaders.Add("Origin", origin);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await ChangeAsync(client, OldPassword, NewPassword)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(email, OldPassword)).StatusCode);
    }

    [Fact]
    public async Task WithoutAnAccessToken_NothingIsAccepted()
    {
        var refused = await ChangeAsync(_fixture.Factory.CreateClient(), OldPassword, NewPassword);

        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
    }

    [Fact]
    public async Task AChangeThatCheckedTheOldPassword_IsRefused_WhenAResetFinishesFirst()
    {
        // Otherwise whoever knows the old password could undo the reset meant to shut them out.
        await using var mail = new MailHost(_fixture);
        var (email, userId, client, _) = await SignInAsync("overtaken");
        var link = MailQueueTests.ExtractToken(await mail.RequestLinkAsync(email));
        await using var paused = PausingHasher.Host(_fixture, async () => Assert.Equal(HttpStatusCode.OK,
            (await _fixture.Factory.CreateClient().PostAsJsonAsync(
                "/api/auth/reset-password", new { token = link, newPassword = "password-from-the-link" })).StatusCode));
        var overtaken = paused.CreateClient();
        overtaken.DefaultRequestHeaders.Authorization = client.DefaultRequestHeaders.Authorization;

        var change = await ChangeAsync(overtaken, OldPassword, NewPassword);

        Assert.Equal(HttpStatusCode.BadRequest, change.StatusCode);
        Assert.Equal(0, await LiveSessionsAsync(userId));
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(email, NewPassword)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(email, "password-from-the-link")).StatusCode);
    }

    private async Task<(string Email, int UserId, HttpClient Client, string Credential)> SignInAsync(string label)
    {
        var email = $"change-{label}-{Guid.NewGuid():N}@example.test";
        var userId = await _fixture.SeedAccountAsync(email, OldPassword);
        var login = await LoginAsync(email, OldPassword);
        var session = (await login.Content.ReadFromJsonAsync<TokenResponse>())!;

        return (email, userId, WithToken(session.Token), AuthCookieTestKit.Read(login).Value!);
    }

    private HttpClient WithToken(string accessToken)
    {
        var client = _fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return client;
    }

    private static Task<HttpResponseMessage> ChangeAsync(HttpClient client, string currentPassword, string newPassword)
        => client.PostAsJsonAsync("/api/auth/change-password", new { currentPassword, newPassword });

    private Task<HttpResponseMessage> LoginAsync(string email, string password)
        => _fixture.Factory.CreateClient().PostAsJsonAsync("/api/auth/login", new { email, password });

    private Task<HttpResponseMessage> RefreshAsync(string credential)
        => AuthCookieTestKit.Attach(_fixture.Factory.CreateClient(), credential).PostAsync("/api/auth/refresh", null);

    private async Task<int> LiveSessionsAsync(int userId)
    {
        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            "SELECT COUNT(*) FROM RefreshTokens WHERE UserId = @id AND RevokedAtUtc IS NULL", connection);
        command.Parameters.AddWithValue("@id", userId);
        return (int)(await command.ExecuteScalarAsync())!;
    }
}
