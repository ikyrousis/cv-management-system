using CVManagement.Abstractions;
using CVManagement.DTOs;
using CVManagement.Entities;
using CVManagement.Results;
using CVManagement.Services;
using CVManagement.Validation;
using Microsoft.AspNetCore.Identity;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace CVManagement.Tests.Unit;

/// The registration, verification, resend and forgot-password contracts, executed against mocks: identical
/// responses around existence, one seam call for address and digest, explicit lifetimes,
/// single-transaction consumption, per-account cooldown, and a full queue on either side.
/// Register, resend and forgot password only queue a job; RunJobsAsync then runs it through the real handler.
public sealed class RegistrationFlowsTests
{
    private const string RawEmail = "Someone@Example.com";
    private const string CanonicalEmail = "someone@example.com";

    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly IRefreshTokenRepository _refreshTokens = Substitute.For<IRefreshTokenRepository>();
    private readonly ITokenProvider _tokens = Substitute.For<ITokenProvider>();
    private readonly IRefreshTokenGenerator _refreshGenerator = Substitute.For<IRefreshTokenGenerator>();
    private readonly IPasswordHasher<User> _hasher = Substitute.For<IPasswordHasher<User>>();
    private readonly TimeProvider _clock = new FixedTimeProvider(new DateTimeOffset(2025, 6, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly IEmailBlindIndex _blind = Substitute.For<IEmailBlindIndex>();
    private readonly RecordingQueue _queue = new();
    private readonly RecordingJobs _jobs = new();
    private readonly IEmailVerificationTokenRepository _verificationTokens = Substitute.For<IEmailVerificationTokenRepository>();

    private readonly IPasswordResetTokenRepository _resetTokens = Substitute.For<IPasswordResetTokenRepository>();

    private readonly RegistrationOptions _registration = new()
    {
        VerificationTokenLifetimeMinutes = 240,
        ResendCooldownSeconds = 60,
    };

    private readonly RecoveryOptions _recovery = new()
    {
        ResetTokenLifetimeMinutes = 15,
        ResetCooldownSeconds = 60,
    };

    private readonly EmailOptions _emailSettings = new()
    {
        Host = "smtp.invalid",
        FromAddress = "noreply@example.invalid",
        VerificationUrl = "https://cv.example.invalid/verify-email",
        ResetUrl = "https://cv.example.invalid/reset-password",
    };

    public RegistrationFlowsTests()
    {
        _blind.Create(RawEmail).Returns(new EmailIdentity(CanonicalEmail, [1, 2, 3]));
        _blind.ForLookup(RawEmail).Returns([1, 2, 3]);
        _hasher.HashPassword(Arg.Any<User>(), Arg.Any<string>()).Returns("hash");
    }

    private AuthService CreateSut()
        => new(_users, _refreshTokens, _tokens, _refreshGenerator, _hasher, _clock,
            _blind, _jobs, _verificationTokens, _resetTokens,
            Microsoft.Extensions.Options.Options.Create(new AuthOptions()),
            new DummyPasswordHash("dummy-hash"));

    private async Task RunJobsAsync(CancellationToken cancellationToken = default)
    {
        // Exactly one: a request that queued nothing would let "sends nothing" pass by accident.
        var job = Assert.Single(_jobs.Items);
        _jobs.Items.Clear();

        await new AccountJobHandler(_users, _verificationTokens, _resetTokens, new EmailTokenService(_clock), _queue, _clock,
            Microsoft.Extensions.Options.Options.Create(_registration),
            Microsoft.Extensions.Options.Options.Create(_recovery),
            Microsoft.Extensions.Options.Options.Create(_emailSettings)).HandleAsync(job, cancellationToken);
    }

    // ---- register ----

    [Fact]
    public async Task RegisterAsync_StoresCanonicalAddressAndDigestFromOneCreateCall()
    {
        User? saved = null;
        EmailVerificationToken? savedToken = null;
        _users.When(u => u.RegisterWithTenantAsync(Arg.Any<User>(), Arg.Any<EmailVerificationToken>(), true, Arg.Any<CancellationToken>()))
            .Do(ci =>
            {
                saved = ci.Arg<User>();
                savedToken = ci.Arg<EmailVerificationToken>();
                // The repository assigns the ids on commit; the service reads them afterwards.
                typeof(User).GetProperty(nameof(User.Id))!.SetValue(saved, 42);
                savedToken!.UserId = 42;
            });

        var result = await CreateSut().RegisterAsync(new RegisterRequest { Email = RawEmail, Password = "a-long-enough-password" });
        await RunJobsAsync();

        Assert.True(result.IsSuccess);
        _blind.Received(1).Create(RawEmail);
        Assert.NotNull(saved);
        Assert.Equal(CanonicalEmail, saved!.Email.Value);
        Assert.Equal([1, 2, 3], saved.EmailLookupHash);
        Assert.Equal("hash", saved.PasswordHash.Value);
        Assert.False(saved.IsEmailVerified);

        // Only the digest persists, and it is the digest of exactly the raw value that the
        // link in the sent body carries: raw on the wire, hash at rest.
        Assert.NotNull(savedToken);
        var queued = Assert.Single(_queue.Items);
        var raw = ExtractTokenFromLink(queued.Body);
        Assert.Equal(EmailTokenService.Hash(raw), savedToken!.TokenHash);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, savedToken.CreatedAtUtc);
        Assert.Equal(_clock.GetUtcNow().AddMinutes(240).UtcDateTime, savedToken.ExpiresAtUtc);
    }

    [Fact]
    public async Task RegisterAsync_ExistingAccount_WritesOnlyWhatIsRolledBack_AndSendsNoMail()
    {
        // The same work as for a new address, none of it kept. The digest must not be the real one:
        // that would reach the unique index and log a failed save.
        _users.GetByLookupHashAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>())
            .Returns(new User { Id = 5 });

        var result = await CreateSut().RegisterAsync(new RegisterRequest { Email = RawEmail, Password = "a-long-enough-password" });
        await RunJobsAsync();

        Assert.True(result.IsSuccess);
        Assert.Equal(AuthService.PendingVerificationMessage, result.Value.Message);
        await _users.ReceivedWithAnyArgs(1).RegisterWithTenantAsync(default!, default!, default);
        await _users.Received(1).RegisterWithTenantAsync(
            Arg.Is<User>(u => u.Email.Value == CanonicalEmail && u.PasswordHash.Value == "hash"
                && u.EmailLookupHash.Length == 32 && !u.EmailLookupHash.SequenceEqual(new byte[] { 1, 2, 3 })),
            Arg.Any<EmailVerificationToken>(), false, Arg.Any<CancellationToken>());
        Assert.Empty(_queue.Items);
    }

