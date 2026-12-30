using System.IdentityModel.Tokens.Jwt;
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

public sealed class AuthServiceTests
{

    private readonly IUserRepository _users = Substitute.For<IUserRepository>();
    private readonly IRefreshTokenRepository _refreshTokens = Substitute.For<IRefreshTokenRepository>();
    private readonly ITokenProvider _tokens = Substitute.For<ITokenProvider>();
    private readonly IRefreshTokenGenerator _refreshGenerator = Substitute.For<IRefreshTokenGenerator>();
    private readonly IPasswordHasher<User> _hasher = Substitute.For<IPasswordHasher<User>>();
    private readonly TimeProvider _clock = new FixedTimeProvider(new DateTimeOffset(2025, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly IEmailBlindIndex _blind = Substitute.For<IEmailBlindIndex>();
    private readonly IAccountJobQueue _jobs = Substitute.For<IAccountJobQueue>();
    private readonly IEmailVerificationTokenRepository _verificationTokens = Substitute.For<IEmailVerificationTokenRepository>();

    private readonly IPasswordResetTokenRepository _resetTokens = Substitute.For<IPasswordResetTokenRepository>();

    private readonly AuthOptions _auth = new();

    /// What the store answers when a login asks to begin its session.
    private bool _sessionStarts = true;

    private AuthService CreateSut()
    {
        _blind.ForLookup(FixtureEmail).Returns(KnownDigest);
        _users.TryStartSessionAsync(default, default!, default, default!).ReturnsForAnyArgs(_sessionStarts);
        return new(
            _users, _refreshTokens, _tokens, _refreshGenerator, _hasher, _clock,
            _blind, _jobs, _verificationTokens, _resetTokens,
            Microsoft.Extensions.Options.Options.Create(_auth),
            new DummyPasswordHash("dummy-hash"));
    }

    private static readonly AccessTokenResponse Token = new("token", DateTime.UtcNow.AddHours(1));

    private const string FixtureEmail = "known@example.test";
    private static readonly byte[] KnownDigest = [1, 2, 3];

    private User ActiveUser(string passwordHash) => new()
    {
        Id = 1,
        Email = FixtureEmail,
        EmailLookupHash = KnownDigest,
        PasswordHash = passwordHash,
        IsActive = true,
        IsEmailVerified = true
    };

    [Fact]
    public async Task LoginAsync_UnknownAddressWrongPasswordUnverifiedDeactivated_AllFailIdentically()
    {
        // Four different causes; the failure is indistinguishable in kind and message, because
        // the response is the oracle an attacker reads.
        _users.GetByLookupHashAsync(Arg.Is<byte[]>(d => d == KnownDigest), Arg.Any<CancellationToken>())
            .Returns(ActiveUser("hash"));
        _blind.ForLookup("nobody@example.test").Returns(new byte[] { 9, 9, 9 });
        _users.GetByLookupHashAsync(Arg.Is<byte[]>(d => d.SequenceEqual(new byte[] { 9, 9, 9 })), Arg.Any<CancellationToken>())
            .Returns((User?)null);

        var unverified = ActiveUser("hash");
        unverified.Id = 2;
        unverified.Email = "fresh@example.test";
        unverified.EmailLookupHash = new byte[] { 5, 5, 5 };
        unverified.IsEmailVerified = false;
        _users.GetByLookupHashAsync(Arg.Is<byte[]>(d => d.SequenceEqual(new byte[] { 5, 5, 5 })), Arg.Any<CancellationToken>()).Returns(unverified);
        _blind.ForLookup("fresh@example.test").Returns(new byte[] { 5, 5, 5 });

        var deactivated = ActiveUser("hash");
        deactivated.Id = 3;
        deactivated.Email = "frozen@example.test";
        deactivated.EmailLookupHash = new byte[] { 7, 7, 7 };
        deactivated.IsActive = false;
        _users.GetByLookupHashAsync(Arg.Is<byte[]>(d => d.SequenceEqual(new byte[] { 7, 7, 7 })), Arg.Any<CancellationToken>()).Returns(deactivated);
        _blind.ForLookup("frozen@example.test").Returns(new byte[] { 7, 7, 7 });

        _hasher.VerifyHashedPassword(Arg.Any<User>(), "hash", "wrong-password").Returns(PasswordVerificationResult.Failed);
        // The state-gated accounts authenticate successfully: only the state check separates
        // them from a session, so this exercises that check, not the password branch.
        _hasher.VerifyHashedPassword(Arg.Any<User>(), "hash", "whatever-password").Returns(PasswordVerificationResult.Success);

        var s1 = CreateSut();

        var unknown = await s1.LoginAsync(new LoginRequest { Email = "nobody@example.test", Password = "whatever-password" });
        var wrong = await s1.LoginAsync(new LoginRequest { Email = FixtureEmail, Password = "wrong-password" });
        var frozen = await s1.LoginAsync(new LoginRequest { Email = "frozen@example.test", Password = "whatever-password" });
        var fresh = await s1.LoginAsync(new LoginRequest { Email = "fresh@example.test", Password = "whatever-password" });

        foreach (var result in new[] { unknown, wrong, frozen, fresh })
        {
            Assert.False(result.IsSuccess);
            Assert.Equal(FailureKind.Unauthorized, result.Failure.Kind);
            Assert.Equal(unknown.Failure.Message, result.Failure.Message);
        }

        // One derivation per login, whichever branch answered: four logins, four verify calls.
        // (The miss path's dummy derivation counts exactly like a real one; that is the point.)
        Assert.Equal(4, VerifyCallCount());

        _tokens.DidNotReceive().IssueToken(Arg.Any<User>());
    }

    [Fact]
    public async Task LoginAsync_SeamRejectsAddress_PaysOneDummyDerivation_AndFailsTheSame()
    {
        // An address the blind-index seam refuses (malformed) must not skip the work: it pays the
        // same dummy derivation an unknown address pays and answers the same failure, so the
        // malformed-versus-well-formed split leaks nothing on the clock or in the response.
        _blind.ForLookup("not-even-an-address").Throws(new ArgumentException("bad address"));

        var sut = CreateSut();
        var rejected = await sut.LoginAsync(
            new LoginRequest { Email = "not-even-an-address", Password = "whatever-password" });

        Assert.False(rejected.IsSuccess);
        Assert.Equal(FailureKind.Unauthorized, rejected.Failure.Kind);
        Assert.Equal(1, VerifyCallCount());
        // The store was never consulted for a digest that was never computed.
        await _users.DidNotReceive().GetByLookupHashAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>());

        // And the answer is the same one the unknown address gets.
        var unknown = await sut.LoginAsync(
            new LoginRequest { Email = "nobody@example.test", Password = "whatever-password" });
        Assert.Equal(unknown.Failure.Message, rejected.Failure.Message);
    }

    [Fact]
    public async Task DeactivateAsync_DelegatesTheAtomicSweep_AndSucceeds()
    {
        var sut = CreateSut();
        var result = await sut.DeactivateAsync(1);

        Assert.True(result.IsSuccess);
        await _users.Received(1).DeactivateWithRevocationAsync(
            1, Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReactivateAsync_VerifiedDeactivatedAccount_IsReopenedOnce_IssuesNoSession()
    {
        var dormant = ActiveUser("hash");
        dormant.IsActive = false;
        _users.ReactivateAsync(1, Arg.Any<CancellationToken>()).Returns(true);
        _users.GetByLookupHashAsync(KnownDigest, Arg.Any<CancellationToken>()).Returns(dormant);
        _hasher.VerifyHashedPassword(dormant, "hash", "correct-password")
            .Returns(PasswordVerificationResult.Success);

        var result = await CreateSut().ReactivateAsync(
            new LoginRequest { Email = FixtureEmail, Password = "correct-password" });

        Assert.True(result.IsSuccess);
        await _users.Received(1).ReactivateAsync(1, Arg.Any<CancellationToken>());
        _tokens.DidNotReceive().IssueToken(Arg.Any<User>());
        Assert.Equal(1, VerifyCallCount());
    }

    [Fact]
    public async Task ReactivateAsync_UnknownAddressWrongPasswordActiveUnverified_AllFailTheSame()
    {
        var active = ActiveUser("hash");
        _users.GetByLookupHashAsync(KnownDigest, Arg.Any<CancellationToken>()).Returns(active);
        _hasher.VerifyHashedPassword(active, "hash", "wrong-password")
            .Returns(PasswordVerificationResult.Failed);
        _hasher.VerifyHashedPassword(active, "hash", "correct-password")
            .Returns(PasswordVerificationResult.Success);

        var unverified = ActiveUser("hash");
        unverified.IsEmailVerified = false;
        unverified.EmailLookupHash = new byte[] { 5, 5, 5 };
        _users.GetByLookupHashAsync(Arg.Is<byte[]>(d => d.SequenceEqual(new byte[] { 5, 5, 5 })),
            Arg.Any<CancellationToken>()).Returns(unverified);
        _blind.ForLookup("fresh@example.test").Returns(new byte[] { 5, 5, 5 });

        var unknownDigest = new byte[] { 9, 9, 9 };
        _users.GetByLookupHashAsync(Arg.Is<byte[]>(d => d.SequenceEqual(unknownDigest)),
            Arg.Any<CancellationToken>()).Returns((User?)null);
        _blind.ForLookup("nobody@example.test").Returns(unknownDigest);

        var sut = CreateSut();
        var unknown = await sut.ReactivateAsync(
            new LoginRequest { Email = "nobody@example.test", Password = "whatever-password" });
        var wrong = await sut.ReactivateAsync(
            new LoginRequest { Email = FixtureEmail, Password = "wrong-password" });
        var open = await sut.ReactivateAsync(
            new LoginRequest { Email = FixtureEmail, Password = "correct-password" });
        var fresh = await sut.ReactivateAsync(
            new LoginRequest { Email = "fresh@example.test", Password = "whatever-password" });

        foreach (var result in new[] { unknown, wrong, open, fresh })
        {
            Assert.False(result.IsSuccess);
            Assert.Equal(FailureKind.Unauthorized, result.Failure.Kind);
            Assert.Equal(unknown.Failure.Message, result.Failure.Message);
        }

        // Four calls, one derivation each, active account written nothing.
        Assert.Equal(4, VerifyCallCount());
        await _users.DidNotReceiveWithAnyArgs().ReactivateAsync(default);
        _tokens.DidNotReceive().IssueToken(Arg.Any<User>());
    }

    [Fact]
    public async Task CloseAccountAsync_WrongPassword_ChangesNothing()
    {
        var user = ActiveUser("hash");
        user.TenantId = 4;
        _users.FindAsync(1, Arg.Any<CancellationToken>()).Returns(user);
        _hasher.VerifyHashedPassword(user, "hash", "wrong-password")
            .Returns(PasswordVerificationResult.Failed);

        var result = await CreateSut().CloseAccountAsync(1, "wrong-password");

        Assert.False(result.IsSuccess);
        Assert.Equal(FailureKind.Validation, result.Failure.Kind);
        Assert.Equal("Account closure requires the account's current password.", result.Failure.Message);
        await _users.DidNotReceive().CloseWithTenantAsync(
            Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CloseAccountAsync_CorrectPassword_DelegatesOneAtomicClose()
    {
        var user = ActiveUser("hash");
        user.TenantId = 4;
        _users.FindAsync(1, Arg.Any<CancellationToken>()).Returns(user);
        _hasher.VerifyHashedPassword(user, "hash", "correct-password")
            .Returns(PasswordVerificationResult.Success);

        var result = await CreateSut().CloseAccountAsync(1, "correct-password");

        Assert.True(result.IsSuccess);
        await _users.Received(1).CloseWithTenantAsync(
            1, 4, Arg.Any<CancellationToken>());
    }

    private int VerifyCallCount()
        => _hasher.ReceivedCalls()
            .Count(c => c.GetMethodInfo().Name == nameof(IPasswordHasher<User>.VerifyHashedPassword));

    [Fact]
    public async Task LoginAsync_RehashNeededOnRefusedAccount_DoesNotRehash()
    {
        // An unverified and an inactive account whose credentials check out but need a rehash
        // must never reach the re-derivation: a refused login writes nothing.
        var unverified = ActiveUser("old-hash");
        unverified.IsEmailVerified = false;
        var inactive = ActiveUser("old-hash");
        inactive.IsActive = false;

        _users.GetByLookupHashAsync(KnownDigest, Arg.Any<CancellationToken>()).Returns(unverified);
        _hasher.VerifyHashedPassword(unverified, "old-hash", "correct-password")
            .Returns(PasswordVerificationResult.SuccessRehashNeeded);

        var s1 = CreateSut();
        var first = await s1.LoginAsync(new LoginRequest { Email = FixtureEmail, Password = "correct-password" });
        Assert.False(first.IsSuccess);
        _hasher.DidNotReceive().HashPassword(Arg.Any<User>(), "correct-password");
        Assert.Equal("old-hash", unverified.PasswordHash.Value);

        _users.GetByLookupHashAsync(KnownDigest, Arg.Any<CancellationToken>()).Returns(inactive);
        _hasher.VerifyHashedPassword(inactive, "old-hash", "correct-password")
            .Returns(PasswordVerificationResult.SuccessRehashNeeded);

        var second = await s1.LoginAsync(new LoginRequest { Email = FixtureEmail, Password = "correct-password" });
        Assert.False(second.IsSuccess);
        _hasher.DidNotReceive().HashPassword(Arg.Any<User>(), "correct-password");
        Assert.Equal("old-hash", inactive.PasswordHash.Value);
    }

    [Fact]
    public async Task LoginAsync_UnknownAddress_PaysOneDummyDerivation()
    {
        // The miss path costs one password derivation against the startup dummy: an attacker
        // with a stopwatch cannot tell an unknown address from a known one.
        _blind.ForLookup("nobody@example.test").Returns(new byte[] { 9, 9, 9 });
        _users.GetByLookupHashAsync(Arg.Is<byte[]>(d => d.SequenceEqual(new byte[] { 9, 9, 9 })), Arg.Any<CancellationToken>())
            .Returns((User?)null);
        _blind.ForLookup("nobody@example.test").Returns(new byte[] { 9, 9, 9 });
        var s2 = CreateSut();

        await s2.LoginAsync(new LoginRequest { Email = "nobody@example.test", Password = "whatever-password" });

        _hasher.Received(1).VerifyHashedPassword(Arg.Is<User>(u => u.Id == 0), "dummy-hash", "whatever-password");
    }

    [Fact]
    public async Task LoginAsync_ActiveUserWithCorrectPassword_ReceivesToken()
    {
        var user = ActiveUser("hash");
        _users.GetByLookupHashAsync(KnownDigest, Arg.Any<CancellationToken>()).Returns(user);
        _hasher.VerifyHashedPassword(user, "hash", "correct-password").Returns(PasswordVerificationResult.Success);
        _tokens.IssueToken(user).Returns(Token);
        _refreshGenerator.Generate().Returns(RefreshMaterial());

        var result = await CreateSut().LoginAsync(new LoginRequest { Email = FixtureEmail, Password = "correct-password" });

        Assert.True(result.IsSuccess);
        Assert.Equal("token", result.Value!.Token);
    }

    [Fact]
    public async Task LoginAsync_StoresARefreshTokenAndReturnsItExactlyOnce()
    {
        var user = ActiveUser("hash");
        _users.GetByLookupHashAsync(KnownDigest, Arg.Any<CancellationToken>()).Returns(user);
        _hasher.VerifyHashedPassword(user, "hash", "correct-password").Returns(PasswordVerificationResult.Success);
        _tokens.IssueToken(user).Returns(Token);
        var material = RefreshMaterial();
        _refreshGenerator.Generate().Returns(material);

        var result = await CreateSut().LoginAsync(new LoginRequest { Email = FixtureEmail, Password = "correct-password" });

        Assert.True(result.IsSuccess);
        Assert.Equal(material.Token, result.Value!.RefreshToken);
        Assert.Equal(material.ExpiresAtUtc, result.Value!.RefreshExpiresAtUtc);

        // Only the digest may be persisted, bound to the account that just logged in.
        await _users.ReceivedWithAnyArgs(1).TryStartSessionAsync(default, default!, default, default!);
        await _users.Received(1).TryStartSessionAsync(user.Id, "hash", null, Arg.Is<RefreshToken>(t =>
            t.UserId == user.Id && t.TokenHash == material.TokenHash && t.ExpiresAtUtc == material.ExpiresAtUtc
            && t.SessionStartedAtUtc == material.CreatedAtUtc), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LoginAsync_EndsTheReplacedSession_OnlyAfterTheNewOneIsStored()
    {
        var user = ActiveUser("hash");
        _users.GetByLookupHashAsync(KnownDigest, Arg.Any<CancellationToken>()).Returns(user);
        _hasher.VerifyHashedPassword(user, "hash", "correct-password").Returns(PasswordVerificationResult.Success);
        _tokens.IssueToken(user).Returns(Token);
        _refreshGenerator.Generate().Returns(RefreshMaterial());
        _refreshGenerator.Hash("old-token").Returns("old-hash");
        _refreshTokens.FindByHashAsync("old-hash", Arg.Any<CancellationToken>()).Returns(StoredToken(userId: 7));

        var result = await CreateSut().LoginAsync(
            new LoginRequest { Email = FixtureEmail, Password = "correct-password" }, "old-token");

        // Revoked under the account that owns it, not the one logging in; and a fault in between can
        // leave a spare session behind, never no session at all.
        Assert.True(result.IsSuccess);
        Received.InOrder(() =>
        {
            _users.TryStartSessionAsync(user.Id, "hash", null, Arg.Any<RefreshToken>(), Arg.Any<CancellationToken>());
            _refreshTokens.TryRevokeByHashForUserAsync("old-hash", 7, Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task LoginAsync_WhosePasswordWasReplacedMeanwhile_FailsLikeAnyOther_AndEndsNoSession()
    {
        var user = ActiveUser("hash");
        _users.GetByLookupHashAsync(KnownDigest, Arg.Any<CancellationToken>()).Returns(user);
        _hasher.VerifyHashedPassword(user, "hash", "correct-password").Returns(PasswordVerificationResult.Success);
        _refreshGenerator.Generate().Returns(RefreshMaterial());
        _sessionStarts = false;
        var sut = CreateSut();

        var overtaken = await sut.LoginAsync(new LoginRequest { Email = FixtureEmail, Password = "correct-password" }, "old-token");
        var wrong = await sut.LoginAsync(new LoginRequest { Email = FixtureEmail, Password = "wrong-password" });

        Assert.Equal((wrong.Failure.Kind, wrong.Failure.Message), (overtaken.Failure.Kind, overtaken.Failure.Message));
        Assert.Empty(_refreshTokens.ReceivedCalls());
        _tokens.DidNotReceive().IssueToken(Arg.Any<User>());
    }

    [Fact]
    public async Task ReactivateAsync_WithAnOutdatedHash_LeavesItToTheNextLogin()
    {
        // A hash written here could undo a reset that finished while the password was being checked.
        var dormant = ActiveUser("old-format");
        dormant.IsActive = false;
        _users.ReactivateAsync(1, Arg.Any<CancellationToken>()).Returns(true);
        _users.GetByLookupHashAsync(KnownDigest, Arg.Any<CancellationToken>()).Returns(dormant);
        _hasher.VerifyHashedPassword(dormant, "old-format", "correct-password").Returns(PasswordVerificationResult.SuccessRehashNeeded);

        var result = await CreateSut().ReactivateAsync(new LoginRequest { Email = FixtureEmail, Password = "correct-password" });

        Assert.True(result.IsSuccess);
        _hasher.DidNotReceiveWithAnyArgs().HashPassword(default!, default!);
    }

    [Fact]
    public async Task ResetPasswordAsync_HandsTheStoreTheDigestAndTheNewHash()
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        _resetTokens.FindAccountAsync(EmailTokenService.Hash("raw"), now, Arg.Any<CancellationToken>()).Returns(1);
        _hasher.HashPassword(Arg.Any<User>(), "a-new-password").Returns("new-hash");
        _users.TryResetPasswordAsync(1, EmailTokenService.Hash("raw"), "new-hash", now, Arg.Any<CancellationToken>()).Returns(true);

        var result = await CreateSut().ResetPasswordAsync(new ResetPasswordRequest { Token = "raw", NewPassword = "a-new-password" });

        Assert.True(result.IsSuccess);
        _tokens.DidNotReceive().IssueToken(Arg.Any<User>());
    }

    [Fact]
    public async Task ResetPasswordAsync_UnknownTokenOrOneSpentMeanwhile_FailTheSame()
    {
        var sut = CreateSut();

        var unknown = await sut.ResetPasswordAsync(new ResetPasswordRequest { Token = "unknown", NewPassword = "a-new-password" });
        // A guess costs no derivation, or the route would be a cheap way to load the CPUs.
        _hasher.DidNotReceiveWithAnyArgs().HashPassword(default!, default!);

        _resetTokens.FindAccountAsync(EmailTokenService.Hash("spent"), Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(1);
        var spent = await sut.ResetPasswordAsync(new ResetPasswordRequest { Token = "spent", NewPassword = "a-new-password" });

        Assert.Equal(FailureKind.Validation, unknown.Failure.Kind);
        Assert.Equal((unknown.Failure.Kind, unknown.Failure.Message), (spent.Failure.Kind, spent.Failure.Message));
    }

    [Fact]
    public async Task ChangePasswordAsync_StoresTheNewHashAndReturnsTheNewSession()
    {
        var user = ActiveUser("hash");
        var material = RefreshMaterial();
        _users.FindAsync(1, Arg.Any<CancellationToken>()).Returns(user);
        _hasher.VerifyHashedPassword(user, "hash", "correct-password").Returns(PasswordVerificationResult.Success);
        _hasher.HashPassword(user, "a-new-password").Returns("new-hash");
        _refreshGenerator.Generate().Returns(material);
        _tokens.IssueToken(user).Returns(Token);
        _users.TryChangePasswordAsync(1, "hash", "new-hash",
            Arg.Is<RefreshToken>(t => t.UserId == 1 && t.TokenHash == material.TokenHash && t.SessionStartedAtUtc == material.CreatedAtUtc),
            _clock.GetUtcNow().UtcDateTime, Arg.Any<CancellationToken>()).Returns(true);

        var result = await CreateSut().ChangePasswordAsync(1,
            new ChangePasswordRequest { CurrentPassword = "correct-password", NewPassword = "a-new-password" });

        Assert.True(result.IsSuccess);
        Assert.Equal(material.Token, result.Value!.RefreshToken);
    }

    [Fact]
    public async Task ChangePasswordAsync_WrongPasswordOrOneReplacedMeanwhile_FailTheSame()
    {
        var user = ActiveUser("hash");
        _users.FindAsync(1, Arg.Any<CancellationToken>()).Returns(user);
        _hasher.VerifyHashedPassword(user, "hash", "correct-password").Returns(PasswordVerificationResult.Success);
        _hasher.HashPassword(user, "a-new-password").Returns("new-hash");
        _refreshGenerator.Generate().Returns(RefreshMaterial());
        var sut = CreateSut();

        var wrong = await sut.ChangePasswordAsync(1, new ChangePasswordRequest { CurrentPassword = "wrong-password", NewPassword = "a-new-password" });
        await _users.DidNotReceiveWithAnyArgs().TryChangePasswordAsync(default, default!, default!, default!, default);
        var overtaken = await sut.ChangePasswordAsync(1, new ChangePasswordRequest { CurrentPassword = "correct-password", NewPassword = "a-new-password" });

        Assert.Equal(FailureKind.Validation, wrong.Failure.Kind);
        Assert.Equal((wrong.Failure.Kind, wrong.Failure.Message), (overtaken.Failure.Kind, overtaken.Failure.Message));
        _tokens.DidNotReceive().IssueToken(Arg.Any<User>());
    }

    private static RefreshTokenMaterial RefreshMaterial()
        => new("raw-token", "stored-hash", CreatedAtUtc, ExpiresAtUtc);

    private static readonly DateTime CreatedAtUtc = new(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime ExpiresAtUtc = CreatedAtUtc.AddDays(7);

    private RefreshToken StoredToken(int userId = 1, DateTime? revokedAtUtc = null, DateTime? sessionStartedAtUtc = null)
        => new()
        {
            Id = 5,
            UserId = userId,
            TokenHash = "stored-hash",
            SessionStartedAtUtc = sessionStartedAtUtc ?? CreatedAtUtc,
            CreatedAtUtc = CreatedAtUtc,
            ExpiresAtUtc = ExpiresAtUtc,
            RevokedAtUtc = revokedAtUtc
        };

    [Fact]
    public async Task RefreshAsync_UnknownToken_IsRefusedWithoutContainment()
    {
        _refreshGenerator.Hash("unknown-token").Returns("unknown-hash");
        _refreshTokens.FindByHashAsync("unknown-hash", Arg.Any<CancellationToken>()).Returns((RefreshToken?)null);

        var result = await CreateSut().RefreshAsync("unknown-token");

        Assert.False(result.IsSuccess);
        Assert.Equal(FailureKind.Unauthorized, result.Failure.Kind);

        // An unknown token is not evidence of theft: the account's other tokens must survive it.
        await _refreshTokens.DidNotReceive().RevokeAllForUserAsync(Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        _tokens.DidNotReceive().IssueToken(Arg.Any<User>());
    }

    [Fact]
    public async Task RefreshAsync_ActiveToken_IsConsumedAndReplacedByANewPair()
    {
        var user = ActiveUser("hash");
        var stored = StoredToken();
        _refreshGenerator.Hash("raw-token").Returns("stored-hash");
        _refreshTokens.FindByHashAsync("stored-hash", Arg.Any<CancellationToken>()).Returns(stored);
        _users.FindAsync(1, Arg.Any<CancellationToken>()).Returns(user);
        var material = RefreshMaterial();
        _refreshGenerator.Generate().Returns(material);
        _refreshTokens
            .TryReplaceAsync("stored-hash", Arg.Any<DateTime>(), Arg.Any<RefreshToken>(), Arg.Any<CancellationToken>())
            .Returns(true);
        _tokens.IssueToken(user).Returns(Token);

        var result = await CreateSut().RefreshAsync("raw-token");

        Assert.True(result.IsSuccess);
        Assert.Equal("token", result.Value!.Token);
        Assert.Equal(material.Token, result.Value!.RefreshToken);

        // The old credential died in the same committed exchange that stored the new one.
        await _refreshTokens.Received(1).TryReplaceAsync(
            "stored-hash",
            Arg.Any<DateTime>(),
            Arg.Is<RefreshToken>(t => t.TokenHash == material.TokenHash && t.UserId == user.Id),
            Arg.Any<CancellationToken>());
        await _refreshTokens.DidNotReceive().RevokeAllForUserAsync(Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RefreshAsync_AlreadyRevokedToken_RevokesTheWholeChain()
    {
        var revoked = StoredToken(revokedAtUtc: CreatedAtUtc.AddMinutes(5));
        _refreshGenerator.Hash("stolen-token").Returns("stored-hash");
        _refreshTokens.FindByHashAsync("stored-hash", Arg.Any<CancellationToken>()).Returns(revoked);

        var result = await CreateSut().RefreshAsync("stolen-token");

        Assert.False(result.IsSuccess);
        Assert.Equal(FailureKind.Unauthorized, result.Failure.Kind);

        // Only the thief can be holding a used token, so the account loses every token it holds.
        await _refreshTokens.Received(1).RevokeAllForUserAsync(revoked.UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        _tokens.DidNotReceive().IssueToken(Arg.Any<User>());
    }

    [Fact]
    public async Task RefreshAsync_ExpiredToken_IsRefusedWithoutContainment()
    {
        var expired = new RefreshToken
        {
            Id = 6,
            UserId = 1,
            TokenHash = "stored-hash",
            SessionStartedAtUtc = CreatedAtUtc.AddDays(-10),
            CreatedAtUtc = CreatedAtUtc.AddDays(-10),
            ExpiresAtUtc = CreatedAtUtc.AddDays(-3)
        };
        _refreshGenerator.Hash("old-token").Returns("stored-hash");
        _refreshTokens.FindByHashAsync("stored-hash", Arg.Any<CancellationToken>()).Returns(expired);

        var result = await CreateSut().RefreshAsync("old-token");

        Assert.False(result.IsSuccess);
        Assert.Equal(FailureKind.Unauthorized, result.Failure.Kind);

        // Expiry is abandonment, not theft: the account's other tokens survive it.
        await _refreshTokens.DidNotReceive().RevokeAllForUserAsync(Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        _tokens.DidNotReceive().IssueToken(Arg.Any<User>());
    }

    [Fact]
    public async Task RefreshAsync_AtTheSessionCap_IsRefusedWithoutContainment()
    {
        // Everything else would let this refresh through: a live account, an exchange that works and
        // a credential with a week left. Only its login, exactly 30 days ago, ends it.
        var user = ActiveUser("hash");
        var capped = StoredToken(sessionStartedAtUtc: CreatedAtUtc.AddDays(-AuthLimits.DefaultSessionLifetimeDays));
        _refreshGenerator.Hash("raw-token").Returns("stored-hash");
        _refreshTokens.FindByHashAsync("stored-hash", Arg.Any<CancellationToken>()).Returns(capped);
        _users.FindAsync(1, Arg.Any<CancellationToken>()).Returns(user);
        _refreshGenerator.Generate().Returns(RefreshMaterial());
        _refreshTokens
            .TryReplaceAsync("stored-hash", Arg.Any<DateTime>(), Arg.Any<RefreshToken>(), Arg.Any<CancellationToken>())
            .Returns(true);
        _tokens.IssueToken(user).Returns(Token);

        var result = await CreateSut().RefreshAsync("raw-token");

        Assert.False(result.IsSuccess);
        Assert.Equal(FailureKind.Unauthorized, result.Failure.Kind);

        await _refreshTokens.DidNotReceive().TryReplaceAsync(Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<RefreshToken>(), Arg.Any<CancellationToken>());
        await _refreshTokens.DidNotReceive().RevokeAllForUserAsync(Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        _tokens.DidNotReceive().IssueToken(Arg.Any<User>());
    }

    [Fact]
    public async Task RefreshAsync_NearTheSessionCap_KeepsTheLoginTimeAndStopsAtTheCap()
    {
        var user = ActiveUser("hash");
        var startedAtUtc = CreatedAtUtc.AddDays(-28);
        var capAtUtc = CreatedAtUtc.AddDays(2);
        _refreshGenerator.Hash("raw-token").Returns("stored-hash");
        _refreshTokens.FindByHashAsync("stored-hash", Arg.Any<CancellationToken>())
            .Returns(StoredToken(sessionStartedAtUtc: startedAtUtc));
        _users.FindAsync(1, Arg.Any<CancellationToken>()).Returns(user);
        _refreshGenerator.Generate().Returns(RefreshMaterial());
        _refreshTokens
            .TryReplaceAsync("stored-hash", Arg.Any<DateTime>(), Arg.Any<RefreshToken>(), Arg.Any<CancellationToken>())
            .Returns(true);
        _tokens.IssueToken(user).Returns(Token);

        var result = await CreateSut().RefreshAsync("raw-token");

        Assert.True(result.IsSuccess);
        Assert.Equal(capAtUtc, result.Value!.RefreshExpiresAtUtc);
        Assert.Equal(TimeSpan.FromDays(2), result.Value!.RefreshLifetime);
        await _refreshTokens.Received(1).TryReplaceAsync(
            "stored-hash",
            Arg.Any<DateTime>(),
            Arg.Is<RefreshToken>(t => t.SessionStartedAtUtc == startedAtUtc && t.ExpiresAtUtc == capAtUtc),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RefreshAsync_RevokedTokenPastTheSessionCap_StillRevokesTheWholeChain()
    {
        // The cap must not become a way to replay quietly: a used token is theft-shaped at any age.
        _refreshGenerator.Hash("stolen-token").Returns("stored-hash");
        _refreshTokens.FindByHashAsync("stored-hash", Arg.Any<CancellationToken>()).Returns(StoredToken(
            revokedAtUtc: CreatedAtUtc.AddMinutes(-5), sessionStartedAtUtc: CreatedAtUtc.AddDays(-40)));

        var result = await CreateSut().RefreshAsync("stolen-token");

        Assert.False(result.IsSuccess);
        await _refreshTokens.Received(1).RevokeAllForUserAsync(1, Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RefreshAsync_DeactivatedAccount_IsRefused()
    {
        var user = new User { Id = 1, IsActive = false };
        _refreshGenerator.Hash("raw-token").Returns("stored-hash");
        _refreshTokens.FindByHashAsync("stored-hash", Arg.Any<CancellationToken>()).Returns(StoredToken());
        _users.FindAsync(1, Arg.Any<CancellationToken>()).Returns(user);

        var result = await CreateSut().RefreshAsync("raw-token");

        Assert.False(result.IsSuccess);
        Assert.Equal(FailureKind.Unauthorized, result.Failure.Kind);

        // Refused before the exchange: deactivation has already revoked the account's tokens, so
        // a dead account cannot mint a session or a fresh credential.
        await _refreshTokens.DidNotReceive().TryReplaceAsync(Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<RefreshToken>(), Arg.Any<CancellationToken>());
        _tokens.DidNotReceive().IssueToken(Arg.Any<User>());
    }

    [Fact]
    public async Task RefreshAsync_AnotherRequestConsumedTheTokenFirst_TriggersContainment()
    {
        // With the grace off, losing the race is a replay. With it on, the loser is judged like any
        // other just-rotated token, which the integration tier drives against real row locks.
        _auth.RefreshGraceSeconds = 0;
        _refreshGenerator.Hash("raced-token").Returns("stored-hash");
        _refreshTokens.FindByHashAsync("stored-hash", Arg.Any<CancellationToken>())
            .Returns(StoredToken(), RotatedToken(secondsAgo: 0));
        _users.FindAsync(1, Arg.Any<CancellationToken>()).Returns(ActiveUser("hash"));
        _refreshGenerator.Generate().Returns(RefreshMaterial());
        // The serialized exchange reports that this call was not the one that consumed the token.
        _refreshTokens
            .TryReplaceAsync("stored-hash", Arg.Any<DateTime>(), Arg.Any<RefreshToken>(), Arg.Any<CancellationToken>())
            .Returns(false);

        var result = await CreateSut().RefreshAsync("raced-token");

        Assert.False(result.IsSuccess);
        Assert.Equal(FailureKind.Unauthorized, result.Failure.Kind);

        // Two presentations of one token means the credential leaked: kill the chain.
        await _refreshTokens.Received(1).RevokeAllForUserAsync(1, Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        _tokens.DidNotReceive().IssueToken(Arg.Any<User>());
    }

    // ---- the grace after a rotation ----

    private RefreshToken RotatedToken(double secondsAgo, DateTime? sessionStartedAtUtc = null)
    {
        var token = StoredToken(revokedAtUtc: CreatedAtUtc.AddSeconds(-secondsAgo), sessionStartedAtUtc: sessionStartedAtUtc);
        token.ReplacedByTokenHash = "replacement-hash";
        return token;
    }

    /// Everything the grace needs except what the test takes away: a live account, a generator that
    /// works and a repository that grants the claim.
    private void ArrangeGrace(RefreshToken? presented, GraceOutcome outcome = GraceOutcome.Granted, User? user = null)
    {
        _refreshGenerator.Hash("raw-token").Returns("stored-hash");
        _refreshTokens.FindByHashAsync("stored-hash", Arg.Any<CancellationToken>()).Returns(presented);
        _users.FindAsync(1, Arg.Any<CancellationToken>()).Returns(user ?? ActiveUser("hash"));
        _refreshGenerator.Generate().Returns(new RefreshTokenMaterial("new-raw", "new-hash", CreatedAtUtc, ExpiresAtUtc));
        _refreshTokens
            .TryUseGraceAsync("stored-hash", "replacement-hash", Arg.Any<DateTime>(), Arg.Any<RefreshToken>(), Arg.Any<CancellationToken>())
            .Returns(outcome);
        _refreshTokens
            .TryUseReplacedAsync("stored-hash", "replacement-hash", Arg.Any<DateTime>(), Arg.Any<RefreshToken>(), Arg.Any<CancellationToken>())
            .Returns(outcome);
        _tokens.IssueToken(Arg.Any<User>()).Returns(Token);
    }

    private Task AssertNoContainmentAsync()
        => _refreshTokens.DidNotReceive().RevokeAllForUserAsync(Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());

    private async Task AssertReplayWithoutGraceAsync(Result<IssuedSession> result)
    {
        Assert.False(result.IsSuccess);
        Assert.Equal(FailureKind.Unauthorized, result.Failure.Kind);
        await _refreshTokens.DidNotReceive().TryUseGraceAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<RefreshToken>(), Arg.Any<CancellationToken>());
        await _refreshTokens.Received(1).RevokeAllForUserAsync(1, Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        _tokens.DidNotReceive().IssueToken(Arg.Any<User>());
    }

    [Fact]
    public async Task RefreshAsync_JustRotatedToken_IsExchangedOnceForTheSameSession()
    {
        var startedAtUtc = CreatedAtUtc.AddDays(-28);
        ArrangeGrace(RotatedToken(secondsAgo: 9.9, sessionStartedAtUtc: startedAtUtc));

        var result = await CreateSut().RefreshAsync("raw-token");

        Assert.True(result.IsSuccess);
        Assert.Equal("new-raw", result.Value!.RefreshToken);
        Assert.Equal(TimeSpan.FromDays(2), result.Value!.RefreshLifetime);

        // The grace continues the session it belongs to: same login time, same absolute end.
        await _refreshTokens.Received(1).TryUseGraceAsync(
            "stored-hash", "replacement-hash", Arg.Any<DateTime>(),
            Arg.Is<RefreshToken>(t => t.TokenHash == "new-hash" && t.UserId == 1
                && t.SessionStartedAtUtc == startedAtUtc && t.ExpiresAtUtc == CreatedAtUtc.AddDays(2)),
            Arg.Any<CancellationToken>());
        await AssertNoContainmentAsync();
    }

    [Fact]
    public async Task RefreshAsync_GraceWonByAnotherAttempt_IsRefusedWithoutContainment()
    {
        ArrangeGrace(RotatedToken(secondsAgo: 1), GraceOutcome.AlreadyTaken);

        var result = await CreateSut().RefreshAsync("raw-token");

        Assert.False(result.IsSuccess);
        // Named apart from a real refusal, so the winner's cookie is not cleared.
        Assert.Equal(FailureKind.Overtaken, result.Failure.Kind);
        await AssertNoContainmentAsync();
        _tokens.DidNotReceive().IssueToken(Arg.Any<User>());
    }

    private RefreshToken ReplacedUnusedToken(DateTime? sessionStartedAtUtc = null)
    {
        var token = RotatedToken(secondsAgo: 15 * 60, sessionStartedAtUtc);
        token.ReplacedUnused = true;
        return token;
    }

    [Fact]
    public async Task RefreshAsync_TokenReplacedUnused_ContinuesTheSessionLongAfterTheGrace()
    {
        ArrangeGrace(ReplacedUnusedToken());

        var result = await CreateSut().RefreshAsync("raw-token");

        Assert.True(result.IsSuccess);
        Assert.Equal("new-raw", result.Value!.RefreshToken);
        await _refreshTokens.Received(1).TryUseReplacedAsync(
            "stored-hash", "replacement-hash", Arg.Any<DateTime>(), Arg.Any<RefreshToken>(), Arg.Any<CancellationToken>());
        await AssertNoContainmentAsync();
    }

    [Theory]
    [InlineData("used")]
    [InlineData("expired")]
    [InlineData("capped")]
    [InlineData("inactive")]
    [InlineData("grace off")]
    public async Task RefreshAsync_TokenReplacedUnused_IsAReplayOnce(string state)
    {
        var token = ReplacedUnusedToken(
            state == "capped" ? CreatedAtUtc.AddDays(-AuthLimits.DefaultSessionLifetimeDays) : null);
        if (state == "expired") token.ExpiresAtUtc = CreatedAtUtc;
        if (state == "grace off") _auth.RefreshGraceSeconds = 0;
        ArrangeGrace(token,
            state == "used" ? GraceOutcome.ReplacementSpent : GraceOutcome.Granted,
            state == "inactive" ? new User { Id = 1, IsActive = false } : null);

        var result = await CreateSut().RefreshAsync("raw-token");

        Assert.False(result.IsSuccess);
        Assert.Equal(FailureKind.Unauthorized, result.Failure.Kind);
        await _refreshTokens.Received(1).RevokeAllForUserAsync(1, Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        _tokens.DidNotReceive().IssueToken(Arg.Any<User>());
    }

    [Fact]
    public async Task RefreshAsync_GraceWhoseReplacementWasUsed_RevokesTheWholeChain()
    {
        ArrangeGrace(RotatedToken(secondsAgo: 1), GraceOutcome.ReplacementSpent);

        var result = await CreateSut().RefreshAsync("raw-token");

        Assert.False(result.IsSuccess);
        await _refreshTokens.Received(1).RevokeAllForUserAsync(1, Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        _tokens.DidNotReceive().IssueToken(Arg.Any<User>());
    }

    [Theory]
    [InlineData(10, 10)] // the window is over at its last second, not after it
    [InlineData(0, 0)]   // zero turns the grace off even for an immediate retry
    [InlineData(0, -1)]  // and for a request that read the clock before the rotation it lost to
    public async Task RefreshAsync_OutsideTheGrace_IsAReplay(int graceSeconds, double secondsAgo)
    {
        _auth.RefreshGraceSeconds = graceSeconds;
        ArrangeGrace(RotatedToken(secondsAgo));

        await AssertReplayWithoutGraceAsync(await CreateSut().RefreshAsync("raw-token"));
    }

    [Fact]
    public async Task RefreshAsync_GraceAtTheSessionCap_IsNotGiven()
    {
        ArrangeGrace(RotatedToken(secondsAgo: 1,
            sessionStartedAtUtc: CreatedAtUtc.AddDays(-AuthLimits.DefaultSessionLifetimeDays)));

        await AssertReplayWithoutGraceAsync(await CreateSut().RefreshAsync("raw-token"));
    }

    [Fact]
    public async Task RefreshAsync_GraceOnADeactivatedAccount_IsNotGiven()
    {
        ArrangeGrace(RotatedToken(secondsAgo: 1), user: new User { Id = 1, IsActive = false });

        await AssertReplayWithoutGraceAsync(await CreateSut().RefreshAsync("raw-token"));
    }

    [Fact]
    public async Task RefreshAsync_TokenEndedWithoutAReplacement_GetsNoGrace()
    {
        // What logout, deactivation, containment and an already used grace all leave behind.
        ArrangeGrace(StoredToken(revokedAtUtc: CreatedAtUtc.AddSeconds(-1)));

        await AssertReplayWithoutGraceAsync(await CreateSut().RefreshAsync("raw-token"));
    }

    [Fact]
    public async Task RevokeAsync_RevokesThePresentedToken()
    {
        _refreshGenerator.Hash("raw-token").Returns("stored-hash");

        var result = await CreateSut().RevokeAsync(1, "raw-token");

        Assert.True(result.IsSuccess);
        await _refreshTokens.Received(1).TryRevokeByHashForUserAsync("stored-hash", 1, Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RevokeAsync_UnknownToken_SucceedsWithoutContainment()
    {
        _refreshGenerator.Hash("bogus-token").Returns("unknown-hash");
        _refreshTokens.TryRevokeByHashForUserAsync("unknown-hash", 1, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(false);

        var result = await CreateSut().RevokeAsync(1, "bogus-token");

        // Logout must not answer with an oracle, and a stray token is not theft evidence.
        Assert.True(result.IsSuccess);
        await _refreshTokens.DidNotReceive().RevokeAllForUserAsync(Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LoginAsync_HashNeedsRehash_RehashesBeforeIssuingToken()
    {
        var user = ActiveUser("old-format");
        _users.GetByLookupHashAsync(KnownDigest, Arg.Any<CancellationToken>()).Returns(user);
        _hasher.VerifyHashedPassword(user, "old-format", "correct-password")
            .Returns(PasswordVerificationResult.SuccessRehashNeeded);
        _hasher.HashPassword(user, "correct-password").Returns("new-format");
        _tokens.IssueToken(Arg.Any<User>()).Returns(Token);
        _refreshGenerator.Generate().Returns(RefreshMaterial());

        var result = await CreateSut().LoginAsync(new LoginRequest { Email = FixtureEmail, Password = "correct-password" });

        Assert.True(result.IsSuccess);
        await _users.Received(1).TryStartSessionAsync(
            user.Id, "old-format", "new-format", Arg.Any<RefreshToken>(), Arg.Any<CancellationToken>());
    }

}

public sealed class JwtTokenProviderTests
{
    private static JwtTokenProvider CreateProvider(int lifetimeMinutes = 60)
        => new(
            Microsoft.Extensions.Options.Options.Create(new AuthOptions
            {
                Issuer = "cv-management-api",
                Audience = "cv-management-client",
                SigningKey = Convert.ToBase64String(new byte[32]),
                AccessTokenLifetimeMinutes = lifetimeMinutes
            }),
            TimeProvider.System);

    [Fact]
    public void IssueToken_SignsIdentityTenantAndExpiry_AndCarriesNoIdentityLeftovers()
    {
        var user = new User { Id = 7, TenantId = 42, Email = "known@example.test", EmailLookupHash = new byte[] { 1 } };

        var response = CreateProvider().IssueToken(user);

        var token = new JwtSecurityTokenHandler().ReadJwtToken(response.Token);
        Assert.Equal("cv-management-api", token.Issuer);
        Assert.Equal("cv-management-client", token.Audiences.Single());
        Assert.Equal("7", token.Claims.Single(c => c.Type == JwtRegisteredClaimNames.Sub).Value);
        Assert.Equal("42", token.Claims.Single(c => c.Type == "tenant_id").Value);
        // No role claim, no unique_name, and no email address anywhere in the token.
        Assert.DoesNotContain(token.Claims, c => c.Type == "role" || c.Type == JwtRegisteredClaimNames.UniqueName);
        Assert.DoesNotContain(token.Claims, c => c.Value.Contains("example.test"));
        Assert.Equal("HS256", token.SignatureAlgorithm);
    }

    [Fact]
    public void IssueToken_ExpiryMatchesTheConfiguredLifetime()
    {
        var before = DateTime.UtcNow.AddMinutes(-1);
        var response = CreateProvider(lifetimeMinutes: 15).IssueToken(new User { Id = 1 });
        var after = DateTime.UtcNow.AddMinutes(1);

        Assert.InRange(response.ExpiresAtUtc, before.AddMinutes(15), after.AddMinutes(15));
    }
}

/// Framework behaviour the security claims rest on: a fresh random salt per hash, verified for
/// correct passwords, rejected for wrong ones, at the configured work factor.
public sealed class PasswordHasherTests
{
    private static PasswordHasher<User> CreateHasher()
        => new(Microsoft.Extensions.Options.Options.Create(
            new PasswordHasherOptions { IterationCount = AuthLimits.Pbkdf2Iterations }));

    private static User AnyUser() => new() { Id = 1 };

    [Fact]
    public void StoredHash_IsNotThePlaintext()
    {
        var hash = CreateHasher().HashPassword(AnyUser(), "secret-password");

        Assert.NotEqual("secret-password", hash);
        Assert.DoesNotContain("secret-password", hash);
    }

    [Fact]
    public void SamePasswordTwice_ProducesDifferentHashes_AndBothVerify()
    {
        var hasher = CreateHasher();

        var first = hasher.HashPassword(AnyUser(), "shared-password");
        var second = hasher.HashPassword(AnyUser(), "shared-password");

        Assert.NotEqual(first, second);
        Assert.Equal(PasswordVerificationResult.Success, hasher.VerifyHashedPassword(AnyUser(), first, "shared-password"));
        Assert.Equal(PasswordVerificationResult.Success, hasher.VerifyHashedPassword(AnyUser(), second, "shared-password"));
    }

    [Fact]
    public void WrongPassword_FailsVerification()
    {
        var hasher = CreateHasher();
        var hash = hasher.HashPassword(AnyUser(), "right-password");

        Assert.Equal(PasswordVerificationResult.Failed, hasher.VerifyHashedPassword(AnyUser(), hash, "wrong-password"));
    }

    [Fact]
    public void StoredHashHeader_CarriesTheConfiguredWorkFactorAndSaltShape()
    {
        // The header the security claims rest on, read from the stored value itself: format
        // marker 0x01, algorithm id 2 (HMAC-SHA512), the iteration count, and a 16-byte salt.
        // The count is asserted against the constant, not a literal, so the test cannot drift
        // from the code it describes.
        var stored = CreateHasher().HashPassword(AnyUser(), "header-probe-password");

        // Identity writes the v2 header's integers big-endian.
        static int ReadBigEndianInt32(BinaryReader reader)
        {
            var bytes = reader.ReadBytes(4);
            if (BitConverter.IsLittleEndian)
            {
                Array.Reverse(bytes);
            }

            return BitConverter.ToInt32(bytes);
        }

        using var stream = new MemoryStream(Convert.FromBase64String(stored));
        using var reader = new BinaryReader(stream);
        Assert.Equal(0x01, reader.ReadByte());
        Assert.Equal(2, ReadBigEndianInt32(reader));
        Assert.Equal(AuthLimits.Pbkdf2Iterations, ReadBigEndianInt32(reader));
        Assert.Equal(16, ReadBigEndianInt32(reader));

        // Stated separately: the work factor floor itself.
        Assert.True(AuthLimits.Pbkdf2Iterations >= 220_000,
            $"PBKDF2 work factor is {AuthLimits.Pbkdf2Iterations}, below the 220,000 floor");
    }

    [Fact]
    public void OlderCheaperHash_VerifiesAsSuccessRehashNeeded()
    {
        // The upgrade path the login flow relies on: a hash stamped with a lower work factor
        // still authenticates, and the verifier asks for a rehash instead of silently
        // accepting the cheaper parameters.
        var cheapHasher = new PasswordHasher<User>(
            Microsoft.Extensions.Options.Options.Create(new PasswordHasherOptions { IterationCount = 10_000 }));
        var cheapHash = cheapHasher.HashPassword(AnyUser(), "cheaper-hash-password");

        var result = CreateHasher().VerifyHashedPassword(AnyUser(), cheapHash, "cheaper-hash-password");

        Assert.Equal(PasswordVerificationResult.SuccessRehashNeeded, result);
    }
}
