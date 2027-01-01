using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using CVManagement.Abstractions;
using CVManagement.Data;
using CVManagement.Entities;
using CVManagement.Extensions;
using CVManagement.Services;
using CVManagement.Tests.Doubles;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CVManagement.Tests.Integration;

/// A key change as an operator does it: the API restarted with other settings, and the command. Each
/// test has a database of its own, because the other suites read theirs with the first key only.
[Collection(SqlApiCollection.Name)]
public sealed class KeyRotationTests(SqlApiFixture fixture) : IAsyncLifetime
{
    private const string Password = "rotation-password-1";

    private static readonly (string Id, byte[] Key) Old = ("1", RandomNumberGenerator.GetBytes(32));
    private static readonly (string Id, byte[] Key) New = ("2", RandomNumberGenerator.GetBytes(32));
    private static readonly byte[] Cv = RandomNumberGenerator.GetBytes(4096);

    private readonly string _database = new SqlConnectionStringBuilder(fixture.ConnectionString)
    {
        InitialCatalog = $"KeyRotation{Guid.NewGuid():N}"
    }.ConnectionString;

    private readonly CapturingProvider _log = new();
    private readonly List<WebApplicationFactory<Program>> _hosts = [];
    private WebApplicationFactory<Program> _rotating = null!;
    private Account _first = null!;
    private Account _second = null!;

    public async Task InitializeAsync()
    {
        var before = Start(Old);
        _first = await SeedAsync(before, "first");
        _second = await SeedAsync(before, "second");
        _rotating = Start(New, Old);
    }

