using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CVManagement.Abstractions;
using CVManagement.DTOs;
using CVManagement.Services;
using CVManagement.Tests.Doubles;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CVManagement.Tests.Integration;

/// Registration and verification against the real API and a real SQL Server, with delivery
/// captured by the recorder: what is stored (plaintext digests, no converters), what is sent
/// (links from the configured URL only), and what the caller may never learn (whether an
/// address was already registered). Mail and login-side gating notes live in the README.
[Collection(SqlApiCollection.Name)]
public sealed class RegistrationTests
{
    private readonly SqlApiFixture _fixture;

    public RegistrationTests(SqlApiFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task RegisterThenVerify_CompletesEndToEnd_AtRestAndOnTheWire()
    {
        var (factory, recorder) = CreateRecordingFactory();
        var client = factory.CreateClient();

        var email = $"flow-{Guid.NewGuid():N}@example.invalid";
        var tenantsBefore = Convert.ToInt64((await ScalarAsync("SELECT COUNT(*) FROM Tenants"))!);
        var usersBefore = Convert.ToInt64((await ScalarAsync("SELECT COUNT(*) FROM Users"))!);

        var register = await client.PostAsJsonAsync("/api/auth/register", new { email, password = "flow-password-1" });
        Assert.Equal(HttpStatusCode.Accepted, register.StatusCode);
        var registerBody = await register.Content.ReadAsStringAsync();

        // No session material comes out of registration.
        Assert.DoesNotContain("\"token\"", registerBody, StringComparison.OrdinalIgnoreCase);

        var oneNewTenant = Convert.ToInt64((await ScalarAsync("SELECT COUNT(*) FROM Tenants"))!) == tenantsBefore + 1;
        var oneNewUser = Convert.ToInt64((await ScalarAsync("SELECT COUNT(*) FROM Users"))!) == usersBefore + 1;
        Assert.True(oneNewTenant);
        Assert.True(oneNewUser);

        var userId = Convert.ToInt32((await ScalarAsync("SELECT MAX(Id) FROM Users"))!);

        // At rest: address encrypted (no plaintext '@'), digest 32 raw binary bytes, unverified.
        var (storedEmail, digestLength, verified) = await ReadUserRowAsync(userId);
        Assert.DoesNotContain("@", storedEmail);
        Assert.Equal(32, digestLength);
        Assert.False(verified);

        // The recorded mail carries the raw token; the stored hash must be exactly its SHA-256.
        var raw = ExtractToken(recorder.BodyContaining("verify-email"));
        var tokenRow = await ReadTokenRowAsync(userId);
        Assert.Equal(Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(raw))), tokenRow.TokenHash);
        Assert.NotEqual(raw, tokenRow.TokenHash);
        Assert.True(tokenRow.ExpiresAtUtc > DateTime.UtcNow, "the configured lifetime must be live");

        // Consume and flag in one shot.
        var verify = await client.PostAsJsonAsync("/api/auth/verify", new { token = raw });
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
        Assert.Equal("Email verified.", (await verify.Content.ReadFromJsonAsync<MessageDto>())!.Message);

        var (_, _, verifiedNow) = await ReadUserRowAsync(userId);
        Assert.True(verifiedNow);
        var consumed = await ReadTokenRowAsync(userId);
        Assert.NotNull(consumed.UsedAtUtc);

        // Second use: refused.
        var replay = await client.PostAsJsonAsync("/api/auth/verify", new { token = raw });
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        var replayBody = await replay.Content.ReadAsStringAsync();

        // An expired token fails with exactly the same body: used and expired are indistinguishable.
        var otherEmail = $"expiry-{Guid.NewGuid():N}@example.invalid";
        await client.PostAsJsonAsync("/api/auth/register", new { email = otherEmail, password = "expiry-password-1" });
        var otherId = Convert.ToInt32((await ScalarAsync("SELECT MAX(Id) FROM Users"))!);
        var otherRaw = ExtractToken(recorder.Messages.Last(m => m.Recipient.Equals(otherEmail)).Body);
        await ExecuteAsync($"UPDATE EmailVerificationTokens SET ExpiresAtUtc = DATEADD(minute, -5, GETUTCDATE()) WHERE UserId = {otherId}");

