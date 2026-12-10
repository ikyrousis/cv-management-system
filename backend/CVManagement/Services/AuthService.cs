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
        _dummyHash = dummyHash;
    }

    public async Task<Result<TokenResponse>> LoginAsync(LoginRequest request, CancellationToken cancellationToken = default)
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

        return Result<TokenResponse>.Ok(await IssueSession(user));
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

    public async Task<Result<TokenResponse>> RefreshAsync(RefreshRequest request, CancellationToken cancellationToken = default)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var hash = _refreshGenerator.Hash(request.RefreshToken);

        var stored = await _refreshTokens.FindByHashAsync(hash, cancellationToken);

        if (stored is null)
        {
            return RefreshFailed();
        }

        if (stored.RevokedAtUtc is not null)
        {
            // A used token being presented means it leaked: only an attacker can be holding it,
            // so containment takes the account's whole chain with it.
            await _refreshTokens.RevokeAllForUserAsync(stored.UserId, now, cancellationToken);
            return RefreshFailed();
        }

        if (stored.ExpiresAtUtc <= now)
        {
            // Expiry is abandonment, not theft: no containment, the account's other tokens survive.
            return RefreshFailed();
        }

        var user = await _users.FindAsync(stored.UserId, cancellationToken);

        if (user is null || !user.IsActive)
        {
            return RefreshFailed();
        }

        var material = _refreshGenerator.Generate();

        var replacement = new RefreshToken
        {
            UserId = user.Id,
            TokenHash = material.TokenHash,
            CreatedAtUtc = material.CreatedAtUtc,
            ExpiresAtUtc = material.ExpiresAtUtc
        };

        if (!await _refreshTokens.TryReplaceAsync(hash, now, replacement, cancellationToken))
        {
            // Another presentation consumed this credential first: same shape as a replay, and
            // because consume and replacement committed together, the sweep below sees the
            // successor that the winner stored.
            await _refreshTokens.RevokeAllForUserAsync(stored.UserId, now, cancellationToken);
            return RefreshFailed();
        }

        var access = _tokens.IssueToken(user);

        return Result<TokenResponse>.Ok(new TokenResponse(
            access.Token, access.ExpiresAtUtc, material.Token, material.ExpiresAtUtc));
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
    private async Task<TokenResponse> IssueSession(User user)
    {
        var access = _tokens.IssueToken(user);
        var material = _refreshGenerator.Generate();

        _refreshTokens.Add(new RefreshToken
        {
            UserId = user.Id,
            TokenHash = material.TokenHash,
            CreatedAtUtc = material.CreatedAtUtc,
            ExpiresAtUtc = material.ExpiresAtUtc
        });

        await _unitOfWork.SaveChangesAsync();

        return new TokenResponse(access.Token, access.ExpiresAtUtc, material.Token, material.ExpiresAtUtc);
    }

    /// One shape for every login failure: the caller must not learn which part was wrong.
    private static Result<TokenResponse> LoginFailed()
        => Result<TokenResponse>.Fail(ServiceFailure.Unauthorized("Invalid email or password."));

    /// One shape for every refresh failure, including containment: the response reveals nothing
    /// about which credential state the presented token was in.
    private static Result<TokenResponse> RefreshFailed()
        => Result<TokenResponse>.Fail(ServiceFailure.Unauthorized("Invalid refresh token."));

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
