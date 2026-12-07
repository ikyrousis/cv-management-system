using System.Threading.Channels;
using CVManagement.Abstractions;
using Microsoft.Extensions.Logging;

namespace CVManagement.Services;

/// Bounded in-process mail queue backed by a channel. Enqueue is non-blocking: when the buffer
/// is full the message is dropped and one warning is written. The warning carries no recipient,
/// subject, body, link or token, because the response stays unchanged either way and resend is
/// the retry. Queued messages are not durable: a restart loses whatever is still in the buffer.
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

    // Reader side, used by the delivery worker only.
    internal ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken)
        => _channel.Reader.WaitToReadAsync(cancellationToken);

    internal bool TryRead(out OutboundMail? message) => _channel.Reader.TryRead(out message);
}
