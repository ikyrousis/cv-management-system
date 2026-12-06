using CVManagement.Abstractions;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace CVManagement.Services;

/// The production IEmailService: SMTP submission through MailKit, built entirely from
/// configuration. What it supports: STARTTLS upgrade (required by default; a server that does not
/// offer it fails the send) and SMTP login when credentials are configured. What it does not:
/// implicit TLS from the first byte (port 465 style), and certificate validation is never
/// disabled - MailKit's default checks always run. Delivery failure surfaces as the exception,
/// and nothing on this path logs message contents, addresses or credentials.
internal sealed class SmtpEmailService : IEmailService
{
    private readonly EmailOptions _options;
    private readonly ILogger<SmtpEmailService> _logger;

    public SmtpEmailService(EmailOptions options, ILogger<SmtpEmailService> logger)
    {
        _options = options;
        _logger = logger;
    }

    public async Task SendAsync(string recipient, string subject, string body, CancellationToken cancellationToken = default)
    {
        try
        {
            await DeliverAsync(recipient, subject, body, cancellationToken);
        }
        catch (Exception ex)
        {
            // One warning so a broken relay is visible in `docker logs`. It carries the
            // exception TYPE only: the message, recipient, subject, body and link never
            // reach a sink, and the exception object is deliberately not passed to the logger.
            _logger.LogWarning("SMTP delivery failed ({ExceptionType})", ex.GetType().Name);
            throw;
        }
    }

    private async Task DeliverAsync(string recipient, string subject, string body, CancellationToken cancellationToken)
    {
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(_options.FromAddress));
        message.To.Add(MailboxAddress.Parse(recipient));
        message.Subject = subject;
        message.Body = new TextPart("plain") { Text = body };

        using var client = new SmtpClient();

        // RequireTls maps to StartTls, which fails the connection when the server never offers
        // STARTTLS; the unencrypted mode exists solely for the loopback development mailbox.
        var security = _options.RequireTls ? SecureSocketOptions.StartTls : SecureSocketOptions.None;

        await client.ConnectAsync(_options.Host, _options.Port, security, cancellationToken);

        try
        {
            // Authentication is a configuration pair enforced at startup; absent a username the
            // server is used unauthenticated.
            if (!string.IsNullOrWhiteSpace(_options.Username))
            {
                await client.AuthenticateAsync(_options.Username, _options.Password, cancellationToken);
            }

            await client.SendAsync(MimeKit.FormatOptions.Default, new SmtpSendRequest(message), cancellationToken);
        }
        finally
        {
            await client.DisconnectAsync(true, cancellationToken);
        }
    }
}
