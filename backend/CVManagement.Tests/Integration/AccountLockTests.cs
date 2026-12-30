using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using CVManagement.Abstractions;
using CVManagement.Data;
using CVManagement.DTOs;
using CVManagement.Entities;
using CVManagement.Repositories;
using CVManagement.Services;
using CVManagement.Tests.Doubles;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CVManagement.Tests.Integration;

/// Changes to one account run one after the other and changes to different accounts never meet, so
/// neither can deadlock. The retry behind that is tested with deadlocks forced from outside. The
/// loads count deadlocks on the server, because the retry would hide them from the answers.
[Collection(SqlApiCollection.Name)]
public sealed class AccountLockTests : IAsyncLifetime
{
    private const string Password = "initial-password-1";
    private const string NewPassword = "replacement-password";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private readonly SqlApiFixture _fixture;
    private readonly WebApplicationFactory<Program> _api;
    private readonly List<int> _withTenantData = [];

    public AccountLockTests(SqlApiFixture fixture)
    {
        _fixture = fixture;
        // Cheap hashes, so that requests meet in the database and not in front of the processor.
        _api = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.Configure<PasswordHasherOptions>(options => options.IterationCount = 1000);
            services.AddSingleton<IEmailService>(new RecordingEmailService());
        }));
    }

    public Task InitializeAsync()
    {
        // Started here, because the tests ask for it from several threads at once.
        _ = _api.Services;
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        // Other suites list every candidate and degree there is.
        foreach (var id in _withTenantData)
        {
            await ExecuteAsync(
                """
                DELETE c FROM Candidates c JOIN Users u ON u.TenantId = c.TenantId WHERE u.Id = @id;
                DELETE d FROM Degrees d JOIN Users u ON u.TenantId = d.TenantId WHERE u.Id = @id;
                """, id);
        }

        await _api.DisposeAsync();
    }

    [Theory]
    [InlineData("login")]
    [InlineData("login that replaces a session")]
    [InlineData("refresh")]
    [InlineData("refresh in the grace")]
    [InlineData("refresh with a token replaced unused")]
    [InlineData("replayed refresh token")]
    [InlineData("logout")]
    [InlineData("reset")]
    [InlineData("password change")]
    [InlineData("deactivate")]
    [InlineData("reactivate")]
    [InlineData("close")]
    [InlineData("verify email")]
    [InlineData("reset mail")]
    [InlineData("verification mail")]
    public async Task EveryChange_TakesTheAccountsLockFirst_AndNeedsNoOtherAccountsRows(string path)
    {
        var account = await SeedAsync("path", verified: path is not ("verify email" or "verification mail"));
        var neighbour = await SeedAsync("neighbour");
        await LoginAsync(neighbour);
        foreach (var id in new[] { account.Id, neighbour.Id })
        {
            await AddTenantDataAsync(id);
            await IssueAsync("EmailVerificationTokens", id);
            await IssueAsync("PasswordResetTokens", id);
        }

        var locked = account.Id;
        var change = await PrepareAsync(path, account);
        if (path == "login that replaces a session")
        {
            // The session that ends belongs to somebody else, so a second lock follows the first
            // transaction; that second one is the one looked at.
            var other = await SeedAsync("replaced");
            var replaced = await LoginAsync(other);
            locked = other.Id;
            change = () => SendAsync("login", new { email = account.Email, password = Password }, replaced.Cookie);
        }

        await using var outside = await OutsideTransaction.BeginAsync(_fixture.ConnectionString);
        await outside.ExecuteAsync(
            """
            UPDATE Users SET IsActive = IsActive WHERE Id = @id;
            UPDATE RefreshTokens SET RevokedAtUtc = RevokedAtUtc WHERE UserId = @id;
            UPDATE PasswordResetTokens SET UsedAtUtc = UsedAtUtc WHERE UserId = @id;
            UPDATE EmailVerificationTokens SET UsedAtUtc = UsedAtUtc WHERE UserId = @id;
            UPDATE c SET CreationTime = c.CreationTime FROM Candidates c JOIN Users u ON u.TenantId = c.TenantId WHERE u.Id = @id;
            UPDATE d SET CreationTime = d.CreationTime FROM Degrees d JOIN Users u ON u.TenantId = d.TenantId WHERE u.Id = @id;
            """, neighbour.Id);
        await outside.LockAsync(locked);

        var running = change();
        var waiter = await outside.WaitForWaiterAsync(running);

        Assert.Equal(["APPLICATION WAIT"], await LocksOfAsync(waiter));
        await outside.UnlockAsync(locked);
        await running.WaitAsync(Timeout);
    }

    [Fact]
    public async Task ResetsInParallel_OnDifferentAccounts_AllSucceed_WithoutADeadlock()
    {
        var accounts = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => SeedAsync($"parallel-{i}")));
        var before = await DeadlocksAsync();

        for (var round = 0; round < 15; round++)
        {
            var tokens = await Task.WhenAll(accounts.Select(a => IssueAsync("PasswordResetTokens", a.Id)));
            await Task.WhenAll(accounts.Select(LoginAsync));

            var resets = await Task.WhenAll(tokens.Select(token => SendAsync("reset-password", new { token, newPassword = Password })));

            Assert.All(resets, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        }

        Assert.Equal(before, await DeadlocksAsync());
    }

    [Fact]
    public async Task EverythingAtOnce_OnOneAccount_NeverDeadlocks_AndLeavesNoSessionBehind()
    {
        var before = await DeadlocksAsync();

        for (var round = 0; round < 20; round++)
        {
            var account = await SeedAsync($"mixed-{round}");
            var sessions = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => LoginAsync(account)));
            var links = new[] { await IssueAsync("PasswordResetTokens", account.Id), await IssueAsync("PasswordResetTokens", account.Id) };

            var requests = sessions.Select(s => SendAsync("refresh", null, s.Cookie))
                .Concat(Enumerable.Range(0, 4).Select(_ => SendAsync("login", new { email = account.Email, password = Password })))
                .Concat(links.Select(token => SendAsync("reset-password", new { token, newPassword = Password })))
                .Append(DeactivateAfterAsync(round % 8, sessions[0]))
                .ToArray();
            var mails = Enumerable.Range(0, 3).Select(_ => IssueResetMailAsync(account)).ToArray();

            Assert.All(await Task.WhenAll(requests), r => Assert.True((int)r.StatusCode < 500, $"{r.RequestMessage!.RequestUri}: {r.StatusCode}"));
            await Task.WhenAll(mails);
            Assert.Equal(false, await ScalarAsync("SELECT IsActive FROM Users WHERE Id = @id", account.Id));
            Assert.Equal(0, await LiveSessionsAsync(account.Id));
        }

        Assert.Equal(before, await DeadlocksAsync());
    }

    [Fact]
    public async Task RefreshesDuringADeactivation_NeverDeadlock_AndLeaveNoSessionBehind()
    {
        var before = await DeadlocksAsync();

        for (var round = 0; round < 15; round++)
        {
            var account = await SeedAsync($"deactivating-{round}");
            var sessions = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => LoginAsync(account)));

            var answers = await Task.WhenAll(sessions.Select(s => SendAsync("refresh", null, s.Cookie))
                .Append(DeactivateAfterAsync(round % 5, sessions[0])));

            Assert.All(answers, r => Assert.True((int)r.StatusCode < 500, $"{r.RequestMessage!.RequestUri}: {r.StatusCode}"));
            Assert.Equal(0, await LiveSessionsAsync(account.Id));
        }

        Assert.Equal(before, await DeadlocksAsync());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ADeadlockVictim_IsTriedAgain_AndStoresItsWorkOnce(int deadlocks)
    {
        var account = await SeedAsync("retried");
        var token = await IssueAsync("PasswordResetTokens", account.Id);

        var login = await MakeVictimAsync(deadlocks, account.Id, () => SendAsync("login", new { email = account.Email, password = Password }));

        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Equal(1, await ScalarAsync("SELECT COUNT(*) FROM RefreshTokens WHERE UserId = @id", account.Id));

        var reset = await MakeVictimAsync(deadlocks, account.Id, () => SendAsync("reset-password", new { token, newPassword = NewPassword }));

        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        Assert.Equal(0, await LiveSessionsAsync(account.Id));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync("login", new { email = account.Email, password = NewPassword })).StatusCode);
    }

    [Fact]
    public async Task AResetThatStaysTheVictim_FailsAfterTwoRetries_ChangesNothing_AndLeavesItsLinkUsable()
    {
        var account = await SeedAsync("victim");
        var session = await LoginAsync(account);
        var token = await IssueAsync("PasswordResetTokens", account.Id);
        var other = await IssueAsync("PasswordResetTokens", account.Id);
        var hash = await ScalarAsync("SELECT PasswordHash FROM Users WHERE Id = @id", account.Id);

        var failed = await MakeVictimAsync(3, account.Id, () => SendAsync("reset-password", new { token, newPassword = NewPassword }));

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal(hash, await ScalarAsync("SELECT PasswordHash FROM Users WHERE Id = @id", account.Id));
        Assert.Equal(2, await ScalarAsync("SELECT COUNT(*) FROM PasswordResetTokens WHERE UserId = @id AND UsedAtUtc IS NULL", account.Id));
        Assert.Equal(1, await LiveSessionsAsync(account.Id));

        Assert.Equal(HttpStatusCode.OK, (await SendAsync("reset-password", new { token, newPassword = NewPassword })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync("login", new { email = account.Email, password = NewPassword })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync("refresh", null, session.Cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync("reset-password", new { token = other, newPassword = Password })).StatusCode);
    }

    [Theory]
    [InlineData(8134, "SELECT 1 / 0")]
    [InlineData(2627, "DECLARE @t TABLE (Id int PRIMARY KEY); INSERT @t VALUES (1), (1)")]
    [InlineData(547, "INSERT RefreshTokens (UserId, TokenHash, SessionStartedAtUtc, CreatedAtUtc, ExpiresAtUtc, ReplacedUnused) VALUES (-1, 'x', '2026-01-01', '2026-01-01', '2026-01-01', 0)")]
    [InlineData(1222, "SET LOCK_TIMEOUT 50; UPDATE Users SET IsActive = IsActive WHERE Id = {0}")]
    [InlineData(50000, "THROW 50000, 'Transaction was deadlocked on lock resources. Error 1205.', 1")]
    [InlineData(-2, "WAITFOR DELAY '00:00:03'")]
    public async Task AnyOtherDatabaseError_IsNotTriedAgain(int number, string sql)
    {
        var account = await SeedAsync("not-retried");
        var held = await SeedAsync("held");
        await using var outside = await OutsideTransaction.BeginAsync(_fixture.ConnectionString);
        await outside.ExecuteAsync("UPDATE Users SET IsActive = IsActive WHERE Id = @id", held.Id);
        using var scope = _api.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        context.Database.SetCommandTimeout(1);
        var tries = 0;

        var error = await Assert.ThrowsAsync<SqlException>(() => AccountTransaction.RunAsync(context, account.Id, async _ =>
        {
            tries++;
            return await context.Database.ExecuteSqlRawAsync(sql, held.Id);
        }, CancellationToken.None));

        Assert.Equal((number, 1), (error.Number, tries));
    }

    [Fact]
    public async Task AnErrorThatIsNotTheDatabases_IsNotTriedAgain()
    {
        var account = await SeedAsync("not-sql");
        using var scope = _api.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var tries = 0;

        await Assert.ThrowsAsync<TimeoutException>(() => AccountTransaction.RunAsync<int>(context, account.Id, _ =>
        {
            tries++;
            throw new TimeoutException();
        }, CancellationToken.None));

        Assert.Equal(1, tries);
    }

    /// Everything the change needs beforehand is done here, so that only the change itself is left.
    private async Task<Func<Task>> PrepareAsync(string path, Account account)
    {
        var credentials = new { email = account.Email, password = Password };
        if (path is "reactivate")
        {
            await ExecuteAsync("UPDATE Users SET IsActive = 0 WHERE Id = @id", account.Id);
        }

        var session = path is "reactivate" or "verify email" or "verification mail" ? null : await LoginAsync(account);
        switch (path)
        {
            case "refresh in the grace":
                await SucceedAsync("refresh", null, session!.Cookie);
                break;
            case "refresh with a token replaced unused":
                // Refreshed, then the first token again within the grace: the second is replaced unused.
                var second = await SucceedAsync("refresh", null, session!.Cookie);
                await SucceedAsync("refresh", null, session.Cookie);
                session = session with { Cookie = AuthCookieTestKit.Read(second).Value! };
                break;
            case "replayed refresh token":
                await ExecuteAsync("UPDATE RefreshTokens SET RevokedAtUtc = '2020-01-01' WHERE UserId = @id", account.Id);
                break;
        }

        return path switch
        {
            "login" or "login that replaces a session" => () => SucceedAsync("login", credentials),
            "refresh" or "refresh in the grace" or "refresh with a token replaced unused" => () => SucceedAsync("refresh", null, session!.Cookie),
            "replayed refresh token" => async () => Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync("refresh", null, session!.Cookie)).StatusCode),
            "logout" => () => SucceedAsync("logout", null, session!.Cookie, session.Bearer),
            "reset" => await ResetAsync(account),
            "password change" => () => SucceedAsync("change-password", new { currentPassword = Password, newPassword = NewPassword }, null, session!.Bearer),
            "deactivate" => () => SucceedAsync("deactivate", null, null, session!.Bearer),
            "reactivate" => () => SucceedAsync("reactivate", credentials),
            "close" => () => SucceedAsync("close", new { password = Password }, null, session!.Bearer),
            "verify email" => await VerifyAsync(account),
            "reset mail" => () => IssueResetMailAsync(account),
            "verification mail" => () => HandleAsync(account, digest => new ResendVerificationJob(digest)),
            _ => throw new ArgumentOutOfRangeException(nameof(path), path, null),
        };
    }

    private async Task<Func<Task>> ResetAsync(Account account)
    {
        var token = await IssueAsync("PasswordResetTokens", account.Id);
        return () => SucceedAsync("reset-password", new { token, newPassword = NewPassword });
    }

    private async Task<Func<Task>> VerifyAsync(Account account)
    {
        var token = await IssueAsync("EmailVerificationTokens", account.Id);
        return async () =>
        {
            await SucceedAsync("verify", new { token });
            Assert.Equal(true, await ScalarAsync("SELECT IsEmailVerified FROM Users WHERE Id = @id", account.Id));
            Assert.Equal(0, await ScalarAsync("SELECT COUNT(*) FROM EmailVerificationTokens WHERE UserId = @id AND UsedAtUtc IS NULL", account.Id));
        };
    }

    /// Runs the request into a deadlock the given number of times. It gets the account's lock and then
    /// waits for the refresh tokens, which are held here; asking for the account's lock closes the
    /// circle, and this side's higher priority makes the request the victim.
    private async Task<HttpResponseMessage> MakeVictimAsync(int times, int userId, Func<Task<HttpResponseMessage>> request)
    {
        await using var outside = await OutsideTransaction.BeginAsync(_fixture.ConnectionString);
        await outside.ExecuteAsync("SELECT TOP 0 1 FROM RefreshTokens WITH (TABLOCKX, HOLDLOCK)", userId);
        var before = await DeadlocksAsync();
        var running = request();

        for (var i = 0; i < times; i++)
        {
            await outside.WaitForWaiterAsync(running);
            await outside.LockAsync(userId);
            await outside.UnlockAsync(userId);
        }

        Assert.Equal(before + times, await DeadlocksAsync());
        await outside.DisposeAsync();
        return await running.WaitAsync(Timeout);
    }

    private sealed record Account(int Id, string Email);

    private sealed record Session(string Cookie, string Bearer);

    private async Task<Account> SeedAsync(string label, bool verified = true)
    {
        var email = $"lock-{label}-{Guid.NewGuid():N}@example.test";
        var id = await _fixture.SeedAccountAsync(email, Password, verified);
        using var scope = _api.Services.CreateScope();
        var hash = scope.ServiceProvider.GetRequiredService<IPasswordHasher<User>>().HashPassword(new User(), Password);
        var row = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Users.Where(u => u.Id == id);
        var stored = ((ProtectedText)hash).For(await row.Select(u => u.TenantId).SingleAsync());
        await row.ExecuteUpdateAsync(s => s.SetProperty(u => u.PasswordHash, stored));

        return new Account(id, email);
    }

    private async Task AddTenantDataAsync(int userId)
    {
        _withTenantData.Add(userId);
        using var scope = _api.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var tenantId = await context.Users.Where(u => u.Id == userId).Select(u => u.TenantId).SingleAsync();
        context.Add(new Candidate { TenantId = tenantId, FirstName = "Lock", LastName = "Test", Email = "lock@example.test" });
        context.Add(new Degree { TenantId = tenantId, Name = "Lock test" });
        await context.SaveChangesAsync();
    }

    private async Task<Session> LoginAsync(Account account)
    {
        var response = await SucceedAsync("login", new { email = account.Email, password = Password });
        return new Session(AuthCookieTestKit.Read(response).Value!, (await response.Content.ReadFromJsonAsync<TokenResponse>())!.Token);
    }

    private async Task<HttpResponseMessage> DeactivateAfterAsync(int milliseconds, Session session)
    {
        await Task.Delay(milliseconds);
        return await SucceedAsync("deactivate", null, null, session.Bearer);
    }

    private async Task<HttpResponseMessage> SucceedAsync(string route, object? body, string? cookie = null, string? bearer = null)
    {
        var response = await SendAsync(route, body, cookie, bearer);
        Assert.True(response.IsSuccessStatusCode, $"{route}: {response.StatusCode}");
        return response;
    }

    private async Task<HttpResponseMessage> SendAsync(string route, object? body, string? cookie = null, string? bearer = null)
    {
        using var client = _api.CreateDefaultClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://localhost/api/auth/{route}");
        request.Headers.TryAddWithoutValidation("Origin", "http://localhost:3000");
        request.Content = body is null ? null : JsonContent.Create(body);
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", $"{AuthCookieTestKit.CookieName}={cookie}");
        }

        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        return await client.SendAsync(request);
    }

    private Task IssueResetMailAsync(Account account) => HandleAsync(account, digest => new SendResetLinkJob(digest));

    /// Without the worker around it, which would try a failed job again.
    private async Task HandleAsync(Account account, Func<byte[], AccountJob> job)
    {
        await using var scope = _api.Services.CreateAsyncScope();
        var digest = scope.ServiceProvider.GetRequiredService<IEmailBlindIndex>().ForLookup(account.Email);
        await scope.ServiceProvider.GetRequiredService<IAccountJobHandler>().HandleAsync(job(digest), CancellationToken.None);
    }

    private async Task<string> IssueAsync(string table, int userId)
    {
        var raw = Guid.NewGuid().ToString("N");
        await ExecuteAsync(
            $"INSERT {table} (UserId, TokenHash, CreatedAtUtc, ExpiresAtUtc) VALUES (@id, '{EmailTokenService.Hash(raw)}', SYSUTCDATETIME(), DATEADD(minute, 10, SYSUTCDATETIME()))",
            userId);
        return raw;
    }

    private async Task<int> LiveSessionsAsync(int userId)
        => (int)(await ScalarAsync("SELECT COUNT(*) FROM RefreshTokens WHERE UserId = @id AND RevokedAtUtc IS NULL", userId))!;

    private async Task<long> DeadlocksAsync()
        => (long)(await ScalarAsync(
            "SELECT cntr_value FROM sys.dm_os_performance_counters WHERE counter_name LIKE 'Number of Deadlocks/sec%' AND instance_name = '_Total'", 0))!;

    /// What a session has locked or waits for, apart from the shared lock every connection has on its database.
    private async Task<string[]> LocksOfAsync(int sessionId)
        => ((string?)await ScalarAsync(
            "SELECT STRING_AGG(CONCAT(resource_type, ' ', request_status), ',') FROM sys.dm_tran_locks WHERE request_session_id = @id AND resource_type <> 'DATABASE'", sessionId))?.Split(',') ?? [];

    private Task ExecuteAsync(string sql, int id) => ScalarAsync(sql, id);

    private async Task<object?> ScalarAsync(string sql, int id)
    {
        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@id", id);
        return await command.ExecuteScalarAsync();
    }
}

