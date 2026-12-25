using System.Data;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using CVManagement.Abstractions;
using CVManagement.DTOs;
using CVManagement.Services;
using CVManagement.Tests.Doubles;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CVManagement.Tests.Integration;

/// The account lifecycle routes against the real database. Deactivation ends every session and
/// blocks login while keeping the tenant's data; reactivation takes only the account's own
/// credentials and restores login without issuing a session; closure deletes the account, its
/// tenant and everything the tenant owns in one transaction, confirmed by the current password.
/// Bearer validation checks account existence and activation with every request, so an access
/// token never outlives the state that justified it, while a merely logged-out token lives to
/// its expiry (pinned in RefreshTokenTests). No request body, route or header names an account:
/// authenticated routes read the caller's claim, and reactivation authenticates by password.
[Collection(SqlApiCollection.Name)]
public sealed class AccountLifecycleTests
{
    private const string Password = "lifecycle-password-1";

    private readonly SqlApiFixture _fixture;

    public AccountLifecycleTests(SqlApiFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task DeactivateRoute_EndsEverySession_BlocksLogin_KeepsTenantData()
    {
        var email = $"lifecycle-deactivate-{Guid.NewGuid():N}@lifecycle.test";
        var (client, session) = await CreateAccountClientAsync(email);
        var userId = await UserIdAsync(email);
        var tenantId = await TenantIdOfAsync(userId);

        var degreeId = await CreateDegreeAsync(client, "deactivate-keeper");
        Assert.Equal(HttpStatusCode.Created,
            (await client.PostAsJsonAsync("/api/candidates", CandidateBody(degreeId))).StatusCode);
        Assert.True(await ActiveRefreshCountAsync(userId) >= 1);

        var deactivate = await client.PostAsync("/api/auth/deactivate", null);
        Assert.Equal(HttpStatusCode.NoContent, deactivate.StatusCode);

        // Login is blocked from here on.
        var relogin = await _fixture.Factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { email, password = Password });
        Assert.Equal(HttpStatusCode.Unauthorized, relogin.StatusCode);

        // Every refresh credential of the account is revoked in the deactivation transaction.
        Assert.Equal(0, await ActiveRefreshCountAsync(userId));
        var refreshClient = AuthCookieTestKit.Attach(_fixture.Factory.CreateClient(), session.RefreshToken);
        var refresh = await refreshClient.PostAsync("/api/auth/refresh", null);
        Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);

        // The issued access token stops being accepted on the next request, with the bare
        // answer a forged token gets.
        var bearer = await TokenClientAsync(session.Token);
        var withToken = await bearer.GetAsync("/api/candidates");
        Assert.Equal(HttpStatusCode.Unauthorized, withToken.StatusCode);
        Assert.Empty(await withToken.Content.ReadAsStringAsync());

