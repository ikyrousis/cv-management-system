using System.Threading.Channels;
using CVManagement.Abstractions;

namespace CVManagement.Services;

/// Bounded in-process job queue. Not durable: a crash loses whatever is waiting.
internal sealed class BoundedAccountJobQueue : IAccountJobQueue
{
    private readonly Channel<AccountJob> _channel;

    public BoundedAccountJobQueue(int capacity)
        => _channel = Channel.CreateBounded<AccountJob>(new BoundedChannelOptions(capacity)
        {
            // Wait mode plus TryWrite reports a full queue; the drop modes would hide it.
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });

    public bool TryEnqueue(AccountJob job) => _channel.Writer.TryWrite(job);

    // Reader side, used by the worker only.
    internal ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken)
        => _channel.Reader.WaitToReadAsync(cancellationToken);

    internal bool TryRead(out AccountJob? job) => _channel.Reader.TryRead(out job);

    internal void Close() => _channel.Writer.TryComplete();
}
