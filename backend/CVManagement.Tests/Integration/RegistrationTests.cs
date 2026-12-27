using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CVManagement.Abstractions;
using CVManagement.Data;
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
        var register = await client.PostAsJsonAsync("/api/auth/register", new { email, password = "flow-password-1" });
        Assert.Equal(HttpStatusCode.Accepted, register.StatusCode);
        var registerBody = await register.Content.ReadAsStringAsync();

        // No session material comes out of registration.
        Assert.DoesNotContain("\"token\"", registerBody, StringComparison.OrdinalIgnoreCase);

        // One account, in a tenant that holds nobody else.
        var userId = await _fixture.WaitForAccountAsync(email);
        Assert.Equal(1, await ScalarAsync(
            $"SELECT COUNT(*) FROM Users WHERE TenantId = (SELECT TenantId FROM Users WHERE Id = {userId})"));

        // At rest: address encrypted (no plaintext '@'), digest 32 raw binary bytes, unverified.
        var (storedEmail, digestLength, verified) = await ReadUserRowAsync(userId);
        Assert.DoesNotContain("@", storedEmail);
        Assert.Equal(32, digestLength);
        Assert.False(verified);

        // The delivered mail carries the raw token; the stored hash must be exactly its SHA-256.
        var firstMail = await recorder.WaitForAsync(email, DeliveryTimeout);
        Assert.NotNull(firstMail);
        var raw = ExtractToken(firstMail!.Body);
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

        // Full circle over HTTP: the registered, verified account signs in with its own
        // credentials - register, recorder, verify, login in one executed chain.
        var login = await client.PostAsJsonAsync("/api/auth/login",
            new { email, password = "flow-password-1" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var session = await login.Content.ReadFromJsonAsync<TokenResponse>();
        Assert.NotNull(session);

        // Second use: refused.
        var replay = await client.PostAsJsonAsync("/api/auth/verify", new { token = raw });
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        var replayBody = await replay.Content.ReadAsStringAsync();

        // An expired token fails with exactly the same body: used and expired are indistinguishable.
        var otherEmail = $"expiry-{Guid.NewGuid():N}@example.invalid";
        await client.PostAsJsonAsync("/api/auth/register", new { email = otherEmail, password = "expiry-password-1" });
        var otherId = await _fixture.WaitForAccountAsync(otherEmail);
        var otherMail = await recorder.WaitForAsync(otherEmail, DeliveryTimeout);
        Assert.NotNull(otherMail);
        var otherRaw = ExtractToken(otherMail!.Body);
        await ExecuteAsync($"UPDATE EmailVerificationTokens SET ExpiresAtUtc = DATEADD(minute, -5, GETUTCDATE()) WHERE UserId = {otherId}");

        var expired = await client.PostAsJsonAsync("/api/auth/verify", new { token = otherRaw });
        Assert.Equal(HttpStatusCode.BadRequest, expired.StatusCode);
        Assert.Equal(replayBody, await expired.Content.ReadAsStringAsync());
    }

    /// Both directions matter: registering and signing in digest the address through different
    /// methods of the seam, so either one could stop folding the case on its own.
    [Theory]
    [InlineData("casing-{0}@example.invalid", "CASING-{0}@EXAMPLE.INVALID")]
    [InlineData("Casing-{0}@Example.INVALID", "casing-{0}@example.invalid")]
    public async Task AnAddressRegisteredInOneCasing_SignsInWithAnother(string registeredAs, string signsInAs)
    {
        var (factory, recorder) = CreateRecordingFactory();
        var client = factory.CreateClient();
        var id = Guid.NewGuid().ToString("N");
        const string password = "casing-password-1";

        var register = await client.PostAsJsonAsync("/api/auth/register",
            new { email = string.Format(registeredAs, id), password });
        Assert.Equal(HttpStatusCode.Accepted, register.StatusCode);

        // Found by id, not by recipient, so this step does not depend on how the address was stored.
        await DrainAsync(client, recorder);
        var mail = Assert.Single(recorder.Messages, m => m.Recipient.Contains(id, StringComparison.OrdinalIgnoreCase));
        var verify = await client.PostAsJsonAsync("/api/auth/verify", new { token = ExtractToken(mail.Body) });
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);

        var login = await client.PostAsJsonAsync("/api/auth/login",
            new { email = string.Format(signsInAs, id), password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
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

        var userId = await _fixture.WaitForAccountAsync(email);
        var passwordHash = await ScalarAsync($"SELECT PasswordHash FROM Users WHERE Id = {userId}");
        var emptyTenants = await ScalarAsync(EmptyTenants);

        var second = await client.PostAsJsonAsync("/api/auth/register", new { email, password = "another-long-password" });
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        Assert.Equal(firstBody, await second.Content.ReadAsStringAsync());

        // Mail for the first call only (wait for it), and nothing was created by the second:
        // a second delivery to the same recipient must NOT appear within the wait window.
        Assert.NotNull(await recorder.WaitForAsync(email, DeliveryTimeout));
        await DrainAsync(client, recorder);
        Assert.Single(recorder.Messages, m => m.Recipient.Equals(email));
        Assert.Equal(userId, await _fixture.WaitForAccountAsync(email));
        Assert.Equal(passwordHash, await ScalarAsync($"SELECT PasswordHash FROM Users WHERE Id = {userId}"));
        Assert.Equal(emptyTenants, await ScalarAsync(EmptyTenants));
    }

    /// A duplicate that got as far as its tenant row and stopped would leave one of these behind.
    private const string EmptyTenants =
        "SELECT COUNT(*) FROM Tenants t WHERE NOT EXISTS (SELECT 1 FROM Users u WHERE u.TenantId = t.Id)";

    [Fact]
    public async Task Resend_OutsideTheZeroCooldownOfTheTestFixture_IssuesAFreshCredential()
    {
        // The integration tier runs with ResendCooldownSeconds=0; the cooldown branch itself is
        // pinned in the unit tier with a fixed clock.
        var (factory, recorder) = CreateRecordingFactory();
        var client = factory.CreateClient();

        var email = $"resend-{Guid.NewGuid():N}@example.invalid";
        await client.PostAsJsonAsync("/api/auth/register", new { email, password = "resend-password-1" });
        var firstMail = await recorder.WaitForAsync(email, DeliveryTimeout);
        Assert.NotNull(firstMail);
        var firstRaw = ExtractToken(firstMail!.Body);

        var resend = await client.PostAsJsonAsync("/api/auth/resend", new { email });
        Assert.Equal(HttpStatusCode.Accepted, resend.StatusCode);

        // The resend enqueues a fresh credential with a different raw token; wait until the
        // recorder shows a second message whose token differs from the first.
        var secondRaw = await AwaitDistinctTokenAsync(recorder, email, firstRaw);

        // Unknown and verified addresses answer the same fixed body without sending anything,
        // byte-identical to the sent case: the resend response cannot enumerate accounts.
        var sentBody = await resend.Content.ReadAsStringAsync();
        // Count only this recipient: the drain barrier marker is a message too.
        var before = recorder.Messages.Count(m => m.Recipient.Equals(email, StringComparison.Ordinal));
        var unknownEmail = $"nobody-{Guid.NewGuid():N}@example.invalid";
        var unknown = await client.PostAsJsonAsync("/api/auth/resend", new { email = unknownEmail });
        Assert.Equal(HttpStatusCode.Accepted, unknown.StatusCode);
        Assert.Equal(sentBody, await unknown.Content.ReadAsStringAsync());
        Assert.Equal(AuthService.PendingResendMessage,
            JsonSerializer.Deserialize<JsonElement>(sentBody).GetProperty("message").GetString());
        await DrainAsync(client, recorder);
        // The registered address stayed at its two messages, and the unknown address must have
        // received NOTHING: an enqueue on the unknown path is now directly observable.
        Assert.Equal(before, recorder.Messages.Count(m => m.Recipient.Equals(email, StringComparison.Ordinal)));
        Assert.DoesNotContain(recorder.Messages, m => m.Recipient.Equals(unknownEmail, StringComparison.Ordinal));

        // The newest link still verifies the original account.
        var userId = await _fixture.WaitForAccountAsync(email);
        var verify = await client.PostAsJsonAsync("/api/auth/verify", new { token = secondRaw });
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
        var (_, _, verified) = await ReadUserRowAsync(userId);
        Assert.True(verified);
    }

    [Fact]
    public async Task TokenTablesAndVerifiedFlag_ExistAsTheModelDeclares()
    {
        // Both token columns are plaintext digests behind unique indexes.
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
        var olderMail = await recorder.WaitForAsync(email, DeliveryTimeout);
        Assert.NotNull(olderMail);
        var olderRaw = ExtractToken(olderMail!.Body);

        await client.PostAsJsonAsync("/api/auth/resend", new { email });
        var newerRaw = await AwaitDistinctTokenAsync(recorder, email, olderRaw);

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
    public async Task RegistrationAndResend_LogNothingAboutTheAccount_EvenWhenJobsFailOrAreDropped()
    {
        // The duplicate path is a pre-check, not a database rejection: a sequential repeat
        // registration logs no failed save. The race test below covers the rejection itself.
        var capture = new CapturingProvider();
        var recorder = new RecordingEmailService();
        var store = new StoreFault();
        await using var factory = _fixture.Factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IEmailService>(recorder);
                services.AddScoped<IAccountJobHandler>(provider =>
                    new FaultyHandler(ActivatorUtilities.CreateInstance<AccountJobHandler>(provider), store));
                // The host calls UseSerilog without writeToProviders, so Serilog's factory
                // ignores registered ILoggerProviders and a capture would stay empty (verified by
                // execution: without this swap the control assertion fails on an empty capture,
                // the fact passing vacuously). Inside this test factory only, a default MEL factory
                // that writes to the capture alone replaces Serilog's, so EF Core events reach the
                // capture at every level. The capture sees the provider pipeline, not the Serilog
                // sinks; production logging configuration is untouched.
                services.AddSingleton<ILoggerFactory>(new LoggerFactory([capture]));
            });
        });
        var client = factory.CreateClient();

        var email = $"quiet-dup-{Guid.NewGuid():N}@example.invalid";
        var first = await client.PostAsJsonAsync("/api/auth/register", new { email, password = "quiet-dup-password" });
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        var firstBody = await first.Content.ReadAsStringAsync();

        var userId = await _fixture.WaitForAccountAsync(email);
        var digest = await ReadDigestAsync(userId);
        var digestHex = Convert.ToHexString(digest).ToLowerInvariant();
        var digestBase64 = Convert.ToBase64String(digest);

        var beforeDuplicate = capture.Snapshot().Count;

        // Positive control: a warning written through the factory's own logging pipeline must
        // appear in the capture, or the assertions below prove nothing.
        factory.Services.GetRequiredService<ILoggerFactory>()
            .CreateLogger("Test.Control").LogWarning("marker-{Token}", "control-7c9a");
        Assert.Contains(capture.Snapshot(), e => e.Message.Contains("control-7c9a"));

        var second = await client.PostAsJsonAsync("/api/auth/register", new { email, password = "another-long-password" });
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        Assert.Equal(firstBody, await second.Content.ReadAsStringAsync());

        // Drain first: anything the duplicate attempt did enqueue has been handed to the
        // recorder before the assertions below run.
        await DrainAsync(client, recorder);

        // Nothing at warning or above was written for the duplicate attempt (the control entry
        // excepted).
        Assert.DoesNotContain(capture.Snapshot().Skip(beforeDuplicate),
            e => e.Level >= LogLevel.Warning && e.Category != "Test.Control");
        // And still no second mail went out: the first delivery waited for, the queue drained,
        // and the count stayed at one.
        Assert.NotNull(await recorder.WaitForAsync(email, DeliveryTimeout));
        Assert.Single(recorder.Messages, m => m.Recipient.Equals(email));

        // A job the store keeps refusing, with an error that quotes everything the job carries.
        store.Quoting = $"{email} {digestHex} {digestBase64}";
        await client.PostAsJsonAsync("/api/auth/register", new { email, password = "failing-job-password" });
        var worker = typeof(AccountJobWorker).FullName;
        for (var deadline = DateTime.UtcNow + DeliveryTimeout;
             !capture.Snapshot().Any(e => e.Category == worker) && DateTime.UtcNow < deadline;)
        {
            await Task.Delay(50);
        }

        // Then two jobs that shutdown has to give up on: one stuck, one still waiting.
        store.Quoting = null;
        store.Stuck = true;
        await client.PostAsJsonAsync("/api/auth/register", new { email, password = "stuck-job-password" });
        await client.PostAsJsonAsync("/api/auth/resend", new { email });
        await factory.DisposeAsync();

        Assert.Equal(
            [
                "An account job failed 3 times and was dropped (InvalidOperationException).",
                "Shutdown dropped 2 account job(s) that had not finished.",
            ],
            capture.Snapshot().Where(e => e.Category == worker).Select(e => e.Message.Trim()));

        // Across all of it, at every level: no address, digest, token, password or hash in any line.
        var hashes = store.PasswordHashes.Append((string)(await StoredHashAsync(userId))!).ToArray();
        Assert.Equal(6, hashes.Length);
        var token = ExtractToken(recorder.Messages.Single(m => m.Recipient.Equals(email)).Body);
        AssertNeverLogged(capture, hashes.Concat([email, digestHex, digestBase64, token, EmailTokenService.Hash(token),
            "quiet-dup-password", "another-long-password", "failing-job-password", "stuck-job-password"]));
    }

    private static void AssertNeverLogged(CapturingProvider capture, IEnumerable<string> secrets)
    {
        // Not Assert.DoesNotContain on the secret itself: its failure message would print the line.
        foreach (var (secret, index) in secrets.Select((secret, index) => (secret, index)))
        {
            Assert.True(secret.Length >= 12, $"Secret {index} is too short to look for.");
            var leak = capture.Snapshot().FirstOrDefault(e => e.Message.Contains(secret, StringComparison.OrdinalIgnoreCase));
            Assert.True(leak.Category is null, $"Secret {index} was logged by {leak.Category} at {leak.Level}.");
        }
    }

    [Fact]
    public async Task PasswordRecoveryAndChange_LogNothingAboutTheAccount_EvenWhenJobsAndMailsFailOrAreDropped()
    {
        const string first = "recovery-log-password-1", second = "recovery-log-password-2", third = "recovery-log-password-3",
            guess = "recovery-log-wrong-guess";
        var capture = new CapturingProvider();
        var transport = new FailingTransport();
        var store = new StoreFault();
        await using var factory = _fixture.Factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IEmailService>(transport);
                services.AddScoped<IAccountJobHandler>(provider =>
                    new FaultyHandler(ActivatorUtilities.CreateInstance<AccountJobHandler>(provider), store));
                services.AddSingleton<ILoggerFactory>(new LoggerFactory([capture]));
            }));
        var client = factory.CreateClient();
        Task<HttpResponseMessage> PostAsync(string route, object body) => client.PostAsJsonAsync($"/api/auth/{route}", body);

        var email = $"quiet-recovery-{Guid.NewGuid():N}@example.invalid";
        var userId = await _fixture.SeedAccountAsync(email, first);
        var digest = await ReadDigestAsync(userId);
        var secrets = new List<string>
        {
            email, Convert.ToHexString(digest), Convert.ToBase64String(digest), first, second, third, guess,
            (string)(await StoredHashAsync(userId))!,
        };

        // The whole flow, right and wrong.
        await PostAsync("forgot-password", new { email });
        var token = ExtractToken((await transport.Delivered.WaitForAsync(email, DeliveryTimeout))!.Body);
        secrets.AddRange([token, EmailTokenService.Hash(token)]);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync("reset-password", new { token = "recovery-log-made-up-token", newPassword = second })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("reset-password", new { token, newPassword = second })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync("reset-password", new { token, newPassword = third })).StatusCode);
        secrets.AddRange(["recovery-log-made-up-token", (string)(await StoredHashAsync(userId))!]);

        var login = await PostAsync("login", new { email, password = second });
        var session = (await login.Content.ReadFromJsonAsync<TokenResponse>())!;
        client.DefaultRequestHeaders.Authorization = new("Bearer", session.Token);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync("change-password", new { currentPassword = guess, newPassword = third })).StatusCode);
        var change = await PostAsync("change-password", new { currentPassword = second, newPassword = third });
        Assert.Equal(HttpStatusCode.OK, change.StatusCode);
        secrets.AddRange([session.Token, AuthCookieTestKit.Read(login).Value!, AuthCookieTestKit.Read(change).Value!,
            (string)(await StoredHashAsync(userId))!]);

        // A relay that refuses the mail and quotes it, then a store that quotes the job.
        transport.Refusing = true;
        await PostAsync("forgot-password", new { email });
        var refused = await transport.Refused.Task.WaitAsync(DeliveryTimeout);
        secrets.AddRange([ExtractToken(refused), EmailTokenService.Hash(ExtractToken(refused))]);
        store.Quoting = $"{email} {Convert.ToHexString(digest)} {Convert.ToBase64String(digest)}";
        await PostAsync("forgot-password", new { email });
        var worker = typeof(AccountJobWorker).FullName;
        for (var deadline = DateTime.UtcNow + DeliveryTimeout;
             !capture.Snapshot().Any(e => e.Category == worker) && DateTime.UtcNow < deadline;)
        {
            await Task.Delay(50);
        }

        // Then two jobs that shutdown has to give up on.
        store.Quoting = null;
        store.Stuck = true;
        await PostAsync("forgot-password", new { email });
        await PostAsync("forgot-password", new { email });
        await factory.DisposeAsync();

        Assert.Equal(
            [
                "An account job failed 3 times and was dropped (InvalidOperationException).",
                "Shutdown dropped 2 account job(s) that had not finished.",
            ],
            capture.Snapshot().Where(e => e.Category == worker).Select(e => e.Message.Trim()));
        // The capture really saw the requests and the SQL, down to the lowest level.
        Assert.Contains(capture.Snapshot(), e => e.Level == LogLevel.Trace);
        Assert.Contains(capture.Snapshot(), e => e.Message.Contains("/api/auth/reset-password"));
        Assert.Contains(capture.Snapshot(), e => e.Message.Contains("INSERT INTO [PasswordResetTokens]"));
        AssertNeverLogged(capture, secrets);
    }

    /// Delivers until it is told to refuse; a refusal quotes the whole message, as a relay's may.
    private sealed class FailingTransport : IEmailService
    {
        public RecordingEmailService Delivered { get; } = new();
        public bool Refusing { get; set; }
        public TaskCompletionSource<string> Refused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task SendAsync(string recipient, string subject, string body, CancellationToken cancellationToken = default)
        {
            if (!Refusing)
            {
                return Delivered.SendAsync(recipient, subject, body, cancellationToken);
            }

            Refused.TrySetResult(body);
            throw new InvalidOperationException($"{recipient} {body}");
        }
    }

    [Fact]
    public async Task ARegistrationThatLosesTheRaceToASecondInstance_LogsNothingAboutTheAccount()
    {
        const string winnersPassword = "race-winner-password";
        var capture = new CapturingProvider();
        var recorder = new RecordingEmailService();
        var email = $"race-{Guid.NewGuid():N}@example.invalid";
        var race = new Race(() => _fixture.SeedAccountAsync(email, winnersPassword, verified: false));
        await using var factory = _fixture.Factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IEmailService>(recorder);
                services.AddScoped<IAccountJobHandler>(provider => ActivatorUtilities.CreateInstance<AccountJobHandler>(
                    provider, new RacingMailQueue(provider.GetRequiredService<IOutboundMailQueue>(), race)));
                services.AddSingleton<ILoggerFactory>(new LoggerFactory([capture]));
            }));
        var client = factory.CreateClient();
        var emptyTenants = await ScalarAsync(EmptyTenants);

        var register = await client.PostAsJsonAsync("/api/auth/register", new { email, password = "race-loser-password" });
        Assert.Equal(HttpStatusCode.Accepted, register.StatusCode);
        await DrainAsync(client, recorder);

        // The insert really reached the unique index and was refused there, once and with no retry.
        var log = capture.Snapshot();
        var failure = Assert.Single(log, e => e.Category == typeof(SaveFailureLog).FullName);
        Assert.Equal(LogLevel.Error, failure.Level);
        Assert.Equal("Saving to the database failed (DbUpdateException, SQL error 2601).", failure.Message.Trim());

        // The other instance's account stands alone, and its registration is the one that sends the mail.
        var userId = race.WinnerId;
        Assert.Equal(userId, await _fixture.WaitForAccountAsync(email));
        Assert.Equal(emptyTenants, await ScalarAsync(EmptyTenants));
        Assert.DoesNotContain(recorder.Messages, m => m.Recipient.Equals(email));

        var digest = await ReadDigestAsync(userId);
        foreach (var secret in new[]
        {
            email, Convert.ToHexString(digest), Convert.ToBase64String(digest), (string)(await StoredHashAsync(userId))!,
        })
        {
            Assert.DoesNotContain(log, e => e.Message.Contains(secret, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// Another API instance registering the same address first; it wins once.
    private sealed class Race(Func<Task<int>> register)
    {
        public int WinnerId { get; private set; }

        public async Task RunOnceAsync()
        {
            if (WinnerId == 0)
            {
                WinnerId = await register();
            }
        }
    }

    /// The handler waits for mail room between its lookup and its insert, which is where the race is lost.
    private sealed class RacingMailQueue(IOutboundMailQueue inner, Race race) : IOutboundMailQueue
    {
        public bool Enqueue(OutboundMail message) => inner.Enqueue(message);

        public async Task WaitForSpaceAsync(CancellationToken cancellationToken)
        {
            await race.RunOnceAsync();
            await inner.WaitForSpaceAsync(cancellationToken);
        }
    }

    private Task<object?> StoredHashAsync(int userId) => ScalarAsync($"SELECT PasswordHash FROM Users WHERE Id = {userId}");

    /// What the faulty handler does next, and the password hashes it was handed.
    private sealed class StoreFault
    {
        public string? Quoting { get; set; }
        public bool Stuck { get; set; }
        public System.Collections.Concurrent.ConcurrentQueue<string> PasswordHashes { get; } = new();
    }

    private sealed class FaultyHandler(IAccountJobHandler inner, StoreFault fault) : IAccountJobHandler
    {
        public async Task HandleAsync(AccountJob job, CancellationToken cancellationToken)
        {
            var hash = (job as RegisterAccountJob)?.PasswordHash;
            if (hash is not null && !fault.PasswordHashes.Contains(hash))
            {
                fault.PasswordHashes.Enqueue(hash);
            }

            if (fault.Quoting is not null)
            {
                throw new InvalidOperationException($"{fault.Quoting} {hash}");
            }

            if (fault.Stuck)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            await inner.HandleAsync(job, cancellationToken);
        }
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

        /// The host keeps logging while a test reads, so readers get a copy.
        public IReadOnlyList<(string Category, LogLevel Level, string Message)> Snapshot()
        {
            lock (Entries)
            {
                return Entries.ToArray();
            }
        }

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

    private static readonly TimeSpan DeliveryTimeout = TimeSpan.FromSeconds(15);

    /// Deterministic drain barrier: register a marker address and wait for its mail. Both the job
    /// queue and the mail queue have a single FIFO reader, so once the marker's mail is handed over,
    /// every job accepted before it has run and every message those jobs queued has gone out too -
    /// which turns "no further mail was queued for X" into a race-free assertion with no fixed sleeps.
    private static async Task DrainAsync(HttpClient client, RecordingEmailService recorder)
    {
        var marker = $"drain-{Guid.NewGuid():N}@barrier.invalid";
        var accepted = await client.PostAsJsonAsync("/api/auth/register", new { email = marker, password = "barrier-password-1" });
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.NotNull(await recorder.WaitForAsync(marker, DeliveryTimeout));
    }

    /// Waits until the recorder shows a message for recipient whose token differs from knownRaw,
    /// so a resend is observed as a genuinely new credential rather than a race against delivery.
    private static async Task<string> AwaitDistinctTokenAsync(RecordingEmailService recorder, string recipient, string knownRaw)
    {
        var deadline = DateTime.UtcNow + DeliveryTimeout;
        while (DateTime.UtcNow < deadline)
        {
            var found = recorder.Messages
                .Where(m => m.Recipient.Equals(recipient, StringComparison.Ordinal))
                .Select(m => ExtractToken(m.Body))
                .FirstOrDefault(t => t != knownRaw);
            if (found is not null)
            {
                return found;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25));
        }

        throw new TimeoutException($"no token distinct from the first arrived for {recipient}");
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