    [Fact]
    public async Task RegisterAsync_BuildsTheLinkFromTheConfiguredUrlOnly()
    {
        var probe = await CreateSut().RegisterAsync(new RegisterRequest { Email = RawEmail, Password = "a-long-enough-password" });
        await RunJobsAsync();
        Assert.True(probe.IsSuccess);

        var queued = Assert.Single(_queue.Items);
        Assert.Equal(CanonicalEmail, queued.Recipient);
        Assert.Equal("Verify your email address", queued.Subject);
        var body = queued.Body;
        Assert.Contains("https://cv.example.invalid/verify-email?token=", body);
        Assert.Contains("expires in 4 hours", body);
    }

    [Fact]
    public async Task RegisterAsync_DuplicateAddress_AnswersIdenticallyAndSendsNoMail()
    {
        _users.RegisterWithTenantAsync(Arg.Any<User>(), Arg.Any<EmailVerificationToken>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new UniqueConstraintViolationException("dup", new Exception()));

        var result = await CreateSut().RegisterAsync(new RegisterRequest { Email = RawEmail, Password = "a-long-enough-password" });
        await RunJobsAsync();

        Assert.True(result.IsSuccess);
        Assert.Equal(AuthService.PendingVerificationMessage, result.Value.Message);
        Assert.Empty(_queue.Items);
    }

    // ---- verify ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VerifyAsync_AnswersWhatTheStoreDecides(bool redeemed)
    {
        // False when the token was used between the lookup and the account's lock.
        var hash = EmailTokenService.Hash("raw");
        var now = _clock.GetUtcNow().UtcDateTime;
        _verificationTokens.FindAccountAsync(hash, now, Arg.Any<CancellationToken>()).Returns(3);
        _users.TryVerifyEmailAsync(3, hash, now, Arg.Any<CancellationToken>()).Returns(redeemed);

        var result = await CreateSut().VerifyEmailAsync("raw");

        Assert.Equal(redeemed, result.IsSuccess);
        if (!redeemed)
        {
            Assert.Equal(FailureKind.Validation, result.Failure.Kind);
        }
    }

