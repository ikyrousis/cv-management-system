using System.Text;
using CVManagement.Abstractions;
using CVManagement.Services;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CVManagement.Tests.Unit;

/// The queue and the delivery worker, executed in-process: bounded drop behavior, survival of
/// failed sends, and the documented shutdown loss.
public sealed class MailQueueWorkerTests
{
    [Fact]
    public async Task Enqueue_OnFullQueue_ReturnsFalseAndLogsOneWarningWithoutContent()
    {
        var logger = new CollectingLogger<BoundedMailQueue>();
        var queue = new BoundedMailQueue(1, logger);
        var secret = "someone@example.invalid";

        Assert.True(queue.Enqueue(new OutboundMail(secret, "Verify", "body with token-abc")));
        Assert.False(queue.Enqueue(new OutboundMail(secret, "Verify", "body with token-xyz")));

        var warning = Assert.Single(logger.Warnings);
        Assert.Contains("full", warning, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secret, warning);
        Assert.DoesNotContain("token", warning, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("body", warning, StringComparison.OrdinalIgnoreCase);

        // The accepted message is still deliverable after a drop.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.True(await queue.WaitToReadAsync(cts.Token));
        Assert.True(queue.TryRead(out var drained));
        Assert.Equal(secret, drained!.Recipient);
    }

    [Fact]
    public async Task Worker_KeepsDraining_AfterAFailedSend()
    {
        var flaky = new FlakyEmailService(failFirst: true);
        var queue = new BoundedMailQueue(4, new CollectingLogger<BoundedMailQueue>());
        using var worker = new MailDeliveryWorker(queue, flaky);
        using var cts = new CancellationTokenSource();
        await worker.StartAsync(cts.Token);

        Assert.True(queue.Enqueue(new OutboundMail("first@example.invalid", "s1", "b1")));
        Assert.True(queue.Enqueue(new OutboundMail("second@example.invalid", "s2", "b2")));

        // The second message must be delivered even though the first send threw. All reads of
        // the shared list take the same lock the writer uses.
        await WaitUntilAsync(() => { lock (flaky.Delivered) { return flaky.Delivered.Count >= 1; } }, TimeSpan.FromSeconds(5));
        lock (flaky.Delivered)
        {
            Assert.Contains("second@example.invalid", flaky.Delivered);
        }

        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Worker_LosesQueuedMessagesOnShutdown()
    {
        // Documented behavior: the queue is not durable. A message still buffered when the host
        // stops is lost; resend is the retry. The gate parks the first send, so the second
        // message is provably still in the buffer when StopAsync cancels it.
        var gate = new SemaphoreSlim(0);
        var blocking = new GatedEmailService(gate);
        var queue = new BoundedMailQueue(4, new CollectingLogger<BoundedMailQueue>());
        using var worker = new MailDeliveryWorker(queue, blocking);
        await worker.StartAsync(CancellationToken.None);

        queue.Enqueue(new OutboundMail("inflight@example.invalid", "s", "b"));
        await WaitUntilAsync(() => blocking.Attempts == 1, TimeSpan.FromSeconds(5));
        queue.Enqueue(new OutboundMail("queued@example.invalid", "s", "b"));

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await worker.StopAsync(stop.Token); // cancels the parked send and the loop

        // The in-flight message was attempted but not delivered; the buffered one was never
        // even handed to the transport. Shutdown loses whatever the queue still holds.
        Assert.Contains("inflight@example.invalid", blocking.Attempted);
        Assert.DoesNotContain("queued@example.invalid", blocking.Attempted);
        Assert.Empty(blocking.Delivered);
        gate.Dispose();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("condition not reached in time");
            }

            await Task.Delay(20);
        }
    }

    private sealed class GatedEmailService(SemaphoreSlim gate) : IEmailService
    {
        public List<string> Delivered { get; } = [];
        public int Attempts;

        public List<string> Attempted { get; } = [];

        public async Task SendAsync(string recipient, string subject, string body, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Attempts);
            lock (Attempted)
            {
                Attempted.Add(recipient);
            }

            await gate.WaitAsync(cancellationToken);
            lock (Delivered)
            {
                Delivered.Add(recipient);
            }
        }
    }

    private sealed class FlakyEmailService(bool failFirst) : IEmailService
    {
        private bool _failed;
        public List<string> Delivered { get; } = [];

        public Task SendAsync(string recipient, string subject, string body, CancellationToken cancellationToken = default)
        {
            if (failFirst && !_failed)
            {
                _failed = true;
                throw new InvalidOperationException("relay down");
            }

            lock (Delivered)
            {
                Delivered.Add(recipient);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class CollectingLogger<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception) + " " + exception?.Message);
            }
        }
    }
}