/// A transaction of its own beside the API, to hold what a request needs.
internal sealed class OutsideTransaction : IAsyncDisposable
{
    private readonly string _connectionString;
    private readonly SqlConnection _connection;
    private SqlTransaction? _transaction;

    private OutsideTransaction(string connectionString)
        => (_connectionString, _connection) = (connectionString, new SqlConnection(connectionString));

    public static async Task<OutsideTransaction> BeginAsync(string connectionString)
    {
        var outside = new OutsideTransaction(connectionString);
        await outside._connection.OpenAsync();
        // Without parameters, or the setting would end with the command.
        await using (var priority = new SqlCommand("SET DEADLOCK_PRIORITY HIGH", outside._connection))
        {
            await priority.ExecuteNonQueryAsync();
        }

        outside._transaction = (SqlTransaction)await outside._connection.BeginTransactionAsync();
        return outside;
    }

    /// The same name the API uses, spelled out: a changed name would silently stop two versions of
    /// the API from waiting for each other.
    public Task LockAsync(int userId)
        => ExecuteAsync("DECLARE @r int, @name nvarchar(50) = CONCAT('account:', @id); EXEC @r = sp_getapplock @name, 'Exclusive', 'Transaction', 15000; IF @r < 0 THROW 50000, 'No lock.', 1;", userId);