    [Fact]
    public async Task VerifyAsync_UsedExpiredOrUnknown_ShareOneFailure()
    {
        // The repository collapses all three states into null; the caller must not re-split them.
        _verificationTokens.FindAccountAsync(Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns((int?)null);

        var sut = CreateSut();
        var first = await sut.VerifyEmailAsync("token-a");
        var second = await sut.VerifyEmailAsync("token-b");

        Assert.False(first.IsSuccess);
        Assert.Equal(FailureKind.Validation, first.Failure.Kind);
        Assert.Equal(first.Failure.Message, second.Failure.Message);
        await _users.DidNotReceiveWithAnyArgs().TryVerifyEmailAsync(default, default!, default);
    }

    // ---- resend ----

    [Fact]
    public async Task ResendAsync_UnknownAddress_WritesOnlyWhatIsRolledBack_AndSendsNothing()
    {
        _users.GetByLookupHashAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>()).Returns((User?)null);

        var result = await CreateSut().ResendVerificationAsync(new ResendRequest { Email = RawEmail });
        await RunJobsAsync();

        Assert.True(result.IsSuccess);
        Assert.Equal(AuthService.PendingResendMessage, result.Value.Message);
        Assert.Empty(_queue.Items);
        await AssertOneReissueAsync(userId: null, keep: false);
        await _verificationTokens.ReceivedWithAnyArgs(1).LastIssuedAtAsync(default);
    }

    [Fact]
    public async Task ResendAsync_WithinAccountCooldown_WritesOnlyWhatIsRolledBack_AndSendsNothing()
    {
        var user = new User { Id = 9, Email = CanonicalEmail, IsEmailVerified = false };
        _users.GetByLookupHashAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>()).Returns(user);
        _verificationTokens.LastIssuedAtAsync(9, Arg.Any<CancellationToken>())
            .Returns(_clock.GetUtcNow().AddSeconds(-30).UtcDateTime); // inside the 60s window

        var result = await CreateSut().ResendVerificationAsync(new ResendRequest { Email = RawEmail });
        await RunJobsAsync();

