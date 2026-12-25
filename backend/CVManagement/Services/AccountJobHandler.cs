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
/// Both jobs wait for room in the mail queue before they write anything. An account or credential
/// is therefore never saved for a message that queue would refuse: the account would sit without a
/// mail, and the unsent credential would hold resend back for the length of the cooldown. While the
/// mail queue stays full the jobs wait, their own queue fills, and new requests are refused.
internal sealed class AccountJobHandler : IAccountJobHandler
{
    private readonly IUserRepository _users;
    private readonly IEmailVerificationTokenRepository _verificationTokens;
    private readonly IUnitOfWork _unitOfWork;
    private readonly EmailTokenService _emailTokens;
    private readonly IOutboundMailQueue _mailQueue;
    private readonly TimeProvider _clock;
    private readonly RegistrationOptions _registration;
    private readonly EmailOptions _emailSettings;

    public AccountJobHandler(
        IUserRepository users,
        IEmailVerificationTokenRepository verificationTokens,
        IUnitOfWork unitOfWork,
        EmailTokenService emailTokens,
        IOutboundMailQueue mailQueue,
        TimeProvider clock,
        IOptions<RegistrationOptions> registration,
        IOptions<EmailOptions> emailSettings)
    {
        _users = users;
        _verificationTokens = verificationTokens;
        _unitOfWork = unitOfWork;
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
        // Without this check every repeat registration would reach the unique index and log a failed save.
        if (await _users.GetByLookupHashAsync(job.LookupHash, cancellationToken) is not null)
        {
            return;
        }

        await _mailQueue.WaitForSpaceAsync(cancellationToken);

        var user = new User
        {
            IsActive = true,
            IsEmailVerified = false,
            Email = job.Email,
            EmailLookupHash = job.LookupHash,
            PasswordHash = job.PasswordHash,
        };
        var material = IssueCredential();

        try
        {
            await _users.RegisterWithTenantAsync(user, new EmailVerificationToken
            {
                TokenHash = material.Hash,
                CreatedAtUtc = material.CreatedAtUtc,
                ExpiresAtUtc = material.ExpiresAtUtc,
            }, cancellationToken);
        }
        catch (UniqueConstraintViolationException)
        {
            // One worker runs one job at a time, so only a second API instance can win this race.
            // The other registration sends the mail.
            return;
        }

        QueueVerification(job.Email, material.Raw);
    }

    private async Task ResendAsync(ResendVerificationJob job, CancellationToken cancellationToken)
    {
        var user = await _users.GetByLookupHashAsync(job.LookupHash, cancellationToken);

        // The cooldown is per account, so changing source addresses cannot out-pace it.
        if (user is not { IsEmailVerified: false } || await InResendCooldownAsync(user.Id, cancellationToken))
        {
            return;
        }

        await _mailQueue.WaitForSpaceAsync(cancellationToken);

        var material = IssueCredential();
        _verificationTokens.Add(new EmailVerificationToken
        {
            UserId = user.Id,
            TokenHash = material.Hash,
            CreatedAtUtc = material.CreatedAtUtc,
            ExpiresAtUtc = material.ExpiresAtUtc,
        });
        await _unitOfWork.SaveChangesAsync(cancellationToken);

        QueueVerification(user.Email!, material.Raw);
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

    private EmailTokenMaterial IssueCredential()
        => _emailTokens.Issue(TimeSpan.FromMinutes(_registration.VerificationTokenLifetimeMinutes));

    /// The worker is the mail queue's only writer, so the space it waited for is still there.
    private void QueueVerification(string recipient, string rawToken)
    {
        var link = $"{_emailSettings.VerificationUrl}?token={Uri.EscapeDataString(rawToken)}";
        var body = $"Open this link to verify your email address:\n{link}\n" +
            $"The link expires in {_registration.VerificationTokenLifetimeMinutes} minutes and works once.";

        _mailQueue.Enqueue(new OutboundMail(recipient, "Verify your email address", body));
    }
}
