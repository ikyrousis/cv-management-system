using CVManagement.Abstractions;
using CVManagement.DTOs;
using CVManagement.Entities;
using CVManagement.Results;
using CVManagement.Validation;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace CVManagement.Services;

public sealed class AuthService : IAuthService
{
    private readonly IUserRepository _users;
    private readonly IRefreshTokenRepository _refreshTokens;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ITokenProvider _tokens;
    private readonly IRefreshTokenGenerator _refreshGenerator;
    private readonly IPasswordHasher<User> _hasher;
    private readonly TimeProvider _clock;
    private readonly IEmailBlindIndex _blindIndex;
    private readonly IOutboundMailQueue _mailQueue;
    private readonly EmailTokenService _emailTokens;
    private readonly IEmailVerificationTokenRepository _verificationTokens;
    private readonly RegistrationOptions _registration;
    private readonly EmailOptions _emailSettings;
    private readonly AuthOptions _authSettings;
    private readonly DummyPasswordHash _dummyHash;

    /// A user object that exists only as a hash-input context for the dummy verification; it is
    /// never stored and names no account.
    private static readonly User DummyUser = new() { Id = 0 };

    /// Every response that hides whether an address is registered: registration answers with it
    /// on both the created and the already-exists path, so the body cannot become the oracle.
    internal const string PendingVerificationMessage =
        "If the address is new, a verification email has been sent. Check your inbox and spam folder.";

    /// The fixed resend answer, identical for every outcome (unknown address, already verified,
    /// cooldown suppressed, mail sent), so resend cannot enumerate accounts either.
    internal const string PendingResendMessage =
        "If the account still needs verification, a verification email has been sent or is already on its way. Check your inbox and spam folder.";

    public AuthService(
        IUserRepository users,
        IRefreshTokenRepository refreshTokens,
        IUnitOfWork unitOfWork,
        ITokenProvider tokens,
        IRefreshTokenGenerator refreshGenerator,
        IPasswordHasher<User> hasher,
        TimeProvider clock,
        IEmailBlindIndex blindIndex,
        IOutboundMailQueue mailQueue,
        EmailTokenService emailTokens,
        IEmailVerificationTokenRepository verificationTokens,
        IOptions<RegistrationOptions> registration,
        IOptions<EmailOptions> emailSettings,
        IOptions<AuthOptions> authSettings,
        DummyPasswordHash dummyHash)
    {
        _users = users;
        _refreshTokens = refreshTokens;
        _unitOfWork = unitOfWork;
        _tokens = tokens;
        _refreshGenerator = refreshGenerator;
        _hasher = hasher;
        _clock = clock;
        _blindIndex = blindIndex;
        _mailQueue = mailQueue;
        _emailTokens = emailTokens;
        _verificationTokens = verificationTokens;
        _registration = registration.Value;
        _emailSettings = emailSettings.Value;
        _authSettings = authSettings.Value;
        _dummyHash = dummyHash;
    }

    public async Task<Result<IssuedSession>> LoginAsync(LoginRequest request, string? replacedRefreshToken = null, CancellationToken cancellationToken = default)
    {
        // One lookup path: the seam digests the address, the unique index seeks it. The stored
        // email is never a SQL predicate. A malformed address throws inside the seam and joins
        // the unknown-address shape below.
        byte[] digest;
        try
        {
            digest = _blindIndex.ForLookup(request.Email);
        }
        catch (ArgumentException)
        {
            PayDummyDerivation(request.Password);
            return LoginFailed();
        }

        var user = await _users.GetByLookupHashAsync(digest, cancellationToken);

        if (user is null)
        {
            // The miss path still costs one password derivation: an attacker with a stopwatch
            // cannot tell an unknown address from a known one.
            PayDummyDerivation(request.Password);
            return LoginFailed();
        }

        var verification = _hasher.VerifyHashedPassword(user, user.PasswordHash, request.Password);

        if (verification == PasswordVerificationResult.Failed)
        {
            return LoginFailed();
        }

        // Unverified and deactivated accounts authenticate (one derivation already paid) and are
        // refused through the same bare 401 as every other failure, so the response cannot name
        // the account's state. A refused account is never rehashed: no write happens behind a
        // login that will not succeed.
        if (!user.IsEmailVerified || !user.IsActive)
        {
            return LoginFailed();
        }

        if (verification != PasswordVerificationResult.Success)
        {
            // SuccessRehashNeeded / SuccessUpdateSalt: re-derive so stored hashes follow current
            // policy. Held in the tracked entity; it persists with the session issuance.
            user.PasswordHash = _hasher.HashPassword(user, request.Password);
        }

        var session = await IssueSession(user);
        await EndReplacedSessionAsync(replacedRefreshToken);

        return Result<IssuedSession>.Ok(session);
    }

