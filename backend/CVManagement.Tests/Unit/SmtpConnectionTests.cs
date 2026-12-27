using System.Net;
using System.Net.Sockets;
using CVManagement.Abstractions;
using CVManagement.Services;
using CVManagement.Tests.Doubles;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CVManagement.Tests.Unit;

/// The relay connection between and during messages: one connection for all of them, replaced when
/// the relay ends it, and closed at shutdown. Plaintext over loopback, for the reason given in
/// LoopbackSmtpServer, so the TLS handshake that the reuse saves is not executed here.
public sealed class SmtpConnectionTests : IAsyncLifetime
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly LoopbackSmtpServer _relay = new(authenticate: true);
    private readonly CollectingLogger _logger = new();
    private SmtpEmailService _service = null!;

    public Task InitializeAsync()
    {
        _service = CreateService(_relay.Port);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _service.CloseAsync();
        await _relay.DisposeAsync();
    }

    [Fact]
    public async Task EveryMessage_UsesTheOneConnectionOpenedBeforeIt()
    {
        await _service.KeepReadyAsync();
        await SendAsync("first");
        await _service.KeepReadyAsync();
        await SendAsync("second");
        await _service.CloseAsync();

        var said = Assert.Single(_relay.Connections);
        Assert.Equal(1, Count(said, "AUTH "));
        Assert.Equal(1, Count(said, "NOOP"));
        Assert.Equal(2, Count(said, "MAIL FROM:"));
        Assert.EndsWith("QUIT", said.TrimEnd());
    }

    /// A relay may say goodbye before it closes an idle connection, or just be gone.
    [Theory]
    [InlineData(null)]
    [InlineData("421 4.4.2 idle timeout")]
    public async Task AConnectionTheRelayClosedWhileIdle_IsReplacedBeforeTheNextMessage(string? farewell)
    {
        await _service.KeepReadyAsync();
        await _relay.CloseConnectionsAsync(farewell);

        await _service.KeepReadyAsync();
        var connectionsBeforeTheMessage = _relay.Connections.Length;
        await SendAsync("after the drop");

        Assert.Equal(2, connectionsBeforeTheMessage);
        Assert.Equal(2, _relay.Connections.Length);
        Assert.Equal(1, Count(_relay.Connections[1], "AUTH "));
        Assert.Contains("after the drop", _relay.Connections[1]);
        Assert.Empty(_logger.Warnings);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("421 4.4.2 idle timeout")]
    public async Task AMessageThatFindsTheConnectionClosed_GoesOutOnANewOne(string? farewell)
    {
        await _service.KeepReadyAsync();
        await _relay.CloseConnectionsAsync(farewell);

        await SendAsync("late");

        Assert.Equal(2, _relay.Connections.Length);
        Assert.Contains("late", _relay.Connections[1]);
        Assert.Empty(_logger.Warnings);
    }

    /// Whatever the step, the message starts again on a new connection. At the final "." the relay
    /// may already have taken it: then it arrives twice, which beats not at all.
    [Theory]
    [InlineData("MAIL", LoopbackSmtpServer.HangUp)]
    [InlineData("RCPT", LoopbackSmtpServer.HangUp)]
    [InlineData("DATA", LoopbackSmtpServer.HangUp)]
    [InlineData(".", LoopbackSmtpServer.HangUp)]
    [InlineData("MAIL", "421 too many messages in this session")]
    [InlineData("MAIL", "451 timeout waiting for data")]
    [InlineData("RCPT", "451 try again")]
    public async Task ASendThatFailsPartway_IsRepeatedInFullOnANewConnection(string step, string failure)
    {
        await _service.KeepReadyAsync();
        await SendAsync("earlier");
        _relay.Reply = (connection, line) => Task.FromResult(
            connection == 0 && line.StartsWith(step, StringComparison.Ordinal) ? failure : null);

        await SendAsync("interrupted");
        await SendAsync("next");

        Assert.Equal(2, _relay.Connections.Length);
        Assert.Equal(2, Count(_relay.Connections[1], "MAIL FROM:"));
        Assert.Contains("interrupted", _relay.Connections[1]);
        Assert.Contains("next", _relay.Connections[1]);
        Assert.Empty(_logger.Warnings);
    }

    [Fact]
    public async Task ASendThatFailsOnTheNewConnectionToo_IsGivenUpWithOneWarning()
    {
        await _service.KeepReadyAsync();
        _relay.Reply = (_, line) => Task.FromResult(line == "." ? LoopbackSmtpServer.HangUp : null);

        await Assert.ThrowsAnyAsync<Exception>(() => SendAsync("doomed"));

        Assert.Equal(2, _relay.Connections.Length);
        var warning = Assert.Single(_logger.Warnings);
        Assert.StartsWith("SMTP delivery failed (", warning);
        Assert.DoesNotContain("doomed", warning);
        Assert.DoesNotContain("@", warning);

        // The next message starts with a connection of its own.
        _relay.Reply = (_, _) => Task.FromResult<string?>(null);
        await SendAsync("recovered");
        Assert.Contains("recovered", _relay.Connections[2]);
    }

    [Fact]
    public async Task ARefusedRecipient_DoesNotCostTheConnection()
    {
        await _service.KeepReadyAsync();
        _relay.Reply = (_, line) => Task.FromResult(line.StartsWith("RCPT TO:<nobody@", StringComparison.Ordinal) ? "550 no such user" : null);

        await Assert.ThrowsAnyAsync<Exception>(() => _service.SendAsync("nobody@example.invalid", "s", "refused", CancellationToken.None));
        await SendAsync("next");

        Assert.Contains("next", Assert.Single(_relay.Connections));
        Assert.Single(_logger.Warnings);
    }

    [Fact]
    public async Task ARelayThatStaysDown_CostsOneWarningUntilItIsBack()
    {
        var port = FreePort();
        var service = CreateService(port);

        await service.KeepReadyAsync();
        await service.KeepReadyAsync();

        var warning = Assert.Single(_logger.Warnings);
        Assert.StartsWith("SMTP connection failed (", warning);
        Assert.DoesNotContain("127.0.0.1", warning);
    }

    [Fact]
    public async Task TheWorker_ConnectsAtOnce_AndReplacesALostConnectionWithoutAMail()
    {
        using var worker = new MailDeliveryWorker(NewQueue(), _service) { KeepReadyInterval = TimeSpan.FromMilliseconds(50) };
        await worker.StartAsync(CancellationToken.None);

        await WaitUntilAsync(() => _relay.Connections is [var first] && Count(first, "NOOP") >= 2);
        await _relay.CloseConnectionsAsync();
        await WaitUntilAsync(() => _relay.Connections is [_, var second] && Count(second, "NOOP") >= 1);

        await worker.StopAsync(CancellationToken.None);

        Assert.EndsWith("QUIT", _relay.Connections[1].TrimEnd());
        Assert.All(_relay.Connections, said => Assert.DoesNotContain("MAIL FROM:", said));
    }

    /// The relay hangs in the middle of the first message, so the second is provably still queued.
    /// The stop must not wait for the relay, must not send the second, and must leave no connection.
    [Fact]
    public async Task ShutdownWithMailStillQueued_AbandonsBoth_AndLeavesNoConnection()
    {
        var hanging = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _relay.Reply = (_, line) =>
        {
            if (!line.StartsWith("DATA", StringComparison.Ordinal))
            {
                return Task.FromResult<string?>(null);
            }

            hanging.TrySetResult();
            return new TaskCompletionSource<string?>().Task;
        };
        var queue = NewQueue();
        using var worker = new MailDeliveryWorker(queue, _service);
        await worker.StartAsync(CancellationToken.None);
        queue.Enqueue(new OutboundMail("inflight@example.invalid", "s", "in flight"));
        await hanging.Task.WaitAsync(Patience);
        queue.Enqueue(new OutboundMail("queued@example.invalid", "s", "queued"));

        await worker.StopAsync(CancellationToken.None).WaitAsync(Patience);

        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
        var said = Assert.Single(_relay.Connections);
        Assert.DoesNotContain("in flight", said);
        Assert.DoesNotContain("queued@", said);
        // Still queued, and nobody is left to send it.
        Assert.True(queue.TryRead(out var lost));
        Assert.Equal("queued@example.invalid", lost!.Recipient);
        Assert.DoesNotContain(_logger.Warnings, w => w.Contains("example.invalid", StringComparison.Ordinal));
    }

    private Task SendAsync(string body)
        => _service.SendAsync("someone@example.invalid", "Verify", body, CancellationToken.None).WaitAsync(Patience);

    private SmtpEmailService CreateService(int port) => new(new EmailOptions
    {
        Host = "127.0.0.1",
        Port = port,
        FromAddress = "sender@example.invalid",
        Username = "relay-user",
        Password = "relay-secret",
        RequireTls = false,
    }, _logger);

    private static BoundedMailQueue NewQueue() => new(4, NullLogger<BoundedMailQueue>.Instance);

    private static int Count(string text, string part) => text.Split(part).Length - 1;

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var deadline = DateTime.UtcNow + Patience; !condition(); await Task.Delay(10))
        {
            Assert.True(DateTime.UtcNow < deadline, "condition not reached in time");
        }
    }

    private sealed class CollectingLogger : ILogger<SmtpEmailService>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Warnings)
            {
                Warnings.Add(formatter(state, exception) + exception?.Message);
            }
        }
    }
}