    public async Task DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task AStoppedRotation_ContinuesWhereItStopped_AndThenTheOldKeyCanGo()
    {
        var withoutOldKey = Start(New);
        var refused = await Assert.ThrowsAsync<UnreadableStoredDataException>(() => ReadAsync(withoutOldKey, _first, _first.WithCv));
        Assert.Contains("unknown key id 1", refused.ToString());
        Assert.Equal("Ada", (await ReadAsync(_rotating, _first, _first.WithCv))!.FirstName.Value);
        var hashSeenByALogin = await StoredHashAsync(_rotating, _first);

        await using (var outside = await OutsideTransaction.BeginAsync(_database))
        {
            using var stop = new CancellationTokenSource();
            await outside.ExecuteAsync("UPDATE Candidates SET CreationTime = CreationTime WHERE Id = @id", _first.WithoutCv);
            var stopped = RotateKeysCommand.RunAsync(_rotating.Services, stop.Token);
            await outside.WaitForWaiterAsync(stopped);
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<Exception>(() => stopped);
        }

        await AssertKeyIdAsync(2, "Users", _first.UserId);
        await AssertKeyIdAsync(2, "Candidates", _first.WithCv);
        await AssertKeyIdAsync(1, "Candidates", _first.WithoutCv);
        var done = await RowAsync("Candidates", _first.WithCv);

        Assert.Equal(0, await RotateKeysCommand.RunAsync(_rotating.Services));

        // A rewrite uses a new nonce, so the same bytes mean that the row was left alone.
        Assert.Equal(done, await RowAsync("Candidates", _first.WithCv));
        foreach (var account in new[] { _first, _second })
        {
            await AssertKeyIdAsync(2, "Users", account.UserId);
            await AssertKeyIdAsync(2, "Candidates", account.WithCv);
            await AssertKeyIdAsync(2, "Candidates", account.WithoutCv);

            var candidate = (await ReadAsync(withoutOldKey, account, account.WithCv))!;
            Assert.Equal(("Ada", "Lovelace", "ada@example.test", "0123456789", "cv.pdf"),
                (candidate.FirstName.Value, candidate.LastName.Value, candidate.Email.Value, candidate.Mobile!.Value, candidate.CVFileName!.Value));
            Assert.Equal(Cv, candidate.CVFile!.Value);
            Assert.Null((await ReadAsync(withoutOldKey, account, account.WithoutCv))!.CVFile);

            var login = await withoutOldKey.CreateClient().PostAsJsonAsync("/api/auth/login", new { email = account.Email, password = Password });
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        }

        // A login that read the account before the rewrite and stores its session after it.
        using var scope = _rotating.Services.CreateScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<IUserRepository>().TryStartSessionAsync(
            _first.UserId, hashSeenByALogin, null, new RefreshToken
            {
                UserId = _first.UserId,
                TokenHash = $"{Guid.NewGuid():N}",
                CreatedAtUtc = DateTime.UtcNow,
                ExpiresAtUtc = DateTime.UtcNow.AddDays(1)
            }));
    }

    [Fact]
    public async Task AnEditDuringTheRotation_IsKept_AndACandidateDeletedMeanwhileIsSkipped()
    {
        var edited = _rotating.Services.GetRequiredService<IEncryptor>().EncryptString("Edited", _first.TenantId, "Candidate.FirstName");
        await using var outside = await OutsideTransaction.BeginAsync(_database);
        await outside.ExecuteAsync($"UPDATE Candidates SET FirstName = N'{edited}' WHERE Id = @id", _first.WithCv);
        await outside.ExecuteAsync("DELETE FROM Candidates WHERE Id = @id", _first.WithoutCv);

        var running = RotateKeysCommand.RunAsync(_rotating.Services);
        await outside.WaitForWaiterAsync(running);
        await outside.CommitAsync();

        Assert.Equal(0, await running);
        await AssertKeyIdAsync(2, "Candidates", _first.WithCv);
        var candidate = (await ReadAsync(_rotating, _first, _first.WithCv))!;
        Assert.Equal(("Edited", "Lovelace"), (candidate.FirstName.Value, candidate.LastName.Value));
        Assert.Equal(Cv, candidate.CVFile!.Value);
        Assert.Null(await ReadAsync(_rotating, _first, _first.WithoutCv));
    }

    [Fact]
    public async Task UnreadableRows_AreNamedAndLeft_TheRestIsRewritten_AndTheCommandFails()
    {
        await ExecuteAsync($"""
            UPDATE Candidates SET LastName = N'not-ciphertext' WHERE Id = {_first.WithCv};
            UPDATE Users SET Email = PasswordHash WHERE Id = {_second.UserId};
            """);

        Assert.Equal(1, await RotateKeysCommand.RunAsync(_rotating.Services));

        // EF Core logs the failed query as well, in a line of its own.
        var messages = _log.Snapshot().Where(e => e.Level == LogLevel.Error && e.Category.StartsWith("CVManagement.")).Select(e => e.Message.Trim()).ToArray();
        Assert.Equal(
            [
                $"Security event: stored value refused, table Users, column Email, row {_second.UserId}, reason: authentication failed",
                $"Security event: stored value refused, table Candidates, column LastName, row {_first.WithCv}, reason: not valid base64",
                "Key rotation is not finished: 4 rows rewritten, 2 rows left. Keep the previous key."
            ], messages);
        Assert.DoesNotContain(_log.Snapshot(), e => e.Message.Contains("not-ciphertext"));
        await AssertKeyIdAsync(2, "Users", _first.UserId);
        await AssertKeyIdAsync(2, "Candidates", _second.WithCv);
    }

    /// Program reads its keys while it starts, so they are in the environment for just that long.
    private WebApplicationFactory<Program> Start((string Id, byte[] Key) current, (string Id, byte[] Key)? previous = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings__CVManagement"] = _database,
            ["CvEncryption__KeyId"] = current.Id,
            ["CvEncryption__Key"] = Convert.ToBase64String(current.Key),
            ["CvEncryption__PreviousKeyId"] = previous?.Id,
            ["CvEncryption__PreviousKey"] = previous is { } p ? Convert.ToBase64String(p.Key) : null
        };
        var restore = settings.Keys.ToDictionary(name => name, Environment.GetEnvironmentVariable);

        try
        {
            foreach (var (name, value) in settings)
            {
                Environment.SetEnvironmentVariable(name, value);
            }

            var host = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IEmailService>(new RecordingEmailService());
                services.AddSingleton<ILoggerFactory>(new LoggerFactory([_log]));
            }));
            _hosts.Add(host);
            _ = host.Services;

            return host;
        }
        finally
        {
            foreach (var (name, value) in restore)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }

    private static async Task<Account> SeedAsync(WebApplicationFactory<Program> host, string label)
    {
        using var scope = host.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var identity = scope.ServiceProvider.GetRequiredService<IEmailBlindIndex>().Create($"rotation-{label}@example.test");

        var tenant = new Tenant { CreatedAtUtc = DateTime.UtcNow };
        context.Tenants.Add(tenant);
        await context.SaveChangesAsync();

        var user = new User { TenantId = tenant.Id, Email = identity.Email, EmailLookupHash = identity.LookupHash, IsEmailVerified = true };
        user.PasswordHash = scope.ServiceProvider.GetRequiredService<IPasswordHasher<User>>().HashPassword(user, Password);
        var withCv = new Candidate
        {
            TenantId = tenant.Id, FirstName = "Ada", LastName = "Lovelace", Email = "ada@example.test", Mobile = "0123456789",
            CVFile = Cv, CVFileName = "cv.pdf", CVContentType = "application/pdf"
        };
        context.AddRange(user, withCv);
        await context.SaveChangesAsync();
        var withoutCv = new Candidate { TenantId = tenant.Id, FirstName = "Grace", LastName = "Hopper", Email = "grace@example.test" };
        context.Add(withoutCv);
        await context.SaveChangesAsync();

        return new Account(tenant.Id, user.Id, identity.Email, withCv.Id, withoutCv.Id);
    }

    /// With its CV, which the repository reads separately.
    private static async Task<Candidate?> ReadAsync(WebApplicationFactory<Program> host, Account account, int candidateId)
    {
        using var scope = host.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentTenant>().ActFor(account.TenantId);

        var candidates = scope.ServiceProvider.GetRequiredService<ICandidateRepository>();
        var candidate = await candidates.FindAsync(candidateId, account.TenantId);
        if (candidate is not null)
        {
            candidate.CVFile = (await candidates.GetCvAsync(candidateId, account.TenantId))?.Content;
        }

        return candidate;
    }

    private static async Task<string> StoredHashAsync(WebApplicationFactory<Program> host, Account account)
    {
        using var scope = host.Services.CreateScope();

        return (await scope.ServiceProvider.GetRequiredService<IUserRepository>().FindAsync(account.UserId))!.PasswordHash.Value;
    }

    /// Every encrypted column of the row was written under this key.
    private async Task AssertKeyIdAsync(byte expected, string table, int id)
        => Assert.All(await RowAsync(table, id), value => Assert.Equal(expected, Convert.FromBase64String(value)[1]));

    /// The encrypted columns of one row as stored, all as base64.
    private async Task<List<string>> RowAsync(string table, int id)
    {
        var columns = table == "Users" ? "Email, PasswordHash" : "FirstName, LastName, Email, Mobile, CVFileName, CVFile";
        await using var connection = new SqlConnection(_database);
        await connection.OpenAsync();
        await using var command = new SqlCommand($"SELECT {columns} FROM {table} WHERE Id = {id}", connection);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());

        return Enumerable.Range(0, reader.FieldCount).Where(i => !reader.IsDBNull(i))
            .Select(i => reader.GetValue(i) is byte[] bytes ? Convert.ToBase64String(bytes) : reader.GetString(i)).ToList();
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqlConnection(_database);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed record Account(int TenantId, int UserId, string Email, int WithCv, int WithoutCv);
}