        var expired = await client.PostAsJsonAsync("/api/auth/verify", new { token = otherRaw });
        Assert.Equal(HttpStatusCode.BadRequest, expired.StatusCode);
        Assert.Equal(replayBody, await expired.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task SecondRegistrationOfTheSameAddress_IsIdenticalAndSendsNoSecondMail()
    {
        var (factory, recorder) = CreateRecordingFactory();
        var client = factory.CreateClient();

        var email = $"dup-{Guid.NewGuid():N}@example.invalid";
        var first = await client.PostAsJsonAsync("/api/auth/register", new { email, password = "duplicate-password-1" });
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        var firstBody = await first.Content.ReadAsStringAsync();

        var tenantsBefore = Convert.ToInt64((await ScalarAsync("SELECT COUNT(*) FROM Tenants"))!);
        var usersBefore = Convert.ToInt64((await ScalarAsync("SELECT COUNT(*) FROM Users"))!);

        var second = await client.PostAsJsonAsync("/api/auth/register", new { email, password = "another-long-password" });
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        Assert.Equal(firstBody, await second.Content.ReadAsStringAsync());

        // Mail for the first call only, and nothing was created by the second.
        Assert.Single(recorder.Messages, m => m.Recipient.Equals(email));
        Assert.Equal(tenantsBefore, Convert.ToInt64((await ScalarAsync("SELECT COUNT(*) FROM Tenants"))!));
        Assert.Equal(usersBefore, Convert.ToInt64((await ScalarAsync("SELECT COUNT(*) FROM Users"))!));
    }

    [Fact]
    public async Task Resend_OutsideTheZeroCooldownOfTheTestFixture_IssuesAFreshCredential()
    {
        // The integration tier runs with ResendCooldownSeconds=0; the cooldown branch itself is
        // pinned in the unit tier with a fixed clock.
        var (factory, recorder) = CreateRecordingFactory();
        var client = factory.CreateClient();

        var email = $"resend-{Guid.NewGuid():N}@example.invalid";
        await client.PostAsJsonAsync("/api/auth/register", new { email, password = "resend-password-1" });
        var firstRaw = ExtractToken(recorder.Messages.Last(m => m.Recipient.Equals(email)).Body);

        var resend = await client.PostAsJsonAsync("/api/auth/resend", new { email });
        Assert.Equal(HttpStatusCode.Accepted, resend.StatusCode);

        var secondRaw = ExtractToken(recorder.Messages.Last(m => m.Recipient.Equals(email)).Body);
        Assert.NotEqual(firstRaw, secondRaw);

        // Unknown and verified addresses answer the same fixed body without sending anything,
        // byte-identical to the sent case: the resend response cannot enumerate accounts.
        var sentBody = await resend.Content.ReadAsStringAsync();
        var before = recorder.Messages.Count;
        var unknown = await client.PostAsJsonAsync("/api/auth/resend", new { email = $"nobody-{Guid.NewGuid():N}@example.invalid" });
        Assert.Equal(HttpStatusCode.Accepted, unknown.StatusCode);
        Assert.Equal(sentBody, await unknown.Content.ReadAsStringAsync());
        Assert.Equal(AuthService.PendingResendMessage,
            JsonSerializer.Deserialize<JsonElement>(sentBody).GetProperty("message").GetString());
        Assert.Equal(before, recorder.Messages.Count);

        // The newest link still verifies the original account.
        var userId = Convert.ToInt32((await ScalarAsync("SELECT MAX(Id) FROM Users"))!);
        var verify = await client.PostAsJsonAsync("/api/auth/verify", new { token = secondRaw });
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
        var (_, _, verified) = await ReadUserRowAsync(userId);
        Assert.True(verified);
    }

    [Fact]
    public async Task TokenTablesAndVerifiedFlag_ExistAsTheModelDeclares()
    {
        // The reset credential table ships with S4's schema even though its endpoints land in the
        // recovery package; both token columns are plaintext digests behind unique indexes.
        foreach (var table in new[] { "EmailVerificationTokens", "PasswordResetTokens" })
        {
            Assert.Equal(1L, Convert.ToInt64((await ScalarAsync($"SELECT COUNT(*) FROM sys.tables WHERE name = '{table}'"))!));
            Assert.Equal(1L, Convert.ToInt64((await ScalarAsync(
                "SELECT COUNT(*) FROM sys.indexes i JOIN sys.tables t ON i.object_id = t.object_id " +
                $"WHERE t.name = '{table}' AND i.name = 'IX_{table}_TokenHash' AND i.is_unique = 1"))!));
            Assert.Equal(1L, Convert.ToInt64((await ScalarAsync(
                "SELECT COUNT(*) FROM sys.columns c JOIN sys.tables t ON c.object_id = t.object_id " +
                $"WHERE t.name = '{table}' AND c.name = 'TokenHash' AND c.is_nullable = 0"))!));
        }

        Assert.Equal(1L, Convert.ToInt64((await ScalarAsync(
            "SELECT COUNT(*) FROM sys.columns c JOIN sys.tables t ON c.object_id = t.object_id " +
            "WHERE t.name = 'Users' AND c.name = 'IsEmailVerified' AND c.is_nullable = 0"))!));
    }

    [Fact]
    public async Task ResendThenVerifyWithTheNewerToken_RetiresTheOlderOne()
    {
        var (factory, recorder) = CreateRecordingFactory();
        var client = factory.CreateClient();

        var email = $"superseded-{Guid.NewGuid():N}@example.invalid";
        await client.PostAsJsonAsync("/api/auth/register", new { email, password = "supersede-password-1" });
        var olderRaw = ExtractToken(recorder.Messages.Last(m => m.Recipient.Equals(email)).Body);

        await client.PostAsJsonAsync("/api/auth/resend", new { email });
        var newerRaw = ExtractToken(recorder.Messages.Last(m => m.Recipient.Equals(email)).Body);
        Assert.NotEqual(olderRaw, newerRaw);

        var verify = await client.PostAsJsonAsync("/api/auth/verify", new { token = newerRaw });
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);

        // The superseded link is dead, and it answers with the standard body, byte-identical
        // to what a used token answers (the replay refusal in the end-to-end fact).
        var stale = await client.PostAsJsonAsync("/api/auth/verify", new { token = olderRaw });
        Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
        var staleBody = await stale.Content.ReadAsStringAsync();

        // A second attempt answers byte-identically: used, superseded and expired are one shape.
        var again = await client.PostAsJsonAsync("/api/auth/verify", new { token = newerRaw });
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        Assert.Equal(staleBody, await again.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task SecondRegistrationOfAnExistingAddress_LogsNothingAtWarningOrAbove_AndNothingCarriesTheDigest()
    {
        // The duplicate path is a pre-check, not a database rejection: no EF Core error log with
        // the lookup digest in its text may be produced for a sequential repeat registration.
        var capture = new CapturingProvider();
        var recorder = new RecordingEmailService();
        using var factory = _fixture.Factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IEmailService>(recorder);
                services.AddSingleton<ILoggerProvider>(capture);
                // The host calls UseSerilog without writeToProviders, so Serilog's factory
                // ignores registered ILoggerProviders and a capture would stay empty (verified by
                // execution: without this swap the control assertion fails on an empty capture,
                // the fact passing vacuously). Inside this test factory only, the default MEL
                // factory - built FROM THE DI-REGISTERED PROVIDERS - replaces Serilog's, so EF
                // Core events reach the capture. The capture sees the provider pipeline, not the
                // Serilog sinks; production logging configuration is untouched.
                services.AddSingleton<ILoggerFactory>(provider =>
                    new LoggerFactory(provider.GetServices<ILoggerProvider>()));
            });
        });
        var client = factory.CreateClient();

        var email = $"quiet-dup-{Guid.NewGuid():N}@example.invalid";
        var first = await client.PostAsJsonAsync("/api/auth/register", new { email, password = "quiet-dup-password" });
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        var firstBody = await first.Content.ReadAsStringAsync();

        var userId = Convert.ToInt32((await ScalarAsync("SELECT MAX(Id) FROM Users"))!);
        var digest = await ReadDigestAsync(userId);
        var digestHex = Convert.ToHexString(digest).ToLowerInvariant();
        var digestBase64 = Convert.ToBase64String(digest);

        capture.Entries.Clear();

        // Positive control: a warning written through the factory's own logging pipeline must
        // appear in the capture, or the assertions below prove nothing.
        factory.Services.GetRequiredService<ILoggerFactory>()
            .CreateLogger("Test.Control").LogWarning("marker-{Token}", "control-7c9a");
        Assert.Contains(capture.Entries, e => e.Message.Contains("control-7c9a"));

        var second = await client.PostAsJsonAsync("/api/auth/register", new { email, password = "another-long-password" });
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        Assert.Equal(firstBody, await second.Content.ReadAsStringAsync());

        // Nothing at warning or above was written for the duplicate attempt (the control entry
        // excepted), and no captured line carries the digest in any rendering.
        Assert.Empty(capture.Entries.Where(e => e.Level >= LogLevel.Warning && e.Category != "Test.Control"));
        Assert.DoesNotContain(capture.Entries, e => e.Message.Contains(digestHex, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(capture.Entries, e => e.Message.Contains(digestBase64, StringComparison.OrdinalIgnoreCase));
        // And still no second mail went out.
        Assert.Single(recorder.Messages, m => m.Recipient.Equals(email));
    }

    private async Task<byte[]> ReadDigestAsync(int userId)
    {
        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT EmailLookupHash FROM Users WHERE Id = @id";
        command.Parameters.AddWithValue("@id", userId);
        return (byte[])(await command.ExecuteScalarAsync())!;
    }

    /// Test log sink: records (category, level, rendered message) for every logger the host creates.
    private sealed class CapturingProvider : ILoggerProvider
    {
        public List<(string Category, LogLevel Level, string Message)> Entries { get; } = [];

        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => new Collector(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Collector(CapturingProvider owner, string category) : Microsoft.Extensions.Logging.ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull
                => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
                where TState : notnull
            {
                lock (owner.Entries)
                {
                    owner.Entries.Add((category, logLevel, formatter(state, exception) + " " + exception));
                }
            }
        }
    }

    private (WebApplicationFactory<Program> Factory, RecordingEmailService Recorder) CreateRecordingFactory()
    {
        var recorder = new RecordingEmailService();
        var factory = _fixture.Factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IEmailService>(recorder)));
        factory.CreateClient();
        return (factory, recorder);
    }

    private static string ExtractToken(string body)
    {
        var marker = "token=";
        var start = body.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        var end = body.IndexOfAny(['\n', '\r', ' '], start);
        return Uri.UnescapeDataString(end < 0 ? body[start..] : body[start..end]).Trim();
    }

    private async Task<(string Email, int DigestLength, bool Verified)> ReadUserRowAsync(int userId)
    {
        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Email, DATALENGTH(EmailLookupHash), IsEmailVerified FROM Users WHERE Id = @id";
        command.Parameters.AddWithValue("@id", userId);

        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetString(0), reader.GetInt32(1), reader.GetBoolean(2));
    }

    private async Task<(string TokenHash, DateTime ExpiresAtUtc, DateTime? UsedAtUtc)> ReadTokenRowAsync(int userId)
    {
        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT TOP 1 TokenHash, ExpiresAtUtc, UsedAtUtc FROM EmailVerificationTokens WHERE UserId = @id ORDER BY Id DESC";
        command.Parameters.AddWithValue("@id", userId);

        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetString(0), reader.GetDateTime(1), reader.IsDBNull(2) ? null : reader.GetDateTime(2));
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}
