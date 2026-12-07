using CVManagement.Abstractions;
using Microsoft.Extensions.Hosting;

namespace CVManagement.Services;

/// Drains the outbound queue and hands each message to IEmailService. The worker deliberately
/// logs nothing: SmtpEmailService already writes the type-only warning for a failed send, and
/// catching it here keeps the loop alive so one dead relay cannot stop all later deliveries.
/// On shutdown the read loop stops; whatever was still queued is lost, which is acceptable
/// because resend is the retry.
internal sealed class MailDeliveryWorker : BackgroundService
{
    private readonly BoundedMailQueue _queue;
    private readonly IEmailService _email;

    public MailDeliveryWorker(BoundedMailQueue queue, IEmailService email)
    {
        _queue = queue;
        _email = email;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (await _queue.WaitToReadAsync(stoppingToken))
            {
                while (_queue.TryRead(out var mail))
                {
                    try
                    {
                        await _email.SendAsync(mail.Recipient, mail.Subject, mail.Body, stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                        // Failed send: the sender logged its type; the worker survives and
                        // moves to the next message.
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }
}
