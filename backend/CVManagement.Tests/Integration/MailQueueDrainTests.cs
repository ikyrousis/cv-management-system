using System.Net;
using System.Net.Http.Json;
using CVManagement.Abstractions;
using CVManagement.Tests.Doubles;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CVManagement.Tests.Integration;

/// The point of the queue, executed: while the transport holds a mail back, the request still answers,
/// and the mail goes out once the transport lets it. A slow or dead relay cannot slow down, or
/// distinguish, registration and resend responses.
[Collection(SqlApiCollection.Name)]
public sealed class MailQueueDrainTests
{
    /// Only ends a test that would otherwise hang; nothing is measured against it.
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    private readonly SqlApiFixture _fixture;

    public MailQueueDrainTests(SqlApiFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task RegistrationOfANewAddress_AnswersWhileItsMailIsHeld_AndTheMailStillArrives()
    {
        var gate = new Gate();
        var recorder = new RecordingEmailService();
        await using var factory = CreateFactory(recorder, gate);
        var client = factory.CreateClient();
        var email = $"held-register-{Guid.NewGuid():N}@example.invalid";

        var response = await client.PostAsJsonAsync("/api/auth/register", new { email, password = "held-register-password" }).WaitAsync(Timeout);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await gate.Entered.WaitAsync(Timeout);
        Assert.Empty(recorder.Messages);

        gate.Open();
        var mail = await recorder.WaitForAsync(email, Timeout);
        Assert.NotNull(mail);
        Assert.Contains("verify-email", mail!.Body);
    }

    [Fact]
    public async Task Resend_AnswersWhileAnEarlierMailIsHeld_AndTheNewCredentialArrives()
    {
        var gate = new Gate();
        var recorder = new RecordingEmailService();
        await using var factory = CreateFactory(recorder, gate);
        var client = factory.CreateClient();
        var email = $"held-resend-{Guid.NewGuid():N}@example.invalid";
        await client.PostAsJsonAsync("/api/auth/register", new { email, password = "held-resend-password" }).WaitAsync(Timeout);
        await gate.Entered.WaitAsync(Timeout);

        var response = await client.PostAsJsonAsync("/api/auth/resend", new { email }).WaitAsync(Timeout);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Empty(recorder.Messages);

        gate.Open();
        var mails = await AwaitTwoMessagesAsync(recorder, email);
        Assert.NotEqual(MailQueueTests.ExtractToken(mails[0]), MailQueueTests.ExtractToken(mails[1]));
    }

    private WebApplicationFactory<Program> CreateFactory(RecordingEmailService recorder, Gate gate)
        => _fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<IEmailService>(new GatedEmailService(recorder, gate))));

    private static async Task<IReadOnlyList<RecordingEmailService.Sent>> AwaitTwoMessagesAsync(
        RecordingEmailService recorder, string recipient)
    {
        var deadline = DateTime.UtcNow + Timeout;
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
