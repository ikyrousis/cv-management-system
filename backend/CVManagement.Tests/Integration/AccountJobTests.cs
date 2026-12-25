using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CVManagement.Abstractions;
using CVManagement.Services;
using CVManagement.Tests.Doubles;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CVManagement.Tests.Integration;

/// Registration and resend with the background half held still, backed up or cut short: what the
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

        gate.Open();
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

    private async Task<string> SeedAsync(string label, bool verified)
    {
        var email = NewAddress(label);
        await _fixture.SeedAccountAsync(email, Password, verified);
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
