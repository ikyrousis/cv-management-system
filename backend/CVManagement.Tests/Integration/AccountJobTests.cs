using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CVManagement.Abstractions;
using CVManagement.Data;
using CVManagement.Services;
using CVManagement.Tests.Doubles;
using CVManagement.Validation;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CVManagement.Tests.Integration;

/// Registration, resend and forgot password with the background half held still, backed up or cut short: what the
/// caller sees, and what becomes of the accounts.
[Collection(SqlApiCollection.Name)]
public sealed class AccountJobTests
{
    private const string Password = "account-job-password-1";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private readonly SqlApiFixture _fixture;

    public AccountJobTests(SqlApiFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task WithTheWorkerPaused_EveryAddressGetsTheSameAnswer()
    {
        var gate = new Gate();
        await using var factory = CreateFactory(new RecordingEmailService(), jobGate: gate);
        var client = factory.CreateClient();
        var verified = await SeedAsync("paused-verified", verified: true);
        var unverified = await SeedAsync("paused-unverified", verified: false);

        var registerNew = await AnswerAsync(client, "register", NewAddress("paused-new"));
        Assert.Equal(HttpStatusCode.Accepted, registerNew.Status);
        Assert.Equal(registerNew, await AnswerAsync(client, "register", verified));
        Assert.Equal(registerNew, await AnswerAsync(client, "register", unverified));

        var resendUnknown = await AnswerAsync(client, "resend", NewAddress("paused-unknown"));
        Assert.Equal(HttpStatusCode.Accepted, resendUnknown.Status);
        Assert.Equal(resendUnknown, await AnswerAsync(client, "resend", verified));
        Assert.Equal(resendUnknown, await AnswerAsync(client, "resend", unverified));

        var deactivated = await SeedAsync("paused-deactivated", verified: true, active: false);
        var forgotUnknown = await AnswerAsync(client, "forgot-password", NewAddress("paused-forgot"));
        Assert.Equal(HttpStatusCode.Accepted, forgotUnknown.Status);
        Assert.Equal(forgotUnknown, await AnswerAsync(client, "forgot-password", verified));
        Assert.Equal(forgotUnknown, await AnswerAsync(client, "forgot-password", unverified));
        Assert.Equal(forgotUnknown, await AnswerAsync(client, "forgot-password", deactivated));

        gate.Open();
    }

    /// The contract behind the timing test, without a clock: whatever the address, the worker sends the
    /// database the same statements, and only a job that sends a mail leaves anything behind.
    [Theory]
    [InlineData("register", 0)]
    [InlineData("resend", 0)]
    [InlineData("resend", 60)]
    [InlineData("forgot-password", 0)]
    [InlineData("forgot-password", 60)]
    public async Task EveryAddress_CostsTheSameStatements_AndOnlyTheSentOnesAreKept(string route, int cooldownSeconds)
    {
        var recorder = new RecordingEmailService();
        var statements = new StatementRecorder();
        await using var factory = CreateFactory(recorder).WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.ConfigureDbContext<ApplicationDbContext>(options => options.AddInterceptors(statements));
            services.Configure<RegistrationOptions>(options => options.ResendCooldownSeconds = cooldownSeconds);
            services.Configure<RecoveryOptions>(options => options.ResetCooldownSeconds = cooldownSeconds);
        }));
        var verified = await SeedAsync("same-verified", verified: true);
        var unverified = await SeedAsync("same-unverified", verified: false);
        var deactivated = await SeedAsync("same-deactivated", verified: true, active: false);
        var register = route == "register";
        var forgot = route == "forgot-password";
        (string Case, string Email, int Kept)[] cases =
        [
            ("unknown", NewAddress("same-unknown"), register ? 3 : 0),
            ("verified", verified, forgot ? 1 : 0),
            ("unverified", unverified, register || forgot ? 0 : 1),
            ("deactivated", deactivated, forgot ? 1 : 0),
            // Sent a moment ago, so within the cooldown when there is one.
            ("again", forgot ? verified : unverified, register || cooldownSeconds > 0 ? 0 : 1),
        ];

        var seen = new List<string>();
        foreach (var (name, email, kept) in cases)
        {
            using var scope = factory.Services.CreateScope();
            var identity = scope.ServiceProvider.GetRequiredService<IEmailBlindIndex>().Create(email);
            AccountJob job = register ? new RegisterAccountJob(identity.Email, identity.LookupHash, "hash")
                : forgot ? new SendResetLinkJob(identity.LookupHash)
                : new ResendVerificationJob(identity.LookupHash);
            var before = await CountRowsAsync();
            statements.Seen.Clear();

            await scope.ServiceProvider.GetRequiredService<IAccountJobHandler>().HandleAsync(job, CancellationToken.None);

            // The credential is written before or after the throwaway account, so the order is left out.
            seen.Add(string.Join("\n", statements.Seen.Order()));
            Assert.True(kept == await CountRowsAsync() - before, $"{name}: expected {kept} new rows");
        }

        Assert.Contains("INSERT INTO [Tenants]", seen[0]);
        Assert.Equal(!register, seen[0].Contains("sp_getapplock", StringComparison.Ordinal));
        Assert.Contains("INSERT INTO [Users]", seen[0]);
        Assert.Contains($"INSERT INTO [{(forgot ? "PasswordResetTokens" : "EmailVerificationTokens")}]", seen[0]);
        Assert.All(seen, statementsOfOneCase => Assert.Equal(seen[0], statementsOfOneCase));

        // Every job has queued what it was going to queue; only the delivery is still running.
        var mailed = cases.Where(c => c.Kept > 0).Select(c => c.Email).ToArray();
        for (var deadline = DateTime.UtcNow + Timeout; recorder.Messages.Count < mailed.Length && DateTime.UtcNow < deadline;)
        {
            await Task.Delay(25);
        }

        await Task.Delay(100);
        Assert.Equal(mailed, recorder.Messages.Select(m => m.Recipient));
    }

    [Fact]
    public async Task AFullJobQueue_RefusesEveryAddressAlike_AndKeepsWhatItAccepted()
    {
        var gate = new Gate();
        await using var factory = CreateFactory(new RecordingEmailService(), jobGate: gate, jobCapacity: 1);
        var client = factory.CreateClient();
        var unverified = await SeedAsync("full-unverified", verified: false);
        var running = NewAddress("full-running");
        var waiting = NewAddress("full-waiting");
        var refused = NewAddress("full-refused");

        Assert.Equal(HttpStatusCode.Accepted, (await AnswerAsync(client, "register", running)).Status);
        await gate.Entered.WaitAsync(Timeout);
        Assert.Equal(HttpStatusCode.Accepted, (await AnswerAsync(client, "register", waiting)).Status);

        var answer = await AnswerAsync(client, "register", refused);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, answer.Status);
        Assert.Equal(answer, await AnswerAsync(client, "register", unverified));
        Assert.Equal(answer, await AnswerAsync(client, "resend", unverified));
        Assert.Equal(answer, await AnswerAsync(client, "resend", refused));
        Assert.Equal(answer, await AnswerAsync(client, "forgot-password", unverified));
        Assert.Equal(answer, await AnswerAsync(client, "forgot-password", refused));

        gate.Open();
        await _fixture.WaitForAccountAsync(running);
        await _fixture.WaitForAccountAsync(waiting);
        Assert.False(await AccountExistsAsync(refused));
    }

    [Fact]
    public async Task AFullMailQueue_BacksUpIntoARefusal_AndNoAccountIsLeftWithoutItsMail()
    {
        var recorder = new RecordingEmailService();
        var gate = new Gate();
        await using var factory = CreateFactory(new GatedEmailService(recorder, gate), jobCapacity: 1, mailCapacity: 1);
        var client = factory.CreateClient();
        var sending = NewAddress("mail-sending");
        var queued = NewAddress("mail-queued");
        var held = NewAddress("mail-held");
        var waiting = NewAddress("mail-waiting");

        // One mail is being sent and one fills the mail queue.
        await AnswerAsync(client, "register", sending);
        await gate.Entered.WaitAsync(Timeout);
        await AnswerAsync(client, "register", queued);
        await _fixture.WaitForAccountAsync(queued);

        // The next job waits for room instead of creating an account nobody would hear about, the one
        // after it fills the job queue, and then the caller is told.
        Assert.Equal(HttpStatusCode.Accepted, (await AnswerAsync(client, "register", held)).Status);
        await Task.Delay(300);
        Assert.False(await AccountExistsAsync(held));
        Assert.Equal(HttpStatusCode.Accepted, (await AnswerAsync(client, "register", waiting)).Status);
        Assert.Equal(HttpStatusCode.ServiceUnavailable,
            (await AnswerAsync(client, "register", NewAddress("mail-refused"))).Status);

        gate.Open();
        foreach (var email in new[] { sending, queued, held, waiting })
        {
            Assert.NotNull(await recorder.WaitForAsync(email, Timeout));
        }
    }

    [Fact]
    public async Task AMailTheRelayRefused_IsRecoveredByAResend()
    {
        var recorder = new RecordingEmailService();
        var transport = new FailsOnceEmailService(recorder);
        await using var factory = CreateFactory(transport);
        var client = factory.CreateClient();
        var email = NewAddress("relay-refused");

        await AnswerAsync(client, "register", email);
        await transport.Failed.WaitAsync(Timeout);
        Assert.Empty(recorder.Messages);

        await AnswerAsync(client, "resend", email);
        var mail = await recorder.WaitForAsync(email, Timeout);
        Assert.NotNull(mail);
        var verify = await client.PostAsJsonAsync("/api/auth/verify", new { token = MailQueueTests.ExtractToken(mail!) });
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
    }

    [Fact]
    public async Task ANormalShutdown_FinishesTheRegistrationsItAccepted()
    {
        var gate = new Gate();
        var factory = CreateFactory(new RecordingEmailService(), jobGate: gate);
        var client = factory.CreateClient();
        var emails = Enumerable.Range(1, 3).Select(i => NewAddress($"shutdown-{i}")).ToArray();
        foreach (var email in emails)
        {
            Assert.Equal(HttpStatusCode.Accepted, (await AnswerAsync(client, "register", email)).Status);
        }

        var stopping = factory.DisposeAsync();
        Assert.False(await AccountExistsAsync(emails[0]));
        gate.Open();
        await stopping;

        foreach (var email in emails)
        {
            Assert.True(await AccountExistsAsync(email));
        }
    }

    private WebApplicationFactory<Program> CreateFactory(
        IEmailService transport, Gate? jobGate = null, int jobCapacity = 100, int mailCapacity = 100)
        => _fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton(transport);
            services.AddSingleton(new BoundedMailQueue(mailCapacity, NullLogger<BoundedMailQueue>.Instance));
            services.AddSingleton(new BoundedAccountJobQueue(jobCapacity));
            if (jobGate is not null)
            {
                services.AddScoped<IAccountJobHandler>(provider =>
                    new GatedHandler(ActivatorUtilities.CreateInstance<AccountJobHandler>(provider), jobGate));
            }
        }));

    private static string NewAddress(string label) => $"{label}-{Guid.NewGuid():N}@example.invalid";

    private async Task<string> SeedAsync(string label, bool verified, bool active = true)
    {
        var email = NewAddress(label);
        await _fixture.SeedAccountAsync(email, Password, verified, active);
        return email;
    }

    /// Status and message, without the traceId a problem response carries.
    private static async Task<(HttpStatusCode Status, string? Text)> AnswerAsync(HttpClient client, string route, string email)
    {
        object body = route == "register" ? new { email, password = Password } : new { email };
        var response = await client.PostAsJsonAsync($"/api/auth/{route}", body);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();

        return (response.StatusCode, json.GetProperty(response.IsSuccessStatusCode ? "message" : "detail").GetString());
    }

    private async Task<bool> AccountExistsAsync(string email)
    {
        using var scope = _fixture.Factory.Services.CreateScope();
        var digest = scope.ServiceProvider.GetRequiredService<IEmailBlindIndex>().ForLookup(email);

        return await scope.ServiceProvider.GetRequiredService<IUserRepository>().GetByLookupHashAsync(digest) is not null;
    }

    private async Task<int> CountRowsAsync()
    {
        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT (SELECT COUNT(*) FROM Tenants) + (SELECT COUNT(*) FROM Users) + (SELECT COUNT(*) FROM EmailVerificationTokens)"
            + " + (SELECT COUNT(*) FROM PasswordResetTokens)";

        return (int)(await command.ExecuteScalarAsync())!;
    }

    private sealed class StatementRecorder : DbCommandInterceptor
    {
        public List<string> Seen { get; } = [];

        // EF Core runs its queries and its inserts as readers here, and the account lock as a
        // non-query; the test asserts that both kinds are in the list.
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Seen.Add(command.CommandText);

            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Seen.Add(command.CommandText);

            return ValueTask.FromResult(result);
        }
    }

    private sealed class Gate
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public void Open() => _open.TrySetResult();

        public Task PassAsync(CancellationToken cancellationToken)
        {
            _entered.TrySetResult();
            return _open.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class GatedHandler(IAccountJobHandler inner, Gate gate) : IAccountJobHandler
    {
        public async Task HandleAsync(AccountJob job, CancellationToken cancellationToken)
        {
            await gate.PassAsync(cancellationToken);
            await inner.HandleAsync(job, cancellationToken);
        }
    }

    private sealed class GatedEmailService(IEmailService inner, Gate gate) : IEmailService
    {
        public async Task SendAsync(string recipient, string subject, string body, CancellationToken cancellationToken = default)
        {
            await gate.PassAsync(cancellationToken);
            await inner.SendAsync(recipient, subject, body, cancellationToken);
        }
    }

    private sealed class FailsOnceEmailService(IEmailService inner) : IEmailService
    {
        private readonly TaskCompletionSource _failed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Failed => _failed.Task;

        public Task SendAsync(string recipient, string subject, string body, CancellationToken cancellationToken = default)
            => _failed.TrySetResult()
                ? throw new InvalidOperationException("relay down")
                : inner.SendAsync(recipient, subject, body, cancellationToken);
    }
}
