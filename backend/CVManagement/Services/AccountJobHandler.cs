using System.Security.Cryptography;
using CVManagement.Abstractions;
using CVManagement.Entities;
using CVManagement.Validation;
using Microsoft.Extensions.Options;

namespace CVManagement.Services;

internal interface IAccountJobHandler
{
    Task HandleAsync(AccountJob job, CancellationToken cancellationToken);
}

/// The half of registration, resend and forgot password that depends on the account's state.
///
/// Every job does the same work whatever it finds: the same queries, the same inserts and the same
/// message. Then the rows are kept and the message is sent, or both are discarded. The worker shares
/// its CPUs with the requests, so work done for some addresses only would slow the requests sent
/// meanwhile and tell those addresses apart. What still differs is the sending of the mail.
///
/// All jobs wait for room in the mail queue before they write anything. An account or credential
/// is therefore never saved for a message that queue would refuse: the account would sit without a
/// mail, and the unsent credential would hold the next request back for the length of the cooldown. While the
/// mail queue stays full the jobs wait, their own queue fills, and new requests are refused.
internal sealed class AccountJobHandler : IAccountJobHandler
{
    private readonly IUserRepository _users;
    private readonly IEmailVerificationTokenRepository _verificationTokens;
    private readonly IPasswordResetTokenRepository _resetTokens;
    private readonly EmailTokenService _emailTokens;
    private readonly IOutboundMailQueue _mailQueue;
    private readonly TimeProvider _clock;
    private readonly RegistrationOptions _registration;
    private readonly RecoveryOptions _recovery;
    private readonly EmailOptions _emailSettings;

    public AccountJobHandler(
        IUserRepository users,
        IEmailVerificationTokenRepository verificationTokens,
        IPasswordResetTokenRepository resetTokens,
        EmailTokenService emailTokens,
        IOutboundMailQueue mailQueue,
        TimeProvider clock,
        IOptions<RegistrationOptions> registration,
        IOptions<RecoveryOptions> recovery,
        IOptions<EmailOptions> emailSettings)
    {
        _users = users;
        _verificationTokens = verificationTokens;
        _resetTokens = resetTokens;
        _emailTokens = emailTokens;
        _mailQueue = mailQueue;
        _clock = clock;
        _registration = registration.Value;
        _recovery = recovery.Value;
        _emailSettings = emailSettings.Value;
    }

    public Task HandleAsync(AccountJob job, CancellationToken cancellationToken)
        => job switch
        {
            RegisterAccountJob register => RegisterAsync(register, cancellationToken),
            ResendVerificationJob resend => ResendAsync(resend, cancellationToken),
            SendResetLinkJob reset => SendResetLinkAsync(reset, cancellationToken),
            _ => throw new InvalidOperationException("Unknown account job type."),
        };

    private async Task RegisterAsync(RegisterAccountJob job, CancellationToken cancellationToken)
    {
        var isNew = await _users.GetByLookupHashAsync(job.LookupHash, cancellationToken) is null;

        await _mailQueue.WaitForSpaceAsync(cancellationToken);

        var user = new User
        {
            IsActive = true,
            IsEmailVerified = false,
            Email = job.Email,
            // The real digest of a known address would hit the unique index and log a failed save.
            EmailLookupHash = isNew ? job.LookupHash : RandomDigest(),
            PasswordHash = job.PasswordHash,
        };
        var (raw, credential) = IssueVerification();

        try
        {
            await _users.RegisterWithTenantAsync(user, credential, keep: isNew, cancellationToken);
        }
        catch (UniqueConstraintViolationException)
        {
            // One worker runs one job at a time, so only a second API instance can win this race.
            // The other registration sends the mail.
            return;
        }

        FinishVerification(job.Email, raw, send: isNew);
    }

    private async Task ResendAsync(ResendVerificationJob job, CancellationToken cancellationToken)
    {
        var user = await _users.GetByLookupHashAsync(job.LookupHash, cancellationToken);

        var inCooldown = await InCooldownAsync(
            _verificationTokens.LastIssuedAtAsync, user, _registration.ResendCooldownSeconds, cancellationToken);
        var send = user is { IsEmailVerified: false } && !inCooldown;

        await _mailQueue.WaitForSpaceAsync(cancellationToken);

        var (raw, credential) = IssueVerification();
        var decoy = Decoy();
        await _users.ReissueVerificationAsync(user?.Id, credential, decoy, keep: send, cancellationToken);

        FinishVerification((user ?? decoy).Email.Value, raw, send);
    }

