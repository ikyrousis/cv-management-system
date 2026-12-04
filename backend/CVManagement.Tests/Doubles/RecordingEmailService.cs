using CVManagement.Abstractions;

namespace CVManagement.Tests.Doubles;

/// The deterministic test double for IEmailService, used instead of any SMTP contact so no test
/// depends on Mailpit, DNS or delivery succeeding. It records every message in order and exposes
/// them so a test can pull a verification or reset link out of a body without a mailbox.
internal sealed class RecordingEmailService : IEmailService
{
    public sealed record Sent(string Recipient, string Subject, string Body);

    public List<Sent> Messages { get; } = [];

    public Task SendAsync(string recipient, string subject, string body, CancellationToken cancellationToken = default)
    {
        Messages.Add(new Sent(recipient, subject, body));
        return Task.CompletedTask;
    }

    /// The first recorded body containing the marker, so link extraction does not hard-code
    /// message wording. Throws when nothing was sent, which is the test's own bug.
    public string BodyContaining(string marker) =>
        Messages.First(m => m.Body.Contains(marker, StringComparison.Ordinal)).Body;
}
