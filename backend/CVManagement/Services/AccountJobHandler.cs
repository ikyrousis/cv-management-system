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

/// The half of registration and resend that depends on the account's state.
///
/// Every job does the same work whatever it finds: the same queries, the same inserts and the same
/// message. Then the rows are kept and the message is sent, or both are discarded. The worker shares
/// its CPUs with the requests, so work done for some addresses only would slow the requests sent
/// meanwhile and tell those addresses apart. What still differs is the sending of the mail.
///
/// Both jobs wait for room in the mail queue before they write anything. An account or credential
/// is therefore never saved for a message that queue would refuse: the account would sit without a
/// mail, and the unsent credential would hold resend back for the length of the cooldown. While the
/// mail queue stays full the jobs wait, their own queue fills, and new requests are refused.
internal sealed class AccountJobHandler : IAccountJobHandler
{
    private readonly IUserRepository _users;
    private readonly IEmailVerificationTokenRepository _verificationTokens;
    private readonly EmailTokenService _emailTokens;
    private readonly IOutboundMailQueue _mailQueue;
    private readonly TimeProvider _clock;
    private readonly RegistrationOptions _registration;
    private readonly EmailOptions _emailSettings;

    public AccountJobHandler(
        IUserRepository users,
        IEmailVerificationTokenRepository verificationTokens,
        EmailTokenService emailTokens,
        IOutboundMailQueue mailQueue,
        TimeProvider clock,
        IOptions<RegistrationOptions> registration,
        IOptions<EmailOptions> emailSettings)
    {
        _users = users;
        _verificationTokens = verificationTokens;
        _emailTokens = emailTokens;
        _mailQueue = mailQueue;
        _clock = clock;
        _registration = registration.Value;
        _emailSettings = emailSettings.Value;
    }

    public Task HandleAsync(AccountJob job, CancellationToken cancellationToken)
        => job switch
        {
            RegisterAccountJob register => RegisterAsync(register, cancellationToken),
            ResendVerificationJob resend => ResendAsync(resend, cancellationToken),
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
        var (raw, credential) = IssueCredential();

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

        // The cooldown is per account, so changing source addresses cannot out-pace it. It is asked
        // for every address; no account has the id 0.
        var inCooldown = await InResendCooldownAsync(user?.Id ?? 0, cancellationToken);
        var send = user is { IsEmailVerified: false } && !inCooldown;

        await _mailQueue.WaitForSpaceAsync(cancellationToken);

        var (raw, credential) = IssueCredential();
        var decoy = new User
        {
            IsActive = false,
            Email = "decoy@example.invalid",
            EmailLookupHash = RandomDigest(),
            PasswordHash = "never stored",
        };
        await _users.ReissueVerificationAsync(user?.Id, credential, decoy, keep: send, cancellationToken);

        FinishVerification(user?.Email ?? decoy.Email, raw, send);
    }

    private async Task<bool> InResendCooldownAsync(int userId, CancellationToken cancellationToken)
    {
        if (_registration.ResendCooldownSeconds <= 0)
        {
            return false;
        }

        var lastIssued = await _verificationTokens.LastIssuedAtAsync(userId, cancellationToken);

        return lastIssued is not null
            && _clock.GetUtcNow().UtcDateTime - lastIssued.Value < TimeSpan.FromSeconds(_registration.ResendCooldownSeconds);
    }

    private (string Raw, EmailVerificationToken Credential) IssueCredential()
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

    /// Writes the message for every address and queues it only to send. The worker is the mail
    /// queue's only writer, so the space it waited for is still there.
    private void FinishVerification(string recipient, string rawToken, bool send)
    {
        var link = $"{_emailSettings.VerificationUrl}?token={Uri.EscapeDataString(rawToken)}";
        var body = $"Open this link to verify your email address:\n{link}\n" +
            $"The link expires in {_registration.VerificationTokenLifetimeMinutes} minutes and works once.";

        var mail = new OutboundMail(recipient, "Verify your email address", body);

        if (send)
        {
            _mailQueue.Enqueue(mail);
        }
    }
}
