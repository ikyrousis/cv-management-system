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

/// The registration, verification and resend contracts, executed against mocks: identical
/// responses around existence, one seam call for address and digest, explicit lifetimes,
/// single-transaction consumption, per-account cooldown, and silent delivery failure.
public sealed class RegistrationFlowsTests
{
    private const string RawEmail = "Someone@Example.com";
    private const string CanonicalEmail = "someone@example.com";

    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly IRefreshTokenRepository _refreshTokens = Substitute.For<IRefreshTokenRepository>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly ITokenProvider _tokens = Substitute.For<ITokenProvider>();
    private readonly IRefreshTokenGenerator _refreshGenerator = Substitute.For<IRefreshTokenGenerator>();
    private readonly IPasswordHasher<User> _hasher = Substitute.For<IPasswordHasher<User>>();
    private readonly TimeProvider _clock = new FixedTimeProvider(new DateTimeOffset(2025, 6, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly IEmailBlindIndex _blind = Substitute.For<IEmailBlindIndex>();
    private readonly IEmailService _email = Substitute.For<IEmailService>();
    private readonly IEmailVerificationTokenRepository _verificationTokens = Substitute.For<IEmailVerificationTokenRepository>();

    private readonly RegistrationOptions _registration = new()
    {
        VerificationTokenLifetimeMinutes = 15,
        ResendCooldownSeconds = 60,
    };

    private readonly EmailOptions _emailSettings = new()
    {
        Host = "smtp.invalid",
        FromAddress = "noreply@example.invalid",
        VerificationUrl = "https://cv.example.invalid/verify-email",
    };

    public RegistrationFlowsTests()
    {
        _blind.Create(RawEmail).Returns(new EmailIdentity(CanonicalEmail, [1, 2, 3]));
        _blind.ForLookup(RawEmail).Returns([1, 2, 3]);
        _hasher.HashPassword(Arg.Any<User>(), Arg.Any<string>()).Returns("hash");
    }

    private AuthService CreateSut()
        => new(_users, _refreshTokens, _unitOfWork, _tokens, _refreshGenerator, _hasher, _clock,
            _blind, _email, new EmailTokenService(_clock), _verificationTokens,
            Microsoft.Extensions.Options.Options.Create(_registration),
            Microsoft.Extensions.Options.Options.Create(_emailSettings));

    // ---- register ----

    [Fact]
    public async Task RegisterAsync_StoresCanonicalAddressAndDigestFromOneCreateCall()
    {
        User? saved = null;
        EmailVerificationToken? savedToken = null;
        _users.When(u => u.RegisterWithTenantAsync(Arg.Any<User>(), Arg.Any<EmailVerificationToken>(), Arg.Any<CancellationToken>()))
            .Do(ci =>
            {
                saved = ci.Arg<User>();
                savedToken = ci.Arg<EmailVerificationToken>();
                // The repository assigns the ids on commit; the service reads them afterwards.
                typeof(User).GetProperty(nameof(User.Id))!.SetValue(saved, 42);
                savedToken!.UserId = 42;
            });

        var result = await CreateSut().RegisterAsync(new RegisterRequest { Email = RawEmail, Password = "a-long-enough-password" });

        Assert.True(result.IsSuccess);
        _blind.Received(1).Create(RawEmail);
        Assert.NotNull(saved);
        Assert.Equal(CanonicalEmail, saved!.Email);
        Assert.Equal([1, 2, 3], saved.EmailLookupHash);
        Assert.False(saved.IsEmailVerified);
        Assert.Equal(AuthLimits.UserRole, saved.Role);

        // The username is a generated placeholder, never the address.
        Assert.StartsWith("reg-", saved.Username);
        Assert.DoesNotContain("@", saved.Username);

        // Only the digest persists, and it is the digest of exactly the raw value that the
        // link in the sent body carries: raw on the wire, hash at rest.
        Assert.NotNull(savedToken);
        var sentArgs = _email.ReceivedCalls().Single(c => c.GetMethodInfo().Name == "SendAsync").GetArguments();
        var raw = ExtractTokenFromLink((string)sentArgs[2]);
        Assert.Equal(EmailTokenService.Hash(raw), savedToken!.TokenHash);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, savedToken.CreatedAtUtc);
        Assert.Equal(_clock.GetUtcNow().AddMinutes(15).UtcDateTime, savedToken.ExpiresAtUtc);
    }

    [Fact]
    public async Task RegisterAsync_ExistingAccountPreChecked_InsertsNothingAndSendsNoMail()
    {
        // The pre-check path: the lookup finds the account, so no insert is attempted at all
        // (and the unique index is never reached, which is what keeps EF Core's error log and
        // its digest out of the output).
        _users.GetByLookupHashAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>())
            .Returns(new User { Id = 5, Username = "reg-existing" });

        var result = await CreateSut().RegisterAsync(new RegisterRequest { Email = RawEmail, Password = "a-long-enough-password" });

        Assert.True(result.IsSuccess);
        Assert.Equal(AuthService.PendingVerificationMessage, result.Value.Message);
        await _users.DidNotReceive()
            .RegisterWithTenantAsync(Arg.Any<User>(), Arg.Any<EmailVerificationToken>(), Arg.Any<CancellationToken>());
        await _email.DidNotReceiveWithAnyArgs().SendAsync(default, default, default);
    }