    /// Holding the credential is the authority to end it, so it may belong to another account: the
    /// browser is about to lose it either way. After the new session is stored, so a fault in between
    /// costs an orphan and not the caller's only session, and without the request's cancellation, so
    /// a caller who leaves early cannot skip it. A credential already spent ends its live replacement,
    /// as logout does; nothing here is a replay, because nothing is being exchanged.
    private async Task EndReplacedSessionAsync(string? refreshToken)
    {
        if (string.IsNullOrEmpty(refreshToken))
        {
            return;
        }

        var hash = _refreshGenerator.Hash(refreshToken);

        if (await _refreshTokens.FindByHashAsync(hash) is { } replaced)
        {
            await _refreshTokens.TryRevokeByHashForUserAsync(hash, replaced.UserId, _clock.GetUtcNow().UtcDateTime);
        }
    }

    private void PayDummyDerivation(string password)
        => _ = _hasher.VerifyHashedPassword(DummyUser, _dummyHash.Value, password);

    public async Task<Result> DeactivateAsync(int userId, CancellationToken cancellationToken = default)
    {
        // The retained atomic sweep. A false answer means the row was not there to deactivate,
        // which only a race with closure can produce behind an authenticated caller; the answer
        // is success either way, because the caller wanted this state.
        await _users.DeactivateWithRevocationAsync(userId, _clock.GetUtcNow().UtcDateTime, cancellationToken);
        return Result.Success();
    }

    public async Task<Result> ReactivateAsync(LoginRequest request, CancellationToken cancellationToken = default)
    {
        // The login shape end to end: seam digest, index seek, one derivation on every path, one
        // bare 401 for every refusal. The difference is only what success means: the active flag
        // flips and no session is minted, so reopening an account hands out no credentials beyond
        // the password the caller just proved.
        byte[] digest;
        try
        {
            digest = _blindIndex.ForLookup(request.Email);
        }
        catch (ArgumentException)
        {
            PayDummyDerivation(request.Password);
            return ReactivateFailed();
        }

        var user = await _users.GetByLookupHashAsync(digest, cancellationToken);

        if (user is null)
        {
            PayDummyDerivation(request.Password);
            return ReactivateFailed();
        }

        var verification = _hasher.VerifyHashedPassword(user, user.PasswordHash, request.Password);

        if (verification == PasswordVerificationResult.Failed)
        {
            return ReactivateFailed();
        }

        // Only the verified, deactivated account reactivates: an active account has nothing to
        // reopen, and an unverified one must go through its verification link, not this route.
        // Both refusals are the same shape login gives; neither names the state.
        if (!user.IsEmailVerified || user.IsActive)
        {
            return ReactivateFailed();
        }

        if (verification != PasswordVerificationResult.Success)
        {
            user.PasswordHash = _hasher.HashPassword(user, request.Password);
        }

        user.IsActive = true;
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }

    public async Task<Result> CloseAccountAsync(int userId, string password, CancellationToken cancellationToken = default)
    {
        var user = await _users.FindAsync(userId, cancellationToken);

        if (user is null)
        {
            return CloseFailed();
        }

        var verification = _hasher.VerifyHashedPassword(user, user.PasswordHash, password);

        if (verification == PasswordVerificationResult.Failed)
        {
            // A wrong confirmation changes nothing: no delete runs, no flag moves, no session is
            // touched. The refusal is the fixed-message 400, never a 401: on an authenticated
            // route a 401 would read to the client as its access token having died.
            return CloseFailed();
        }

        await _users.CloseWithTenantAsync(user.Id, user.TenantId, cancellationToken);
        return Result.Success();
    }

    private static Result ReactivateFailed()
        => Result.Fail(ServiceFailure.Unauthorized("Invalid email or password."));

    // A wrong confirmation on a live bearer is a client mistake, not a dead token: it answers 400
    // with one fixed message, so the client never reads it as its access token having expired.
    private static Result CloseFailed()
        => Result.Fail(ServiceFailure.Validation("Account closure requires the account's current password."));

