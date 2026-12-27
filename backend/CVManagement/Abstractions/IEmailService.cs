namespace CVManagement.Abstractions;

/// Delivering one message at a time. No provider type, no template model and no delivery guarantees
/// cross this interface, so the SMTP provider can change without touching any caller. The mail
/// delivery worker is the only caller: a transport may keep one connection open between messages,
/// so calls must not overlap.
public interface IEmailService
{
    Task SendAsync(string recipient, string subject, string body, CancellationToken cancellationToken = default);

    /// Opens the connection, or keeps an open one from going idle, so that the next message finds it
    /// ready. Never fails for a dead relay: the next call tries again. A transport without a
    /// connection has nothing to do here, nor in CloseAsync.
    Task KeepReadyAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// Ends the connection. Never fails.
    Task CloseAsync() => Task.CompletedTask;
}
