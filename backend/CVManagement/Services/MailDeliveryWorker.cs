using CVManagement.Abstractions;
using Microsoft.Extensions.Hosting;

namespace CVManagement.Services;

/// Drains the outbound queue and hands each message to IEmailService. The worker deliberately
/// logs nothing: SmtpEmailService already writes the type-only warning for a failed send, and
/// catching it here keeps the loop alive so one dead relay cannot stop all later deliveries.
/// On shutdown the read loop stops; whatever was still queued is lost, which is acceptable
/// because resend is the retry.
///
/// The worker also keeps the relay connection open, from its start and between messages. Only some
/// addresses get a mail, and a TLS handshake for each of those took enough CPU to show in the
/// requests sent meanwhile, which told them apart. So connecting happens on a timer, not on a mail,
/// as far as the relay allows.
internal sealed class MailDeliveryWorker : BackgroundService
{
    private readonly BoundedMailQueue _queue;
    private readonly IEmailService _email;

    /// Mail servers usually allow minutes of silence, but some products only 30 seconds.
    internal TimeSpan KeepReadyInterval { get; init; } = TimeSpan.FromSeconds(20);

    public MailDeliveryWorker(BoundedMailQueue queue, IEmailService email)
    {
        _queue = queue;
        _email = email;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _email.KeepReadyAsync(stoppingToken);

            while (true)
            {
                if (!await WaitForMailAsync(stoppingToken))
                {
                    await _email.KeepReadyAsync(stoppingToken);
                    continue;
                }

                while (_queue.TryRead(out var mail))
                {
                    try
                    {
                        await _email.SendAsync(mail!.Recipient, mail.Subject, mail.Body, stoppingToken);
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
        finally
        {
            await _email.CloseAsync();
        }
    }

    /// False when the interval passed without a mail.
    private async Task<bool> WaitForMailAsync(CancellationToken stoppingToken)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        idle.CancelAfter(KeepReadyInterval);

        try
        {
            return await _queue.WaitToReadAsync(idle.Token);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            return false;
        }
    }
}