    /// A deactivated account gets the link too: its holder may have forgotten the password that
    /// reactivation asks for. The reset leaves the account deactivated.
    private async Task SendResetLinkAsync(SendResetLinkJob job, CancellationToken cancellationToken)
    {
        var user = await _users.GetByLookupHashAsync(job.LookupHash, cancellationToken);

        var inCooldown = await InCooldownAsync(
            _resetTokens.LastIssuedAtAsync, user, _recovery.ResetCooldownSeconds, cancellationToken);
        var send = user is { IsEmailVerified: true } && !inCooldown;

        await _mailQueue.WaitForSpaceAsync(cancellationToken);

        var material = _emailTokens.Issue(TimeSpan.FromMinutes(_recovery.ResetTokenLifetimeMinutes));
        var credential = new PasswordResetToken
        {
            TokenHash = material.Hash,
            CreatedAtUtc = material.CreatedAtUtc,
            ExpiresAtUtc = material.ExpiresAtUtc,
        };
        var decoy = Decoy();
        await _users.IssueResetAsync(user?.Id, credential, decoy, keep: send, cancellationToken);

        var body = $"Open this link to choose a new password:\n{Link(_emailSettings.ResetUrl, material.Raw)}\n" +
            $"{Expiry(_recovery.ResetTokenLifetimeMinutes)}\n" +
            "If you did not ask for this, ignore this message: your password stays as it is.";

        Finish(new OutboundMail((user ?? decoy).Email.Value, "Reset your password", body), send);
    }

    /// The cooldown is per account, so changing source addresses cannot out-pace it. It is asked for
    /// every address; no account has the id 0.
    private async Task<bool> InCooldownAsync(
        Func<int, CancellationToken, Task<DateTime?>> lastIssuedAt, User? user, int seconds, CancellationToken cancellationToken)
    {
        if (seconds <= 0)
        {
            return false;
        }

        var lastIssued = await lastIssuedAt(user?.Id ?? 0, cancellationToken);

        return lastIssued is not null
            && _clock.GetUtcNow().UtcDateTime - lastIssued.Value < TimeSpan.FromSeconds(seconds);
    }

    private static User Decoy() => new()
    {
        IsActive = false,
        Email = "decoy@example.invalid",
        EmailLookupHash = RandomDigest(),
        PasswordHash = "never stored",
    };

    private (string Raw, EmailVerificationToken Credential) IssueVerification()
    {
        var material = _emailTokens.Issue(TimeSpan.FromMinutes(_registration.VerificationTokenLifetimeMinutes));

        return (material.Raw, new EmailVerificationToken
        {
            TokenHash = material.Hash,
            CreatedAtUtc = material.CreatedAtUtc,
            ExpiresAtUtc = material.ExpiresAtUtc,
        });
    }

    private static byte[] RandomDigest() => RandomNumberGenerator.GetBytes(HMACSHA256.HashSizeInBytes);

    private void FinishVerification(string recipient, string rawToken, bool send)
    {
        var body = $"Open this link to verify your email address:\n{Link(_emailSettings.VerificationUrl, rawToken)}\n" +
            Expiry(_registration.VerificationTokenLifetimeMinutes);

        Finish(new OutboundMail(recipient, "Verify your email address", body), send);
    }

    private static string Link(string page, string rawToken) => $"{page}?token={Uri.EscapeDataString(rawToken)}";

    private static string Expiry(int minutes)
    {
        var (count, unit) = minutes % 60 == 0 ? (minutes / 60, "hour") : (minutes, "minute");

        return $"The link expires in {count} {unit}{(count == 1 ? "" : "s")} and works once.";
    }

    /// The message is written for every address and queued only to send. The worker is the mail
    /// queue's only writer, so the space it waited for is still there.
    private void Finish(OutboundMail mail, bool send)
    {
        if (send)
        {
            _mailQueue.Enqueue(mail);
        }
    }
}