    public Task UnlockAsync(int userId)
        => ExecuteAsync("DECLARE @name nvarchar(50) = CONCAT('account:', @id); EXEC sp_releaseapplock @name, 'Transaction';", userId);

    public async Task ExecuteAsync(string sql, int id)
    {
        await using var command = new SqlCommand(sql, _connection, _transaction);
        command.Parameters.AddWithValue("@id", id);
        await command.ExecuteNonQueryAsync();
    }

    public Task CommitAsync() => _transaction!.CommitAsync();

    /// The database session that waits for this one. Fails when the request ends without waiting.
    public async Task<int> WaitForWaiterAsync(Task running)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("SELECT TOP 1 CAST(session_id AS int) FROM sys.dm_exec_requests WHERE blocking_session_id = @holder", connection);
        command.Parameters.AddWithValue("@holder", _connection.ServerProcessId);

        for (var deadline = DateTime.UtcNow.AddSeconds(15); DateTime.UtcNow < deadline && !running.IsCompleted; await Task.Delay(10))
        {
            if (await command.ExecuteScalarAsync() is int waiter)
            {
                return waiter;
            }
        }

        await running.WaitAsync(TimeSpan.FromSeconds(1));
        throw new InvalidOperationException("The request finished without waiting.");
    }

    public async ValueTask DisposeAsync()
    {
        await (_transaction?.DisposeAsync() ?? ValueTask.CompletedTask);
        await _connection.DisposeAsync();
    }
}