    [Fact]
    public async Task RegisterAsync_BuildsTheLinkFromTheConfiguredUrlOnly()
    {
        var probe = await CreateSut().RegisterAsync(new RegisterRequest { Email = RawEmail, Password = "a-long-enough-password" });
        Assert.True(probe.IsSuccess);

        var sentArgs = _email.ReceivedCalls().Single(c => c.GetMethodInfo().Name == "SendAsync").GetArguments();
        Assert.Equal(CanonicalEmail, sentArgs[0]);
        Assert.Equal("Verify your email address", sentArgs[1]);
        var body = (string)sentArgs[2];
        Assert.Contains("https://cv.example.invalid/verify-email?token=", body);
        Assert.Contains("expires in 15 minutes", body);
    }

    [Fact]
    public async Task RegisterAsync_DuplicateAddress_AnswersIdenticallyAndSendsNoMail()
    {
        _users.RegisterWithTenantAsync(Arg.Any<User>(), Arg.Any<EmailVerificationToken>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new UniqueConstraintViolationException("dup", new Exception()));

        var result = await CreateSut().RegisterAsync(new RegisterRequest { Email = RawEmail, Password = "a-long-enough-password" });

        Assert.True(result.IsSuccess);
        Assert.Equal(AuthService.PendingVerificationMessage, result.Value.Message);
        await _email.DidNotReceiveWithAnyArgs().SendAsync(default, default, default);
    }

    [Fact]
    public async Task RegisterAsync_DeliveryFailure_StillAnswersPendingAndLeaksNothing()
    {
        _email.SendAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("535 auth failed for " + CanonicalEmail));

        var result = await CreateSut().RegisterAsync(new RegisterRequest { Email = RawEmail, Password = "a-long-enough-password" });

