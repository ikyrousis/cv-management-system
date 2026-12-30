using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using CVManagement.Abstractions;
using CVManagement.DTOs;
using CVManagement.Entities;
using CVManagement.Services;
using CVManagement.Tests.Doubles;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace CVManagement.Tests.Integration;

/// Password recovery through the routes, against a real SQL Server: the link, what a reset ends, what
/// it leaves alone, and what happens when it meets another reset, a login or a refresh halfway. That
/// every address costs the worker the same is in AccountJobTests.
[Collection(SqlApiCollection.Name)]
public sealed class PasswordResetTests
{
    private const string OldPassword = "initial-password-1";
    private const string NewPassword = "replacement-password";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private readonly SqlApiFixture _fixture;

    public PasswordResetTests(SqlApiFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task ForgotThenReset_ReplacesThePassword_AndStartsNoSession()
    {
        await using var mail = new MailHost(_fixture);
        var (email, userId) = await SeedAsync("replace");

        var before = DateTime.UtcNow;
        var sent = await mail.RequestLinkAsync(email);
        var after = DateTime.UtcNow;

        // Raw in the link, digest at rest, and fifteen minutes to use it.
        Assert.StartsWith("https://cv.example.invalid/reset-password?token=",
            sent.Body.Split('\n').Single(line => line.StartsWith("https://", StringComparison.Ordinal)));
        Assert.Contains("expires in 15 minutes", sent.Body);
        var token = MailQueueTests.ExtractToken(sent);
        Assert.Equal(EmailTokenService.Hash(token), await ScalarAsync("SELECT TokenHash FROM PasswordResetTokens WHERE UserId = @id", userId));
        var expires = (DateTime)(await ScalarAsync("SELECT ExpiresAtUtc FROM PasswordResetTokens WHERE UserId = @id", userId))!;
        Assert.InRange(expires, before.AddMinutes(15), after.AddMinutes(15));

        var reset = await ResetAsync(token, NewPassword);

        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        Assert.False(reset.Headers.Contains("Set-Cookie"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(email, OldPassword)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(email, NewPassword)).StatusCode);

        var stored = (string)(await ScalarAsync("SELECT PasswordHash FROM Users WHERE Id = @id", userId))!;
        Assert.DoesNotContain(NewPassword, stored);
        // A bare hash decodes to its format marker 0x01 and the hash function; this one is encrypted.
        Assert.False(stored.StartsWith("AQAAAA", StringComparison.Ordinal), "The hash is stored unencrypted.");
    }

    [Fact]
    public async Task AReset_EndsEverySessionOfTheAccount_AndNobodyElses()
    {
        await using var mail = new MailHost(_fixture);
        var (email, userId) = await SeedAsync("revoke");
        var (otherEmail, otherId) = await SeedAsync("revoke-other");
        var untouched = Credential(await LoginAsync(email, OldPassword));
        var rotated = Credential(await LoginAsync(email, OldPassword));
        var current = Credential(await RefreshAsync(rotated));
        var bystander = Credential(await LoginAsync(otherEmail, OldPassword));
        var token = MailQueueTests.ExtractToken(await mail.RequestLinkAsync(email));

        Assert.Equal(HttpStatusCode.OK, (await ResetAsync(token, NewPassword)).StatusCode);

        Assert.Equal(0, await LiveSessionsAsync(userId));
        // The rotated one is still inside its grace, which must not bring the session back either.
        foreach (var credential in new[] { rotated, current, untouched })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(credential)).StatusCode);
        }

        Assert.Equal(1, await LiveSessionsAsync(otherId));
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(bystander)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(otherEmail, OldPassword)).StatusCode);
    }

    [Fact]
    public async Task InvalidExpiredUsedAndCancelledTokens_AnswerIdentically_AndChangeNothing()
    {
        await using var mail = new MailHost(_fixture);
        var (email, _) = await SeedAsync("refused");
        var used = MailQueueTests.ExtractToken(await mail.RequestLinkAsync(email));
        var cancelled = MailQueueTests.ExtractToken(await mail.RequestLinkAsync(email));
        Assert.NotEqual(used, cancelled);
        Assert.Equal(HttpStatusCode.OK, (await ResetAsync(used, NewPassword)).StatusCode);

        var (expiredEmail, expiredId) = await SeedAsync("expired");
        var expired = MailQueueTests.ExtractToken(await mail.RequestLinkAsync(expiredEmail));
        await ScalarAsync("UPDATE PasswordResetTokens SET ExpiresAtUtc = DATEADD(second, -1, SYSUTCDATETIME()) WHERE UserId = @id", expiredId);

        // No route leaves an unverified account with a link; if one ever did, it must not open it.
        var (unverifiedEmail, unverifiedId) = await SeedAsync("unverified");
        var unverified = MailQueueTests.ExtractToken(await mail.RequestLinkAsync(unverifiedEmail));
        await ScalarAsync("UPDATE Users SET IsEmailVerified = 0 WHERE Id = @id", unverifiedId);

        var answers = new List<(HttpStatusCode, string)>();
        foreach (var token in new[] { "not-a-real-token", expired, used, cancelled, unverified })
        {
            var refused = await ResetAsync(token, "another-new-password");
            answers.Add((refused.StatusCode, await refused.Content.ReadAsStringAsync()));
        }

        Assert.Equal(HttpStatusCode.BadRequest, answers[0].Item1);
        Assert.All(answers, answer => Assert.Equal(answers[0], answer));
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(email, NewPassword)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(expiredEmail, OldPassword)).StatusCode);
    }

    [Fact]
    public async Task ADeactivatedAccount_IsReset_StaysDeactivated_AndReactivatesWithTheNewPassword()
    {
        await using var mail = new MailHost(_fixture);
        var (email, userId) = await SeedAsync("deactivated", active: false);
        var token = MailQueueTests.ExtractToken(await mail.RequestLinkAsync(email));

        Assert.Equal(HttpStatusCode.OK, (await ResetAsync(token, NewPassword)).StatusCode);

        Assert.Equal(false, await ScalarAsync("SELECT IsActive FROM Users WHERE Id = @id", userId));
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(email, NewPassword)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync("reactivate", new { email, password = OldPassword })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync("reactivate", new { email, password = NewPassword })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(email, NewPassword)).StatusCode);
    }

    [Fact]
    public async Task ForgotPassword_AnswersEveryAddressAlike_AndMailsOnlyVerifiedAccounts()
    {
        await using var mail = new MailHost(_fixture);
        var (verified, _) = await SeedAsync("mail-verified");
        var (deactivated, _) = await SeedAsync("mail-deactivated", active: false);
        var (unverified, unverifiedId) = await SeedAsync("mail-unverified", verified: false);

        var answers = new List<(HttpStatusCode, string)>();
        foreach (var email in new[] { $"mail-unknown-{Guid.NewGuid():N}@example.test", unverified, deactivated, verified })
        {
            var answer = await mail.Client.PostAsJsonAsync("/api/auth/forgot-password", new { email });
            answers.Add((answer.StatusCode, await answer.Content.ReadAsStringAsync()));
        }

        Assert.Equal(HttpStatusCode.Accepted, answers[0].Item1);
        Assert.All(answers, answer => Assert.Equal(answers[0], answer));

        // One worker, in order: once the last mail is out, the earlier jobs have all run.
        Assert.NotNull(await mail.Recorder.WaitForAsync(verified, Timeout));
        Assert.Equal([deactivated, verified], mail.Recorder.Messages.Select(m => m.Recipient));
        Assert.Equal(0, await ScalarAsync("SELECT COUNT(*) FROM PasswordResetTokens WHERE UserId = @id", unverifiedId));
    }

    [Fact]
    public async Task ResetsInParallel_ConsumeATokenOnce_AndOneAccountIsResetOnce()
    {
        await using var mail = new MailHost(_fixture);
        var (email, _) = await SeedAsync("race");

        for (var round = 0; round < 5; round++)
        {
            // Half of them share a token, the other half share another token of the same account.
            var tokens = new[]
            {
                MailQueueTests.ExtractToken(await mail.RequestLinkAsync(email)),
                MailQueueTests.ExtractToken(await mail.RequestLinkAsync(email)),
            };
            var attempts = await Task.WhenAll(Enumerable.Range(0, 6).Select(async i =>
            {
                var password = $"racing-password-{round}-{i}";
                return (Password: password, (await ResetAsync(tokens[i % 2], password)).StatusCode);
            }));

            var winner = Assert.Single(attempts, a => a.StatusCode == HttpStatusCode.OK);
            Assert.All(attempts.Where(a => a != winner), a => Assert.Equal(HttpStatusCode.BadRequest, a.StatusCode));
            Assert.Equal(HttpStatusCode.OK, (await LoginAsync(email, winner.Password)).StatusCode);
        }
    }

    [Fact]
    public async Task AResetAmongLoginsAndRefreshes_LeavesNoSessionBehind_AndFailsNobodyWithAnError()
    {
        await using var mail = new MailHost(_fixture);

        for (var round = 0; round < 8; round++)
        {
            var (email, userId) = await SeedAsync($"mixed-{round}");
            var sessions = new[] { Credential(await LoginAsync(email, OldPassword)), Credential(await LoginAsync(email, OldPassword)) };
            var token = MailQueueTests.ExtractToken(await mail.RequestLinkAsync(email));

            var reset = ResetAsync(token, NewPassword);
            var others = Enumerable.Range(0, 4)
                .Select(async i => { await Task.Delay(40 * i); return await LoginAsync(email, OldPassword); })
                .Concat(sessions.Select(async s => { await Task.Delay(Random.Shared.Next(60, 160)); return await RefreshAsync(s); }))
                .ToArray();

            Assert.Equal(HttpStatusCode.OK, (await reset).StatusCode);
            Assert.All(await Task.WhenAll(others),
                r => Assert.True(r.StatusCode is HttpStatusCode.OK or HttpStatusCode.Unauthorized, $"{r.StatusCode}"));
            Assert.Equal(0, await LiveSessionsAsync(userId));
        }
    }

    [Fact]
    public async Task ALoginThatCheckedTheOldPassword_GetsNoSession_WhenAResetFinishesFirst()
    {
        await using var mail = new MailHost(_fixture);
        var (email, userId) = await SeedAsync("overtaken");
        var token = MailQueueTests.ExtractToken(await mail.RequestLinkAsync(email));
        await using var paused = PausedAfterTheCheck(async () =>
            Assert.Equal(HttpStatusCode.OK, (await ResetAsync(token, NewPassword)).StatusCode));

        var login = await paused.CreateClient().PostAsJsonAsync("/api/auth/login", new { email, password = OldPassword });

        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
        Assert.False(login.Headers.Contains("Set-Cookie"));
        Assert.Equal(0, await LiveSessionsAsync(userId));
    }

    [Fact]
    public async Task ALoginWithAnOutdatedHash_RenewsIt_AndThePasswordKeepsWorking()
    {
        // Stored in the same transaction as the session, under the lock the reset takes too.
        var (email, userId) = await SeedAsync("outdated");
        await using var stricter = _fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.Configure<PasswordHasherOptions>(options => options.IterationCount += 1000)));
        var before = await ScalarAsync("SELECT PasswordHash FROM Users WHERE Id = @id", userId);

        var renewing = await stricter.CreateClient().PostAsJsonAsync("/api/auth/login", new { email, password = OldPassword });
        var renewed = await ScalarAsync("SELECT PasswordHash FROM Users WHERE Id = @id", userId);
        var current = await stricter.CreateClient().PostAsJsonAsync("/api/auth/login", new { email, password = OldPassword });

        Assert.Equal(HttpStatusCode.OK, renewing.StatusCode);
        Assert.NotEqual(before, renewed);
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);
        // Up to date now, so this one left it alone.
        Assert.Equal(renewed, await ScalarAsync("SELECT PasswordHash FROM Users WHERE Id = @id", userId));
    }

    [Fact]
    public async Task ALoginDuringAReset_WaitsForItToFinish()
    {
        // The reset by hand, so it can be held open. It has only the account's lock when the login
        // arrives, and writes the new hash after that.
        var (email, userId) = await SeedAsync("waits");
        var hash = _fixture.Factory.Services.GetRequiredService<IEncryptor>().EncryptString(
            new PasswordHasher<User>().HashPassword(new User(), NewPassword),
            (int)(await ScalarAsync("SELECT TenantId FROM Users WHERE Id = @id", userId))!, "User.PasswordHash");
        await using var reset = await OutsideTransaction.BeginAsync(_fixture.ConnectionString);
        await reset.LockAsync(userId);

        var login = LoginAsync(email, OldPassword);
        await reset.WaitForWaiterAsync(login);
        await reset.ExecuteAsync($"UPDATE Users SET PasswordHash = N'{hash}' WHERE Id = @id", userId);
        await reset.CommitAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, (await login).StatusCode);
        Assert.Equal(0, await LiveSessionsAsync(userId));
    }

    [Fact]
    public async Task AnAccessTokenIssuedBeforeAReset_KeepsWorkingUntilItExpires()
    {
        // A known limit, pinned so that a change to it is noticed: the README states it.
        await using var mail = new MailHost(_fixture);
        var (email, _) = await SeedAsync("access");
        var session = (await (await LoginAsync(email, OldPassword)).Content.ReadFromJsonAsync<TokenResponse>())!;
        await ResetAsync(MailQueueTests.ExtractToken(await mail.RequestLinkAsync(email)), NewPassword);

        var client = _fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/candidates")).StatusCode);
        Assert.True(session.ExpiresAtUtc <= DateTime.UtcNow.AddMinutes(15));
    }

    private async Task<(string Email, int UserId)> SeedAsync(
        string label, bool verified = true, bool active = true, string password = OldPassword)
    {
        var email = $"reset-{label}-{Guid.NewGuid():N}@example.test";
        return (email, await _fixture.SeedAccountAsync(email, password, verified, active));
    }

    private Task<HttpResponseMessage> PostAsync(string route, object body)
        => _fixture.Factory.CreateClient().PostAsJsonAsync($"/api/auth/{route}", body);

    private Task<HttpResponseMessage> LoginAsync(string email, string password)
        => PostAsync("login", new { email, password });

    private Task<HttpResponseMessage> ResetAsync(string token, string newPassword)
        => PostAsync("reset-password", new { token, newPassword });

    private Task<HttpResponseMessage> RefreshAsync(string credential)
        => AuthCookieTestKit.Attach(_fixture.Factory.CreateClient(), credential).PostAsync("/api/auth/refresh", null);

    private static string Credential(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return AuthCookieTestKit.Read(response).Value!;
    }

    private WebApplicationFactory<Program> PausedAfterTheCheck(Func<Task> meanwhile) => PausingHasher.Host(_fixture, meanwhile);

    private async Task<int> LiveSessionsAsync(int userId)
        => (int)(await ScalarAsync("SELECT COUNT(*) FROM RefreshTokens WHERE UserId = @id AND RevokedAtUtc IS NULL", userId))!;

    private async Task<object?> ScalarAsync(string sql, int id)
    {
        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@id", id);
        return await command.ExecuteScalarAsync();
    }
}