    public async Task<Result<IssuedSession>> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var hash = _refreshGenerator.Hash(refreshToken);

        var stored = await _refreshTokens.FindByHashAsync(hash, cancellationToken);

        if (stored is null)
        {
            return RefreshFailed();
        }

        if (stored.RevokedAtUtc is null)
        {
            if (stored.ExpiresAtUtc <= now || SessionEnd(stored) <= now)
            {
                // Expiry is abandonment and the session cap is routine, neither is theft: no
                // containment, the account's other tokens survive.
                return RefreshFailed();
            }

            var user = await _users.FindAsync(stored.UserId, cancellationToken);

            if (user is null || !user.IsActive)
            {
                return RefreshFailed();
            }

            var (replacement, rawToken) = Succeed(stored);

            if (await _refreshTokens.TryReplaceAsync(hash, now, replacement, cancellationToken))
            {
                return Issued(user, replacement, rawToken);
            }

            // Another presentation consumed it between the read and the write. It is a spent token
            // now, so it is judged as one, from the row the winner left behind.
            stored = await _refreshTokens.FindByHashAsync(hash, cancellationToken);

            if (stored is null)
            {
                return RefreshFailed();
            }
        }

        return await PresentSpentAsync(stored, now, cancellationToken);
    }

    /// A spent token has three readings. Its replacement may never have arrived - the page was reloaded
    /// or the connection dropped while the answer was on its way - which the grace window forgives
    /// once. Or it is itself a replacement the grace set aside unused, and its answer landed last, so
    /// it is the one the browser kept; it may surface at any time until the other one is used.
    /// Anything else is a used token presented again, which is theft-shaped: containment takes the
    /// account's whole chain with it.
    private async Task<Result<IssuedSession>> PresentSpentAsync(RefreshToken stored, DateTime now, CancellationToken cancellationToken)
    {
        if (stored.ReplacedByTokenHash is not null && MayStillContinue(stored, now) && now < SessionEnd(stored)
            && await _users.FindAsync(stored.UserId, cancellationToken) is { IsActive: true } user)
        {
            var (replacement, rawToken) = Succeed(stored);

            var outcome = stored.ReplacedUnused
                ? await _refreshTokens.TryUseReplacedAsync(
                    stored.TokenHash, stored.ReplacedByTokenHash, now, replacement, cancellationToken)
                : await _refreshTokens.TryUseGraceAsync(
                    stored.TokenHash, stored.ReplacedByTokenHash, now, replacement, cancellationToken);

            if (outcome == GraceOutcome.Granted)
            {
                return Issued(user, replacement, rawToken);
            }

            if (outcome == GraceOutcome.AlreadyTaken)
            {
                // Two attempts read the same state at the same moment and the other one won. This one
                // is refused, but it is the same accident, so nothing is revoked, and the refusal says
                // so: the browser's cookie may already be the winner's.
                return Result<IssuedSession>.Fail(ServiceFailure.Overtaken("Invalid refresh token."));
            }
        }

        await _refreshTokens.RevokeAllForUserAsync(stored.UserId, now, cancellationToken);
        return RefreshFailed();
    }

    /// Zero is off outright rather than an empty window: a request that lost the race read the clock
    /// before the winner's rotation, so to it even a window of no length would still be open.
    private bool MayStillContinue(RefreshToken stored, DateTime now)
        => _authSettings.RefreshGraceSeconds > 0
            && (stored.ReplacedUnused
                ? now < stored.ExpiresAtUtc
                : stored.RevokedAtUtc is { } rotatedAtUtc
                    && now < rotatedAtUtc.AddSeconds(_authSettings.RefreshGraceSeconds));

    /// Counted from the login and copied through every rotation, so activity cannot move it.
    private DateTime SessionEnd(RefreshToken stored)
        => stored.SessionStartedAtUtc.AddDays(_authSettings.SessionLifetimeDays);

    /// The next credential of the same session: a new window, cut short at the session's end.
    private (RefreshToken Row, string RawToken) Succeed(RefreshToken stored)
    {
        var material = _refreshGenerator.Generate();
        var sessionEndsAtUtc = SessionEnd(stored);

        return (new RefreshToken
        {
            UserId = stored.UserId,
            TokenHash = material.TokenHash,
            SessionStartedAtUtc = stored.SessionStartedAtUtc,
            CreatedAtUtc = material.CreatedAtUtc,
            ExpiresAtUtc = material.ExpiresAtUtc < sessionEndsAtUtc ? material.ExpiresAtUtc : sessionEndsAtUtc
        }, material.Token);
    }

    private Result<IssuedSession> Issued(User user, RefreshToken row, string rawToken)
    {
        var access = _tokens.IssueToken(user);

        return Result<IssuedSession>.Ok(new IssuedSession(
            access.Token, access.ExpiresAtUtc, rawToken, row.ExpiresAtUtc, row.ExpiresAtUtc - row.CreatedAtUtc));
    }

    public async Task<Result> RevokeAsync(int userId, string refreshToken, CancellationToken cancellationToken = default)
    {
        // Oracle-free by design: an unknown, already-used or somebody else's token answers success,
        // because the caller is authenticated and must not learn which credentials exist. The
        // account is part of the revocation predicate, so logout can only end the caller's session.
        var hash = _refreshGenerator.Hash(refreshToken);
        await _refreshTokens.TryRevokeByHashForUserAsync(hash, userId, _clock.GetUtcNow().UtcDateTime, cancellationToken);

        return Result.Success();
    }

    /// Mints the full session: the short-lived access token plus a fresh refresh credential whose
    /// digest is persisted before the pair is handed out, so the response is always backed by a
    /// stored, revocable credential.
    private async Task<IssuedSession> IssueSession(User user)
    {
        var access = _tokens.IssueToken(user);
        var material = _refreshGenerator.Generate();

        _refreshTokens.Add(new RefreshToken
        {
            UserId = user.Id,
            TokenHash = material.TokenHash,
            SessionStartedAtUtc = material.CreatedAtUtc,
            CreatedAtUtc = material.CreatedAtUtc,
            ExpiresAtUtc = material.ExpiresAtUtc
        });

        await _unitOfWork.SaveChangesAsync();

        return new IssuedSession(
            access.Token, access.ExpiresAtUtc, material.Token, material.ExpiresAtUtc,
            material.ExpiresAtUtc - material.CreatedAtUtc);
    }

    /// One shape for every login failure: the caller must not learn which part was wrong.
    private static Result<IssuedSession> LoginFailed()
        => Result<IssuedSession>.Fail(ServiceFailure.Unauthorized("Invalid email or password."));

    /// One shape for every refresh failure, including containment: the response reveals nothing
    /// about which credential state the presented token was in.
    private static Result<IssuedSession> RefreshFailed()
        => Result<IssuedSession>.Fail(ServiceFailure.Unauthorized("Invalid refresh token."));

    public async Task<Result<MessageDto>> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken = default)
    {
        // The DTO already gates shape; the seam is still the only thing that normalizes and
        // digests, and a rejection there answers like the generic validation failure rather
        // than leaking the seam's argument text.
        EmailIdentity identity;
        try
        {
            identity = _blindIndex.Create(request.Email);
        }
        catch (ArgumentException)
        {
            return Result<MessageDto>.Fail(ServiceFailure.Validation(
                "Please enter a valid email address (emailname@domain.com)"));
        }

        var user = new User
        {
            IsActive = true,
            IsEmailVerified = false,
            Email = identity.Email,
            EmailLookupHash = identity.LookupHash,
        };

        user.PasswordHash = _hasher.HashPassword(user, request.Password);

        // Pre-check the digest before touching the database with an insert. Without this, every
        // repeat registration of an existing address reaches the unique index and EF Core logs
        // the failure at error level with a stack trace whose database error text contains the
        // lookup digest. Password hashing is deliberately paid before the lookup, so both paths
        // still cost the same on the clock.
        if (await _users.GetByLookupHashAsync(identity.LookupHash, cancellationToken) is not null)
        {
            return Result<MessageDto>.Ok(new MessageDto(PendingVerificationMessage));
        }

        var material = _emailTokens.Issue(TimeSpan.FromMinutes(_registration.VerificationTokenLifetimeMinutes));
        var token = new EmailVerificationToken
        {
            TokenHash = material.Hash,
            CreatedAtUtc = material.CreatedAtUtc,
            ExpiresAtUtc = material.ExpiresAtUtc,
        };

        try
        {
            await _users.RegisterWithTenantAsync(user, token, cancellationToken);
        }
        catch (UniqueConstraintViolationException)
        {
            // Backstop for the race between the digest pre-check and the insert: two concurrent
            // registrations of one address, where only one can win the unique
            // digest index (the index is global, so this holds across tenants). This path can still
            // log a database error whose text carries the lookup digest; it is expected to be
            // rare, and it is never suppressed, because real database failures must stay
            // visible. The caller answer is the same as success and no mail goes out.
            return Result<MessageDto>.Ok(new MessageDto(PendingVerificationMessage));
        }

        await QueueVerificationAsync(identity.Email, material.Raw, cancellationToken);

        return Result<MessageDto>.Ok(new MessageDto(PendingVerificationMessage));
    }

    public async Task<Result<MessageDto>> VerifyEmailAsync(string token, CancellationToken cancellationToken = default)
    {
        var now = _clock.GetUtcNow().UtcDateTime;

        // One failure shape for unknown, used and expired: the response reveals nothing about
        // which state the credential was in, exactly like every refresh-path rejection.
        var row = await _verificationTokens.FindRedeemableAsync(EmailTokenService.Hash(token), now, cancellationToken);
        if (row is null)
        {
            return Result<MessageDto>.Fail(ServiceFailure.Validation("This verification link is invalid or has expired."));
        }

        var user = await _users.FindAsync(row.UserId, cancellationToken);
        if (user is null)
        {
            return Result<MessageDto>.Fail(ServiceFailure.Validation("This verification link is invalid or has expired."));
        }

        // One save, one transaction: the presented credential and every other unused credential
        // of the account are marked used as the verified flag is set, so a superseded link from a
        // resend cannot outlive the verification it was replaced by.
        var outstanding = await _verificationTokens.GetUnusedForUserAsync(user.Id, cancellationToken);
        foreach (var unused in outstanding)
        {
            unused.UsedAtUtc = now;
        }

        user.IsEmailVerified = true;
        await _unitOfWork.SaveChangesAsync(cancellationToken);

        return Result<MessageDto>.Ok(new MessageDto("Email verified."));
    }

    public async Task<Result<MessageDto>> ResendVerificationAsync(ResendRequest request, CancellationToken cancellationToken = default)
    {
        byte[] digest;
        try
        {
            digest = _blindIndex.ForLookup(request.Email);
        }
        catch (ArgumentException)
        {
            return Result<MessageDto>.Ok(new MessageDto(PendingResendMessage));
        }

        var user = await _users.GetByLookupHashAsync(digest, cancellationToken);

        // Unknown address, verified account and cooldown-window hit all fall through to the same
        // answer as a real resend; the cooldown is per account, so changing source addresses
        // cannot out-pace it.
        if (user is { IsEmailVerified: false } && !await InResendCooldownAsync(user.Id, cancellationToken))
        {
            var material = _emailTokens.Issue(TimeSpan.FromMinutes(_registration.VerificationTokenLifetimeMinutes));
            _verificationTokens.Add(new EmailVerificationToken
            {
                UserId = user.Id,
                TokenHash = material.Hash,
                CreatedAtUtc = material.CreatedAtUtc,
                ExpiresAtUtc = material.ExpiresAtUtc,
            });

            try
            {
                await _unitOfWork.SaveChangesAsync(cancellationToken);
            }
            catch (UniqueConstraintViolationException)
            {
                // Collision on a fresh 256-bit random digest is not an operator-visible event;
                // the caller answer is unchanged either way.
                return Result<MessageDto>.Ok(new MessageDto(PendingResendMessage));
            }

            await QueueVerificationAsync(user.Email!, material.Raw, cancellationToken);
        }

        return Result<MessageDto>.Ok(new MessageDto(PendingResendMessage));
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

    /// Builds the verification message and hands it to the queue. Nothing here waits on, or
    /// can be failed by, delivery: the enqueue is non-blocking, a full queue drops the message
    /// (the queue logs it), and the caller response is the same fixed message either way.
    private Task QueueVerificationAsync(string recipient, string rawToken, CancellationToken cancellationToken)
    {
        var link = BuildVerificationLink(rawToken);
        var body = $"Open this link to verify your email address:\n{link}\n" +
            $"The link expires in {_registration.VerificationTokenLifetimeMinutes} minutes and works once.";

        _mailQueue.Enqueue(new OutboundMail(recipient, "Verify your email address", body));

        return Task.CompletedTask;
    }

    private string BuildVerificationLink(string rawToken)
        => $"{_emailSettings.VerificationUrl}?token={Uri.EscapeDataString(rawToken)}";
}
