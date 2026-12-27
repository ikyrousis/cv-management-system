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
///
/// One authenticated connection stays open and carries every message. A connection the relay has
/// closed is replaced, and a message it failed on is sent again on the new one.
internal sealed class SmtpEmailService : IEmailService
{
    private readonly EmailOptions _options;
    private readonly ILogger<SmtpEmailService> _logger;

    /// How long opening or checking the connection between messages may hold up the next one.
    private static readonly TimeSpan UpkeepTimeout = TimeSpan.FromSeconds(10);

    /// Short, because the shutdown waits for it.
    private static readonly TimeSpan GoodbyeTimeout = TimeSpan.FromSeconds(2);

    /// The open connection. Null when there is none.
    private SmtpClient? _client;

    /// Set by the first failure between messages, so a relay that stays down costs one log line.
    private bool _outageLogged;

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

    public async Task KeepReadyAsync(CancellationToken cancellationToken = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(UpkeepTimeout);

        if (_client is not null)
        {
            try
            {
                await _client.NoOpAsync(limit.Token);
                return;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // The relay closed the connection, as it may at any time. Replaced below.
                Drop();
            }
        }

        try
        {
            _client = await ConnectAsync(limit.Token);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            if (!_outageLogged)
            {
                _outageLogged = true;
                _logger.LogWarning("SMTP connection failed ({ExceptionType})", ex.GetType().Name);
            }
        }
    }

    public async Task CloseAsync()
    {
        if (_client is null)
        {
            return;
        }

        try
        {
            using var limit = new CancellationTokenSource(GoodbyeTimeout);
            await _client.DisconnectAsync(true, limit.Token);
        }
        catch (Exception)
        {
            // The goodbye is a courtesy; a relay that is gone does not need it.
        }

        Drop();
    }

    private async Task DeliverAsync(string recipient, string subject, string body, CancellationToken cancellationToken)
    {
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(_options.FromAddress));
        message.To.Add(MailboxAddress.Parse(recipient));
        message.Subject = subject;
        message.Body = new TextPart("plain") { Text = body };

        for (var reused = _client is not null; ; reused = false)
        {
            var client = _client ??= await ConnectAsync(cancellationToken);

            try
            {
                await client.SendAsync(MimeKit.FormatOptions.Default, new SmtpSendRequest(message), cancellationToken);
                return;
            }
            catch (SmtpCommandException ex) when (client.IsConnected && RefusesTheMessageOnly(ex, reused))
            {
                throw;
            }
            catch (Exception) when (reused && !cancellationToken.IsCancellationRequested)
            {
                // Sent again from the start, once, on a new connection. If the old one broke after
                // the relay had taken the message, the person gets the same link twice.
                Drop();
            }
            catch (Exception)
            {
                Drop();
                throw;
            }
        }
    }

    /// Whether the relay has nothing against the connection, so it can carry the next message. A
    /// recipient refused for good must keep it: otherwise anyone could end the connection by
    /// registering such an address, and the next handshake would tell who gets a mail. Any other
    /// refusal on a reused connection may be about its age or its number of messages.
    private static bool RefusesTheMessageOnly(SmtpCommandException ex, bool reused)
        => ex.StatusCode != SmtpStatusCode.ServiceNotAvailable
            && (!reused || (ex.ErrorCode == SmtpErrorCode.RecipientNotAccepted && (int)ex.StatusCode >= 500));

    private async Task<SmtpClient> ConnectAsync(CancellationToken cancellationToken)
    {
        // RequireTls maps to StartTls, which fails the connection when the server never offers
        // STARTTLS; the unencrypted mode exists solely for the loopback development mailbox.
        var security = _options.RequireTls ? SecureSocketOptions.StartTls : SecureSocketOptions.None;
        var client = new SmtpClient();

        try
        {
            await client.ConnectAsync(_options.Host, _options.Port, security, cancellationToken);

            // Authentication is a configuration pair enforced at startup; absent a username the
            // server is used unauthenticated.
            if (!string.IsNullOrWhiteSpace(_options.Username))
            {
                await client.AuthenticateAsync(_options.Username, _options.Password, cancellationToken);
            }
        }
        catch (Exception)
        {
            client.Dispose();
            throw;
        }

        _outageLogged = false;
        return client;
    }

    /// Closes the socket without a goodbye.
    private void Drop()
    {
        _client?.Dispose();
        _client = null;
    }
}
