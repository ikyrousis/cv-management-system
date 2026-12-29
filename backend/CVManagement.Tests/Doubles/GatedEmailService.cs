using CVManagement.Abstractions;

namespace CVManagement.Tests.Doubles;

/// Holds whoever passes it until the test opens it, and says when the first one arrived.
internal sealed class Gate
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

/// A transport that keeps every mail back until the gate opens.
internal sealed class GatedEmailService(IEmailService inner, Gate gate) : IEmailService
{
    public async Task SendAsync(string recipient, string subject, string body, CancellationToken cancellationToken = default)
    {
        await gate.PassAsync(cancellationToken);
        await inner.SendAsync(recipient, subject, body, cancellationToken);
    }
}
