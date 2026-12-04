using CVManagement.Abstractions;
using MailKit.Net.Smtp;
using MailKit.Security;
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

    public SmtpEmailService(EmailOptions options) => _options = options;

    public async Task SendAsync(string recipient, string subject, string body, CancellationToken cancellationToken = default)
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