        // The tenant's data survives deactivation intact, awaiting reactivation or closure.
        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM Degrees WHERE TenantId = {tenantId}"));
        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM Candidates WHERE TenantId = {tenantId}"));
        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM Users WHERE Id = {userId} AND IsActive = 0"));
    }

    [Fact]
    public async Task Reactivate_AnonymousRoute_RefusesEveryWrongShape_AndRestoresLogin()
    {
        var email = $"lifecycle-reactivate-{Guid.NewGuid():N}@lifecycle.test";
        var (client, _) = await CreateAccountClientAsync(email);
        var anonymous = _fixture.Factory.CreateClient();

        // An active account has nothing to reopen: refused before any state changes.
        var tooEarly = await anonymous.PostAsJsonAsync("/api/auth/reactivate",
            new { email, password = Password });
        Assert.Equal(HttpStatusCode.Unauthorized, tooEarly.StatusCode);

        await client.PostAsync("/api/auth/deactivate", null);

        var unknown = await anonymous.PostAsJsonAsync("/api/auth/reactivate",
            new { email = $"ghost-{Guid.NewGuid():N}@lifecycle.test", password = Password });
        var wrong = await anonymous.PostAsJsonAsync("/api/auth/reactivate",
            new { email, password = "not-the-lifecycle-password" });
        var unverifiedEmail = $"lifecycle-unverified-{Guid.NewGuid():N}@lifecycle.test";
        await _fixture.SeedAccountAsync(unverifiedEmail, Password, verified: false);
        var unverified = await anonymous.PostAsJsonAsync("/api/auth/reactivate",
            new { email = unverifiedEmail, password = Password });

        // Every refusal is the identical 401 that login serves: same status, same body down to
        // the random per-request traceId, so the route cannot tell accounts, states or wrong
        // passwords apart.
        var loginRefusal = await anonymous.PostAsJsonAsync("/api/auth/login",
            new { email, password = "not-the-lifecycle-password" });
        Assert.Equal(HttpStatusCode.Unauthorized, loginRefusal.StatusCode);
        var shape = StripTraceId(await loginRefusal.Content.ReadAsStringAsync());
        foreach (var refusal in new[] { tooEarly, unknown, wrong, unverified })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, refusal.StatusCode);
            Assert.Equal(shape, StripTraceId(await refusal.Content.ReadAsStringAsync()));
        }

        var reopened = await anonymous.PostAsJsonAsync("/api/auth/reactivate",
            new { email, password = Password });
        Assert.Equal(HttpStatusCode.NoContent, reopened.StatusCode);

        var relaunch = await anonymous.PostAsJsonAsync("/api/auth/login",
            new { email, password = Password });
        Assert.Equal(HttpStatusCode.OK, relaunch.StatusCode);

        // Reactivation handed out no session of its own: exactly one fresh pair came from login.
        var userId = await UserIdAsync(email);
        Assert.Equal(1, await ActiveRefreshCountAsync(userId));
    }

    [Fact]
    public async Task Close_WrongPassword_IsRefusedAndChangesNothing()
    {
        var email = $"lifecycle-wrongpw-{Guid.NewGuid():N}@lifecycle.test";
        var (client, session) = await CreateAccountClientAsync(email);
        var userId = await UserIdAsync(email);
        var tenantId = await TenantIdOfAsync(userId);
        var degreeId = await CreateDegreeAsync(client, "wrongpw-keeper");

        // A wrong confirmation is refused as a client mistake - 400 with one fixed message - not
        // as a dead token, and it is byte-stable across repeats.
        var wrong = await client.PostAsJsonAsync("/api/auth/close",
            new { password = "not-the-lifecycle-password" });
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        var first = await wrong.Content.ReadAsStringAsync();
        Assert.Contains("current password", first);

        var again = await client.PostAsJsonAsync("/api/auth/close",
            new { password = "still-not-the-password" });
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        Assert.Equal(first, await again.Content.ReadAsStringAsync());

        // Nothing moved: data, account row and bearer access all survive a refused close.
        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM Degrees WHERE TenantId = {tenantId}"));
        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM Users WHERE Id = {userId}"));
        var bearer = await TokenClientAsync(session.Token);
        Assert.Equal(HttpStatusCode.OK, (await bearer.GetAsync("/api/candidates")).StatusCode);
    }

    [Fact]
    public async Task Close_WrongPasswords_RideTheLoginBudget_AndReachFourTwentyNine()
    {
        // The close route is throttled by the login policy: a valid bearer hammering wrong
        // confirmation passwords is credential guessing, and the shared budget answers 429 like
        // it does for login itself. The budget is pinned tight on a dedicated host so the shared
        // fixture's open budgets stay intact for every other test.
        const int permitLimit = 2;
        var email = $"lifecycle-throttle-{Guid.NewGuid():N}@lifecycle.test";

        var previous = new Dictionary<string, string?>
        {
            ["RateLimit__LoginPermitLimit"] = Environment.GetEnvironmentVariable("RateLimit__LoginPermitLimit"),
            ["RateLimit__LoginWindowSeconds"] = Environment.GetEnvironmentVariable("RateLimit__LoginWindowSeconds"),
        };

        HttpClient client;
        try
        {
            Environment.SetEnvironmentVariable("RateLimit__LoginPermitLimit", permitLimit.ToString());
            Environment.SetEnvironmentVariable("RateLimit__LoginWindowSeconds", "600");

            var factory = _fixture.Factory.WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.ConfigureTestServices(services =>
                    services.AddSingleton<IEmailService>(new RecordingEmailService()));
            });
            client = factory.CreateClient();
            await client.GetAsync("/health"); // pins the host while the tight values are live
        }
        finally
        {
            foreach (var entry in previous)
            {
                Environment.SetEnvironmentVariable(entry.Key, entry.Value);
            }
        }

        await _fixture.SeedAccountAsync(email, Password);

        // Permit one: the login that produces the bearer.
        var login = await client.PostAsJsonAsync("/api/auth/login",
            new { email, password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var session = (await login.Content.ReadFromJsonAsync<TokenResponse>())!;
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", session.Token);

        // Permit two: the first wrong confirmation, refused with the fixed 400.
        var wrong = await client.PostAsJsonAsync("/api/auth/close",
            new { password = "not-the-lifecycle-password" });
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);

        // Budget spent: the next wrong confirmation is throttled, whatever it contains.
        var throttled = await client.PostAsJsonAsync("/api/auth/close",
            new { password = "still-not-the-password" });
        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);
    }

    [Fact]
    public async Task Close_OneTransactionPurgesTheTenant_LeavesTheOtherTenantUntouched_AllowsReregistration()
    {
        var closedEmail = $"lifecycle-close-{Guid.NewGuid():N}@lifecycle.test";
        var otherEmail = $"lifecycle-other-{Guid.NewGuid():N}@lifecycle.test";
        var (closedClient, _) = await CreateAccountClientAsync(closedEmail);
        var (otherClient, _) = await CreateAccountClientAsync(otherEmail);

        var closedUserId = await UserIdAsync(closedEmail);
        var closedTenantId = await TenantIdOfAsync(closedUserId);
        var otherUserId = await UserIdAsync(otherEmail);
        var otherTenantId = await TenantIdOfAsync(otherUserId);
        var otherDegreeName = $"stay-{Guid.NewGuid():N}";

        var closedDegree = await CreateDegreeAsync(closedClient, $"gone-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.Created,
            (await closedClient.PostAsJsonAsync("/api/candidates", CandidateBody(closedDegree))).StatusCode);
        var otherDegree = await CreateDegreeAsync(otherClient, otherDegreeName);
        Assert.Equal(HttpStatusCode.Created,
            (await otherClient.PostAsJsonAsync("/api/candidates", CandidateBody(otherDegree))).StatusCode);

        // Credential ids of the closing account, captured before closure so the after-state is
        // asserted by primary key rather than by anything the delete removed.
        // Ids are per-table sequences, so each credential table is captured and asserted on its
        // own: a survivor from another account must never share a numeric id with a deleted row.
        var closedRefreshIds = await IdListAsync(
            $"SELECT Id FROM RefreshTokens WHERE UserId = {closedUserId}");
        var closedVerifyIds = await IdListAsync(
            $"SELECT Id FROM EmailVerificationTokens WHERE UserId = {closedUserId}");
        var closedResetIds = await IdListAsync(
            $"SELECT Id FROM PasswordResetTokens WHERE UserId = {closedUserId}");
        Assert.True(closedRefreshIds != "-1");

        var close = await closedClient.PostAsJsonAsync("/api/auth/close", new { password = Password });
        Assert.Equal(HttpStatusCode.NoContent, close.StatusCode);

        // No row of the closed tenant survives, in any table.
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM Degrees WHERE TenantId = {closedTenantId}"));
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM Candidates WHERE TenantId = {closedTenantId}"));
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM Users WHERE Id = {closedUserId}"));
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM Tenants WHERE Id = {closedTenantId}"));
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM RefreshTokens WHERE Id IN ({closedRefreshIds})"));
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM EmailVerificationTokens WHERE Id IN ({closedVerifyIds})"));
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM PasswordResetTokens WHERE Id IN ({closedResetIds})"));
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM Users WHERE TenantId = {closedTenantId}"));

        // The second tenant's rows stand untouched.
        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM Degrees WHERE Name = N'{otherDegreeName}'"));
        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM Candidates WHERE TenantId = {otherTenantId}"));
        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM Users WHERE Id = {otherUserId}"));
        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM Tenants WHERE Id = {otherTenantId}"));

        // The closed address can register again, as a fresh unverified account.
        var again = await _fixture.Factory.CreateClient().PostAsJsonAsync("/api/auth/register",
            new { email = closedEmail, password = Password });
        Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
        await _fixture.WaitForAccountAsync(closedEmail);

        var earlyLogin = await _fixture.Factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { email = closedEmail, password = Password });
        Assert.Equal(HttpStatusCode.Unauthorized, earlyLogin.StatusCode);
        var reopened = await _fixture.Factory.CreateClient().PostAsJsonAsync("/api/auth/reactivate",
            new { email = closedEmail, password = Password });
        Assert.Equal(HttpStatusCode.Unauthorized, reopened.StatusCode);
    }

    [Fact]
    public async Task ClosedAccountToken_IsRefusedOnReadAndCreate_NoOracleNoFiveOhOne_OtherAccountsUnaffected()
    {
        var goneEmail = $"lifecycle-token-{Guid.NewGuid():N}@lifecycle.test";
        var liveEmail = $"lifecycle-live-{Guid.NewGuid():N}@lifecycle.test";
        var (goneClient, goneSession) = await CreateAccountClientAsync(goneEmail);
        var (liveClient, _) = await CreateAccountClientAsync(liveEmail);

        var close = await goneClient.PostAsJsonAsync("/api/auth/close", new { password = Password });
        Assert.Equal(HttpStatusCode.NoContent, close.StatusCode);

        var ghost = await TokenClientAsync(goneSession.Token);

        // Reads and writes of the data the closed account used to own: the same bare 401 a
        // forged token gets, never a 500, never a body.
        var read = await ghost.GetAsync("/api/candidates");
        Assert.Equal(HttpStatusCode.Unauthorized, read.StatusCode);
        Assert.Empty(await read.Content.ReadAsStringAsync());

        var create = await ghost.PostAsJsonAsync("/api/degrees", new { name = $"ghost-{Guid.NewGuid():N}" });
        Assert.Equal(HttpStatusCode.Unauthorized, create.StatusCode);
        Assert.NotEqual((HttpStatusCode)500, create.StatusCode);
        Assert.Empty(await create.Content.ReadAsStringAsync());

        // A second account's token is untouched by somebody else's closure.
        Assert.Equal(HttpStatusCode.OK, (await liveClient.GetAsync("/api/candidates")).StatusCode);

        // A refused bearer on an anonymous route just leaves the request anonymous: the ghost
        // header rides along and a real login still answers normally.
        var anonymous = _fixture.Factory.CreateClient();
        anonymous.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", goneSession.Token);
        var login = await anonymous.PostAsJsonAsync("/api/auth/login",
            new { email = liveEmail, password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
    }

    // ---- helpers ----

    // OwnedSession.RefreshToken holds the cookie credential: the wire body stopped carrying it
    // the moment the cookie transport landed.
    private sealed record OwnedSession(string Token, string RefreshToken);

    private async Task<(HttpClient Client, OwnedSession Session)> CreateAccountClientAsync(string email)
    {
        await _fixture.SeedAccountAsync(email, Password);
        var login = await _fixture.Factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { email, password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var wire = (await login.Content.ReadFromJsonAsync<TokenResponse>())!;
        var (credential, _) = AuthCookieTestKit.Read(login);

        var client = _fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", wire.Token);
        return (client, new OwnedSession(wire.Token, credential!));
    }

    private async Task<HttpClient> TokenClientAsync(string token)
    {
        var client = _fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static object CandidateBody(int degreeId) => new
    {
        firstName = "Ada",
        lastName = "Lovelace",
        email = "ada@example.test",
        mobile = "1234567890",
        degreeId
    };

    private async Task<int> CreateDegreeAsync(HttpClient client, string name)
    {
        var response = await client.PostAsJsonAsync("/api/degrees", new { name });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<DegreeIdPayload>();
        return created!.Id;
    }

    private sealed record DegreeIdPayload(int Id, string Name);

    private async Task<T> QueryAsync<T>(string sql, Func<object, T> read)
    {
        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync();
        return read(value ?? throw new InvalidOperationException($"No value for: {sql}"));
    }

    // Address resolution for assertions goes through the app's own seam, never by decrypting the
    // stored column.
    private async Task<int> UserIdAsync(string email)
    {
        using var scope = _fixture.Factory.Services.CreateScope();
        var blind = scope.ServiceProvider.GetRequiredService<IEmailBlindIndex>();
        var hex = Convert.ToHexString(blind.ForLookup(email));
        return await QueryAsync($"SELECT Id FROM Users WHERE EmailLookupHash = 0x{hex}",
            value => Convert.ToInt32(value));
    }

    private Task<int> TenantIdOfAsync(int userId) =>
        QueryAsync($"SELECT TenantId FROM Users WHERE Id = {userId}", value => Convert.ToInt32(value));

    private async Task<int> ActiveRefreshCountAsync(int userId) => await ScalarAsync(
        $"SELECT COUNT(*) FROM RefreshTokens WHERE UserId = {userId} AND RevokedAtUtc IS NULL");

    private async Task<string> IdListAsync(string sql)
    {
        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var ids = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetInt32(0).ToString());
        }

        return ids.Count > 0 ? string.Join(",", ids) : "-1";
    }

    private static string StripTraceId(string body)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                return body;
            }

            return string.Join(",", document.RootElement.EnumerateObject()
                .Where(p => p.Name != "traceId")
                .Select(p => $"{p.Name}={p.Value}"));
        }
        catch (System.Text.Json.JsonException)
        {
            return body;
        }
    }

    private async Task<int> ScalarAsync(string sql)
    {
        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? 0 : Convert.ToInt32(value);
    }
}
