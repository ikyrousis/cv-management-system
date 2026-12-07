using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using CVManagement.Abstractions;
using CVManagement.Tests.Doubles;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CVManagement.Tests.Integration;

/// The point of the queue, executed: with a transport that takes seconds, the request still
/// answers immediately and the mail arrives afterwards. A slow or dead relay cannot slow down,
/// or distinguish, registration and resend responses.
[Collection(SqlApiCollection.Name)]
public sealed class MailQueueDrainTests
{
    private static readonly TimeSpan SendDelay = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(2);

    private readonly SqlApiFixture _fixture;

    public MailQueueDrainTests(SqlApiFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task RegistrationOfANewAddress_AnswersInsideTheSendDelay_AndTheMailStillArrives()
    {
        var (factory, recorder) = CreateFactory();
        var client = factory.CreateClient();
        var email = $"slow-register-{Guid.NewGuid():N}@example.invalid";

        var stopwatch = Stopwatch.StartNew();
        var response = await client.PostAsJsonAsync("/api/auth/register", new { email, password = "slow-register-password" });
        stopwatch.Stop();

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.True(stopwatch.Elapsed < RequestBudget,
            $"registration waited {stopwatch.Elapsed.TotalSeconds:N1}s on the 4s transport");

        var mail = await recorder.WaitForAsync(email, TimeSpan.FromSeconds(20));
        Assert.NotNull(mail);
        Assert.Contains("verify-email", mail!.Body);
    }

    [Fact]
    public async Task Resend_AnswersInsideTheSendDelay_AndTheNewCredentialArrives()
    {
        var (factory, recorder) = CreateFactory();
        var client = factory.CreateClient();
        var email = $"slow-resend-{Guid.NewGuid():N}@example.invalid";

        // The registration send parks the worker for ~4s; resend during that window must still
        // answer at once, and its message must arrive after the first.
        await client.PostAsJsonAsync("/api/auth/register", new { email, password = "slow-resend-password" });

        var stopwatch = Stopwatch.StartNew();
        var response = await client.PostAsJsonAsync("/api/auth/resend", new { email });
        stopwatch.Stop();

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.True(stopwatch.Elapsed < RequestBudget,
            $"resend waited {stopwatch.Elapsed.TotalSeconds:N1}s on the 4s transport");

        var mails = await AwaitTwoMessagesAsync(recorder, email);
        Assert.NotEqual(MailQueueTests.ExtractToken(mails[0]), MailQueueTests.ExtractToken(mails[1]));
    }

    private (WebApplicationFactory<Program> Factory, RecordingEmailService Recorder) CreateFactory()
    {
        var recorder = new RecordingEmailService();
        var factory = _fixture.Factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IEmailService>(new DelayedForwardEmailService(recorder, SendDelay));
            }));
        factory.CreateClient();
        return (factory, recorder);
    }

    private static async Task<IReadOnlyList<RecordingEmailService.Sent>> AwaitTwoMessagesAsync(
        RecordingEmailService recorder, string recipient)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(25);
        while (DateTime.UtcNow < deadline)
        {
            var forRecipient = recorder.Messages.Where(m => m.Recipient.Equals(recipient, StringComparison.Ordinal)).ToList();
            if (forRecipient.Count >= 2)
            {
                return forRecipient;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25));
        }

        throw new TimeoutException($"two messages never arrived for {recipient}");
    }

    /// Transport that takes a fixed delay before recording, standing in for a slow SMTP relay.
    private sealed class DelayedForwardEmailService(RecordingEmailService inner, TimeSpan delay) : IEmailService
    {
        public async Task SendAsync(string recipient, string subject, string body, CancellationToken cancellationToken = default)
        {
            await Task.Delay(delay, cancellationToken);
            await inner.SendAsync(recipient, subject, body, cancellationToken);
        }
    }
}

/// Shared helpers for queue tests.
internal static class MailQueueTests
{
    internal static string ExtractToken(RecordingEmailService.Sent sent)
    {
        var marker = "token=";
        var start = sent.Body.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        var end = sent.Body.IndexOfAny(['\n', '\r', ' '], start);
        return Uri.UnescapeDataString(end < 0 ? sent.Body[start..] : sent.Body[start..end]).Trim();
    }
}
