using System.Net;
using System.Net.Sockets;
using CVManagement.Services;
using CVManagement.Tests.Doubles;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CVManagement.Tests.Unit;

/// Executes the real send path of SmtpEmailService against a test-owned SMTP listener bound to
/// the loopback interface only: no container, no DNS, no external host and no Mailpit. The
/// listener speaks just enough RFC 5321 for one submission. What remains authored, not executed:
/// a successful STARTTLS upgrade followed by a send, and the client-side rejection of an
/// untrusted upgrade certificate, because a TLS server on this platform needs a key persisted
/// outside the process, which these tests refuse to do; both paths first execute against a real
/// provider.
public sealed class SmtpSendLoopbackTests
{
    [Fact]
    public async Task SendAsync_DeliversRecipientSubjectAndBodyToTheConfiguredServer()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new LoopbackSmtpServer();

        var options = new EmailOptions
        {
            Host = "127.0.0.1",
            Port = server.Port,
            FromAddress = "sender@example.invalid",
            RequireTls = false,
        };

        var service = new SmtpEmailService(options, new CollectingLogger());
        await service.SendAsync("someone@example.invalid", "Verify your address", "Token: abc123", timeout.Token);

        await service.CloseAsync();
        var text = Assert.Single(server.Connections);
        Assert.Contains("MAIL FROM:<sender@example.invalid>", text);
        Assert.Contains("RCPT TO:<someone@example.invalid>", text);
        Assert.Contains("Subject: Verify your address", text);
        Assert.Contains("Content-Type: text/plain", text);
        Assert.Contains("Token: abc123", text);
    }

    [Fact]
    public async Task SendAsync_OnDeliveryFailure_LogsOneWarningWithTheExceptionTypeOnly()
    {
        // A refused connection is the cheapest delivery failure on loopback: no listener at all.
        int deadPort;
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        deadPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var logger = new CollectingLogger();
        var service = new SmtpEmailService(new EmailOptions
        {
            Host = "127.0.0.1",
            Port = deadPort,
            FromAddress = "sender@example.invalid",
            RequireTls = false,
        }, logger);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            service.SendAsync("someone@example.invalid", "Verify", "Token: leaked-abc", CancellationToken.None));

        var warning = Assert.Single(logger.Warnings);
        // The warning carries the exception type only: never the recipient, subject, body,
        // link, token, host or the exception message.
        Assert.Contains("Exception", warning);
        Assert.DoesNotContain("@", warning);
        Assert.DoesNotContain("leaked-abc", warning);
        Assert.DoesNotContain("Verify", warning);
        Assert.DoesNotContain("127.0.0.1", warning);
    }

    [Fact]
    public async Task SendAsync_OnTlsRequiringMode_FailsBeforeSubmissionAgainstAStarttlslessServer()
    {
        // RequireTls maps to MailKit's StartTls mode: a server that never offers STARTTLS is
        // refused with no data submitted in the clear, which is the exact contract.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new LoopbackSmtpServer();

        var service = new SmtpEmailService(new EmailOptions
        {
            Host = "127.0.0.1",
            Port = server.Port,
            FromAddress = "sender@example.invalid",
            RequireTls = true,
        }, new CollectingLogger());

        // The exception type was established by execution, not assumed.
        var failure = await Assert.ThrowsAsync<NotSupportedException>(() =>
            service.SendAsync("someone@example.invalid", "s", "b", timeout.Token));
        Assert.Contains("STARTTLS", failure.Message, StringComparison.OrdinalIgnoreCase);

        await service.CloseAsync();
        var text = Assert.Single(server.Connections);
        Assert.DoesNotContain("MAIL FROM", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SendAsync_AuthenticatesBeforeSubmittingWhenCredentialsAreConfigured()
    {
        // The login path executes over a plaintext loopback connection using CRAM-MD5, so the
        // transcript proves AUTH precedes MAIL FROM. RequireTls is false here deliberately:
        // pairing credentials with TLS is a startup guard, tested in StartupGuardTests, and the
        // send path itself must not be the place that policy is discovered. The transcript
        // carries the base64 CRAM response, so this test never asserts on, prints or logs the
        // credential values; it only checks command order.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new LoopbackSmtpServer(authenticate: true);

        var service = new SmtpEmailService(new EmailOptions
        {
            Host = "127.0.0.1",
            Port = server.Port,
            FromAddress = "sender@example.invalid",
            Username = "relay-user",
            Password = "relay-secret",
            RequireTls = false,
        }, new CollectingLogger());

        await service.SendAsync("someone@example.invalid", "subject", "body", timeout.Token);

        await service.CloseAsync();
        var text = Assert.Single(server.Connections);
        var authAt = text.IndexOf("AUTH ", StringComparison.OrdinalIgnoreCase);
        var mailAt = text.IndexOf("MAIL FROM", StringComparison.OrdinalIgnoreCase);
        Assert.True(authAt >= 0, "no AUTH command arrived");
        Assert.True(mailAt >= 0, "no MAIL FROM command arrived");
        Assert.True(authAt < mailAt, "AUTH must precede MAIL FROM");
    }

    /// Test sink that stores rendered warnings for inspection.
    private sealed class CollectingLogger : ILogger<SmtpEmailService>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            where TState : notnull
        {
            if (logLevel == LogLevel.Warning)
            {
                // The exception argument is folded in deliberately: if the production code ever
                // passes it, its message shows up here and the content assertions below fail.
                Warnings.Add(formatter(state, exception) + " " + exception?.Message);
            }
        }
    }
}