/// The API with its mail recorded, and the one thing every recovery test needs from it: a link.
internal sealed class MailHost : IAsyncDisposable
{
    private readonly WebApplicationFactory<Program> _factory;

    public MailHost(SqlApiFixture fixture)
    {
        _factory = fixture.Factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IEmailService>(Recorder)));
        Client = _factory.CreateClient();
    }

    public RecordingEmailService Recorder { get; } = new();

    public HttpClient Client { get; }

    /// Asks for a link and waits for that mail, not for an earlier one to the same address.
    public async Task<RecordingEmailService.Sent> RequestLinkAsync(string email)
    {
        var earlier = Recorder.Messages.Count(m => m.Recipient == email);
        var asked = await Client.PostAsJsonAsync("/api/auth/forgot-password", new { email });
        Assert.Equal(HttpStatusCode.Accepted, asked.StatusCode);

        for (var deadline = DateTime.UtcNow.AddSeconds(15); DateTime.UtcNow < deadline; await Task.Delay(10))
        {
            if (Recorder.Messages.Where(m => m.Recipient == email).Skip(earlier).FirstOrDefault() is { } sent)
            {
                return sent;
            }
        }

        throw new TimeoutException("No reset mail arrived.");
    }

    public ValueTask DisposeAsync() => _factory.DisposeAsync();
}

/// Lets something else happen between a successful password check and what follows from it, once.
internal sealed class PausingHasher(IPasswordHasher<User> inner, Func<Task> meanwhile) : IPasswordHasher<User>
{
    private int _paused;

    public static WebApplicationFactory<Program> Host(SqlApiFixture fixture, Func<Task> meanwhile)
        => fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<IPasswordHasher<User>>(provider => new PausingHasher(
                new PasswordHasher<User>(provider.GetRequiredService<IOptions<PasswordHasherOptions>>()), meanwhile))));

    public string HashPassword(User user, string password) => inner.HashPassword(user, password);

    public PasswordVerificationResult VerifyHashedPassword(User user, string hashedPassword, string providedPassword)
    {
        var result = inner.VerifyHashedPassword(user, hashedPassword, providedPassword);
        if (result != PasswordVerificationResult.Failed && Interlocked.Exchange(ref _paused, 1) == 0)
        {
            Task.Run(meanwhile).GetAwaiter().GetResult();
        }

        return result;
    }
}