        Assert.True(result.IsSuccess);
        Assert.Equal(AuthService.PendingVerificationMessage, result.Value.Message);
        // Neither the address nor any token text appears in the response body.
        Assert.DoesNotContain(CanonicalEmail, result.Value.Message);
        Assert.DoesNotContain("token", result.Value.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ---- verify ----

    [Fact]
    public async Task VerifyAsync_ConsumesAndFlagsInOneSave()
    {
        var issued = new EmailTokenService(_clock).Issue(TimeSpan.FromMinutes(15));
        var row = new EmailVerificationToken
        {
            Id = 7,
            UserId = 3,
            TokenHash = issued.Hash,
            CreatedAtUtc = _clock.GetUtcNow().UtcDateTime,
            ExpiresAtUtc = _clock.GetUtcNow().AddMinutes(15).UtcDateTime,
        };
        var user = new User { Id = 3, Username = "reg-x", IsEmailVerified = false };

        _verificationTokens.FindRedeemableAsync(issued.Hash, _clock.GetUtcNow().UtcDateTime, Arg.Any<CancellationToken>())
            .Returns(row);
        _verificationTokens.GetUnusedForUserAsync(3, Arg.Any<CancellationToken>())
            .Returns(new List<EmailVerificationToken> { row, new() { Id = 8, UserId = 3, TokenHash = "other", CreatedAtUtc = row.CreatedAtUtc, ExpiresAtUtc = row.ExpiresAtUtc } });
        _users.FindAsync(3, Arg.Any<CancellationToken>()).Returns(user);

        var result = await CreateSut().VerifyEmailAsync(issued.Raw);

        Assert.True(result.IsSuccess);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, row.UsedAtUtc);
        Assert.True(user.IsEmailVerified);
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task VerifyAsync_RetiresSupersededTokensOfTheSameAccount()
    {
        var issued = new EmailTokenService(_clock).Issue(TimeSpan.FromMinutes(15));
        var presented = new EmailVerificationToken
        {
            UserId = 3,
            TokenHash = issued.Hash,
            CreatedAtUtc = _clock.GetUtcNow().UtcDateTime,
            ExpiresAtUtc = _clock.GetUtcNow().AddMinutes(15).UtcDateTime,
        };
        var superseded = new EmailVerificationToken
        {
            UserId = 3,
            TokenHash = "older-digest",
            CreatedAtUtc = _clock.GetUtcNow().AddMinutes(-5).UtcDateTime,
            ExpiresAtUtc = _clock.GetUtcNow().AddMinutes(10).UtcDateTime,
        };
        var user = new User { Id = 3, Username = "reg-x", IsEmailVerified = false };

        _verificationTokens.FindRedeemableAsync(Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(presented);
        _verificationTokens.GetUnusedForUserAsync(3, Arg.Any<CancellationToken>())
            .Returns(new List<EmailVerificationToken> { presented, superseded });
        _users.FindAsync(3, Arg.Any<CancellationToken>()).Returns(user);

        await CreateSut().VerifyEmailAsync(issued.Raw);

        Assert.NotNull(presented.UsedAtUtc);
        Assert.NotNull(superseded.UsedAtUtc);
    }

    [Fact]
    public async Task VerifyAsync_UsedExpiredOrUnknown_ShareOneFailure()
    {
        // The repository collapses all three states into null; the caller must not re-split them.
        _verificationTokens.FindRedeemableAsync(Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns((EmailVerificationToken?)null);

        var sut = CreateSut();
        var first = await sut.VerifyEmailAsync("token-a");
        var second = await sut.VerifyEmailAsync("token-b");

        Assert.False(first.IsSuccess);
        Assert.Equal(FailureKind.Validation, first.Failure.Kind);
        Assert.Equal(first.Failure.Message, second.Failure.Message);
        await _unitOfWork.DidNotReceiveWithAnyArgs().SaveChangesAsync();
    }

    // ---- resend ----

    [Fact]
    public async Task ResendAsync_UnknownAddress_AnswersLikeRegistrationAndSendsNothing()
    {
        _users.GetByLookupHashAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>()).Returns((User?)null);

        var result = await CreateSut().ResendVerificationAsync(new ResendRequest { Email = RawEmail });

        Assert.True(result.IsSuccess);
        Assert.Equal(AuthService.PendingResendMessage, result.Value.Message);
        await _email.DidNotReceiveWithAnyArgs().SendAsync(default, default, default);
    }

    [Fact]
    public async Task ResendAsync_WithinAccountCooldown_SendsNoMail()
    {
        var user = new User { Id = 9, Email = CanonicalEmail, IsEmailVerified = false };
        _users.GetByLookupHashAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>()).Returns(user);
        _verificationTokens.LastIssuedAtAsync(9, Arg.Any<CancellationToken>())
            .Returns(_clock.GetUtcNow().AddSeconds(-30).UtcDateTime); // inside the 60s window

        var result = await CreateSut().ResendVerificationAsync(new ResendRequest { Email = RawEmail });

        Assert.True(result.IsSuccess);
        await _email.DidNotReceiveWithAnyArgs().SendAsync(default, default, default);
        _verificationTokens.DidNotReceiveWithAnyArgs().Add(Arg.Any<EmailVerificationToken>());
    }

    [Fact]
    public async Task ResendAsync_OutsideCooldown_IssuesFreshTokenAndSends()
    {
        var user = new User { Id = 9, Email = CanonicalEmail, IsEmailVerified = false };
        _users.GetByLookupHashAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>()).Returns(user);
        _verificationTokens.LastIssuedAtAsync(9, Arg.Any<CancellationToken>())
            .Returns(_clock.GetUtcNow().AddMinutes(-10).UtcDateTime); // outside the window

        var result = await CreateSut().ResendVerificationAsync(new ResendRequest { Email = RawEmail });

        Assert.True(result.IsSuccess);
        _verificationTokens.Received(1).Add(Arg.Is<EmailVerificationToken>(t => t.UserId == 9 && t.UsedAtUtc == null));
        await _email.Received(1).SendAsync(CanonicalEmail, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResendAsync_VerifiedAccount_SendsNothingAndAnswersTheSame()
    {
        var user = new User { Id = 9, Email = CanonicalEmail, IsEmailVerified = true };
        _users.GetByLookupHashAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>()).Returns(user);

        var result = await CreateSut().ResendVerificationAsync(new ResendRequest { Email = RawEmail });

        Assert.True(result.IsSuccess);
        Assert.Equal(AuthService.PendingResendMessage, result.Value.Message);
        await _email.DidNotReceiveWithAnyArgs().SendAsync(default, default, default);
    }

    private static string ExtractTokenFromLink(string body)
    {
        var marker = "?token=";
        var start = body.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        var end = body.IndexOfAny(['\n', '\r', ' '], start);
        return (end < 0 ? body[start..] : body[start..end]).Trim();
    }
}
