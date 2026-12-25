using System.Threading.Channels;
using CVManagement.Abstractions;
using Microsoft.Extensions.Logging;

namespace CVManagement.Services;

/// Bounded in-process mail queue backed by a channel. Its writer waits for room first; an Enqueue
/// that finds the buffer full anyway drops the message and writes one warning, which carries no
/// recipient, subject, body, link or token. Queued messages are not durable: a restart loses whatever is still in the buffer.
internal sealed class BoundedMailQueue : IOutboundMailQueue
{
    private readonly Channel<OutboundMail> _channel;
    private readonly ILogger<BoundedMailQueue> _logger;

    public BoundedMailQueue(int capacity, ILogger<BoundedMailQueue> logger)
    {
        // Wait full-mode plus TryWrite is what makes enqueue non-blocking AND lets the queue
        // notice the drop: DropWrite would swallow silently and return true.
        _channel = Channel.CreateBounded<OutboundMail>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });
        _logger = logger;
    }

    public bool Enqueue(OutboundMail message)
    {
        if (_channel.Writer.TryWrite(message))
        {
            return true;
        }

        _logger.LogWarning("Outbound mail queue is full; one message was dropped. The queue carries no content in this line.");
        return false;
    }

    public async Task WaitForSpaceAsync(CancellationToken cancellationToken)
        => await _channel.Writer.WaitToWriteAsync(cancellationToken);

    // Reader side, used by the delivery worker only.
    internal ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken)
        => _channel.Reader.WaitToReadAsync(cancellationToken);

    internal bool TryRead(out OutboundMail? message) => _channel.Reader.TryRead(out message);
}
