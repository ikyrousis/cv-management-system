namespace CVManagement.Abstractions;

/// One message waiting for delivery. Three strings only: no provider type, no template model,
/// nothing that would let the transport choice leak past IEmailService.
public sealed record OutboundMail(string Recipient, string Subject, string Body);

/// The in-process outbound mail queue: enqueue never blocks and never throws, so no request
/// path ever waits on an SMTP exchange. Delivery is the worker's job, not the caller's.
public interface IOutboundMailQueue
{
    /// True when the message was accepted. False means the queue was full and the message was
    /// dropped; callers must not change their response based on the answer, because the
    /// response may not reveal anything about the recipient's state.
    bool Enqueue(OutboundMail message);

    /// Completes once the queue has room. For the background worker only: no request may wait here.
    Task WaitForSpaceAsync(CancellationToken cancellationToken);
}
