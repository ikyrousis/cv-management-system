namespace CVManagement.Abstractions;

/// Delivering one message. Deliberately the only operation: no provider type, no template model
/// and no delivery guarantees cross this interface, so the SMTP provider can change without
/// touching any caller. The account email work (verification, reset) is the intended consumer.
public interface IEmailService
{
    Task SendAsync(string recipient, string subject, string body, CancellationToken cancellationToken = default);
}
