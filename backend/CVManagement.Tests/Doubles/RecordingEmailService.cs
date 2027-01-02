using CVManagement.Abstractions;

namespace CVManagement.Tests.Doubles;

/// The deterministic test double for IEmailService, used instead of any SMTP contact so no test
/// depends on Mailpit, DNS or delivery succeeding. It records every message in order and exposes
/// them so a test can pull a verification or reset link out of a body without a mailbox. One
/// writer thread (the delivery worker) and many reader threads: the backing list is lock-guarded
/// and Messages hands out snapshots, so no caller ever enumerates the live list.
internal sealed class RecordingEmailService : IEmailService
{
    public sealed record Sent(string Recipient, string Subject, string Body);

    private readonly object _gate = new();
    private readonly List<Sent> _messages = [];

    /// A snapshot of everything recorded so far; safe to enumerate while the worker writes.
    public IReadOnlyList<Sent> Messages
    {
        get
        {
            lock (_gate)
            {
                return _messages.ToArray();
            }
        }
    }

    public Task SendAsync(string recipient, string subject, string body, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _messages.Add(new Sent(recipient, subject, body));
        }

        return Task.CompletedTask;
    }

    /// The first recorded body containing the marker, so link extraction does not hard-code
    /// message wording. Throws when nothing was sent, which is the test's own bug.
    public string BodyContaining(string marker) =>
        Messages.First(m => m.Body.Contains(marker, StringComparison.Ordinal)).Body;

    /// Waits for the delivery worker to hand over the newest message for a recipient, polling
    /// until the timeout, so that tests wait for the delivery itself and not for a fixed time.
    /// Returns null when the timeout passes with nothing delivered.
    public async Task<Sent?> WaitForAsync(string recipient, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var found = Messages.LastOrDefault(m => m.Recipient.Equals(recipient, StringComparison.Ordinal));
            if (found is not null)
            {
                return found;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25));
        }

        return null;
    }
}