        Assert.True(result.IsSuccess);
        Assert.Empty(_queue.Items);
        await AssertOneReissueAsync(userId: 9, keep: false);
    }

    [Fact]
    public async Task ResendAsync_OutsideCooldown_IssuesFreshTokenAndSends()
    {
        var user = new User { Id = 9, Email = CanonicalEmail, IsEmailVerified = false };
        _users.GetByLookupHashAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>()).Returns(user);
        _verificationTokens.LastIssuedAtAsync(9, Arg.Any<CancellationToken>())
            .Returns(_clock.GetUtcNow().AddMinutes(-10).UtcDateTime); // outside the window

        var result = await CreateSut().ResendVerificationAsync(new ResendRequest { Email = RawEmail });
        await RunJobsAsync();

        Assert.True(result.IsSuccess);
        await AssertOneReissueAsync(userId: 9, keep: true);
        var queued = Assert.Single(_queue.Items);
        Assert.Equal(CanonicalEmail, queued.Recipient);
    }

    [Fact]
    public async Task ResendAsync_VerifiedAccount_WritesOnlyWhatIsRolledBack_AndSendsNothing()
    {
        var user = new User { Id = 9, Email = CanonicalEmail, IsEmailVerified = true };
        _users.GetByLookupHashAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>()).Returns(user);

        var result = await CreateSut().ResendVerificationAsync(new ResendRequest { Email = RawEmail });
        await RunJobsAsync();

        Assert.True(result.IsSuccess);
        Assert.Equal(AuthService.PendingResendMessage, result.Value.Message);
        Assert.Empty(_queue.Items);
        await AssertOneReissueAsync(userId: 9, keep: false);
        await _verificationTokens.ReceivedWithAnyArgs(1).LastIssuedAtAsync(default);
    }

    /// One write, kept or not, with a decoy that could not sign in even if it were ever stored.
    private async Task AssertOneReissueAsync(int? userId, bool keep)
    {
        await _users.ReceivedWithAnyArgs(1).ReissueVerificationAsync(default, default!, default!, default);
        await _users.Received(1).ReissueVerificationAsync(userId, Arg.Is<EmailVerificationToken>(t => t.UsedAtUtc == null),
            Arg.Is<User>(u => !u.IsActive && !u.IsEmailVerified && u.EmailLookupHash.Length == 32), keep, Arg.Any<CancellationToken>());
    }

    // ---- forgot password ----

    [Theory]
    [InlineData("unknown", false)]
    [InlineData("unverified", false)]
    [InlineData("deactivated and unverified", false)]
    [InlineData("active", true)]
    [InlineData("deactivated", true)]
    [InlineData("active, in cooldown", false)]
    [InlineData("deactivated, in cooldown", false)]
    public async Task ForgotPasswordAsync_DoesTheSameForEveryAccount_AndMailsVerifiedOnesOutsideTheCooldown(string state, bool sends)
    {
        var user = state == "unknown" ? null : new User
        {
            Id = 9,
            Email = CanonicalEmail,
            IsEmailVerified = !state.Contains("unverified"),
            IsActive = !state.StartsWith("deactivated", StringComparison.Ordinal),
        };
        _users.GetByLookupHashAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>()).Returns(user);
        _resetTokens.LastIssuedAtAsync(9, Arg.Any<CancellationToken>())
            .Returns(_clock.GetUtcNow().AddSeconds(state.EndsWith("in cooldown", StringComparison.Ordinal) ? -59 : -60).UtcDateTime);

        var result = await CreateSut().ForgotPasswordAsync(new ForgotPasswordRequest { Email = RawEmail });
        await RunJobsAsync();

        Assert.True(result.IsSuccess);
        Assert.Equal(AuthService.PendingResetMessage, result.Value.Message);
        await _resetTokens.Received(1).LastIssuedAtAsync(user?.Id ?? 0, Arg.Any<CancellationToken>());
        await _users.ReceivedWithAnyArgs(1).IssueResetAsync(default, default!, default!, default);
        await _users.Received(1).IssueResetAsync(user?.Id, Arg.Is<PasswordResetToken>(t => t.UsedAtUtc == null),
            Arg.Is<User>(u => !u.IsActive && !u.IsEmailVerified && u.EmailLookupHash.Length == 32), sends, Arg.Any<CancellationToken>());
        Assert.Equal(sends ? 1 : 0, _queue.Items.Count);
        Assert.Empty(_verificationTokens.ReceivedCalls());
    }

    [Fact]
    public async Task ForgotPasswordAsync_MailsTheRawTokenAndStoresItsDigest_ForFifteenMinutes()
    {
        PasswordResetToken? stored = null;
        _users.GetByLookupHashAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>())
            .Returns(new User { Id = 9, Email = CanonicalEmail, IsEmailVerified = true });
        _users.When(u => u.IssueResetAsync(9, Arg.Any<PasswordResetToken>(), Arg.Any<User>(), true, Arg.Any<CancellationToken>()))
            .Do(call => stored = call.Arg<PasswordResetToken>());

        await CreateSut().ForgotPasswordAsync(new ForgotPasswordRequest { Email = RawEmail });
        await RunJobsAsync();

        var mail = Assert.Single(_queue.Items);
        Assert.Equal(CanonicalEmail, mail.Recipient);
        Assert.Contains("https://cv.example.invalid/reset-password?token=", mail.Body);
        Assert.Contains("expires in 15 minutes", mail.Body);
        Assert.Equal(EmailTokenService.Hash(ExtractTokenFromLink(mail.Body)), stored!.TokenHash);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, stored.CreatedAtUtc);
        Assert.Equal(_clock.GetUtcNow().AddMinutes(15).UtcDateTime, stored.ExpiresAtUtc);
    }

    // ---- the request half, and full queues ----

    [Fact]
    public async Task RegisterResendAndForgotPassword_QueueTheirJobWithoutTouchingTheStore()
    {
        // The timing guarantee without a clock: nothing the request does can depend on the account.
        await CreateSut().RegisterAsync(new RegisterRequest { Email = RawEmail, Password = "a-long-enough-password" });
        await CreateSut().ResendVerificationAsync(new ResendRequest { Email = RawEmail });
        await CreateSut().ForgotPasswordAsync(new ForgotPasswordRequest { Email = RawEmail });

        Assert.Collection(_jobs.Items,
            job => Assert.IsType<RegisterAccountJob>(job),
            job => Assert.IsType<ResendVerificationJob>(job),
            job => Assert.IsType<SendResetLinkJob>(job));
        Assert.Empty(_users.ReceivedCalls());
        Assert.Empty(_verificationTokens.ReceivedCalls());
        Assert.Empty(_resetTokens.ReceivedCalls());
        Assert.Empty(_refreshTokens.ReceivedCalls());
        Assert.Empty(_queue.Items);
    }

    [Fact]
    public async Task RegisterResendAndForgotPassword_WithTheJobQueueFull_AreRefusedAsUnavailable()
    {
        _jobs.Full = true;

        var register = await CreateSut().RegisterAsync(new RegisterRequest { Email = RawEmail, Password = "a-long-enough-password" });
        var resend = await CreateSut().ResendVerificationAsync(new ResendRequest { Email = RawEmail });

        var forgot = await CreateSut().ForgotPasswordAsync(new ForgotPasswordRequest { Email = RawEmail });

        Assert.Equal(FailureKind.Unavailable, register.Failure.Kind);
        Assert.Equal(FailureKind.Unavailable, resend.Failure.Kind);
        Assert.Equal(FailureKind.Unavailable, forgot.Failure.Kind);
        Assert.Empty(_users.ReceivedCalls());
    }

    [Fact]
    public async Task RegisterJob_WithTheMailQueueFull_CreatesNoAccountUntilThereIsRoom()
    {
        _queue.Space = new TaskCompletionSource();
        await CreateSut().RegisterAsync(new RegisterRequest { Email = RawEmail, Password = "a-long-enough-password" });

        var running = RunJobsAsync();
        Assert.False(running.IsCompleted);
        await _users.DidNotReceiveWithAnyArgs().RegisterWithTenantAsync(default!, default!, default);

        _queue.Space.SetResult();
        await running;
        await _users.Received(1).RegisterWithTenantAsync(
            Arg.Any<User>(), Arg.Any<EmailVerificationToken>(), true, Arg.Any<CancellationToken>());
        Assert.Single(_queue.Items);
    }

    [Fact]
    public async Task ResendJob_CutOffWhileTheMailQueueIsFull_LeavesNoCredentialToBlockTheNextResend()
    {
        // A saved but unsent credential would start the cooldown and suppress the retry.
        _users.GetByLookupHashAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>())
            .Returns(new User { Id = 9, Email = CanonicalEmail, IsEmailVerified = false });
        _queue.Space = new TaskCompletionSource();
        await CreateSut().ResendVerificationAsync(new ResendRequest { Email = RawEmail });

        using var stop = new CancellationTokenSource();
        var running = RunJobsAsync(stop.Token);
        stop.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        await _users.DidNotReceiveWithAnyArgs().ReissueVerificationAsync(default, default!, default!, default);
    }

    /// Stand-in for the outbound queue: records messages, and is full while Space is unset.
    private sealed class RecordingQueue : IOutboundMailQueue
    {
        public List<OutboundMail> Items { get; } = [];
        public TaskCompletionSource? Space { get; set; }

        public Task WaitForSpaceAsync(CancellationToken cancellationToken)
            => Space?.Task.WaitAsync(cancellationToken) ?? Task.CompletedTask;

        public bool Enqueue(OutboundMail message)
        {
            Items.Add(message);
            return true;
        }
    }

    private sealed class RecordingJobs : IAccountJobQueue
    {
        public List<AccountJob> Items { get; } = [];
        public bool Full { get; set; }

        public bool TryEnqueue(AccountJob job)
        {
            if (Full)
            {
                return false;
            }

            Items.Add(job);
            return true;
        }
    }

    private static string ExtractTokenFromLink(string body)
    {
        var marker = "?token=";
        var start = body.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        var end = body.IndexOfAny(['\n', '\r', ' '], start);
        return (end < 0 ? body[start..] : body[start..end]).Trim();
    }
}
