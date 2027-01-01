using System.Security.Cryptography;
using CVManagement.Abstractions;
using CVManagement.Controllers;
using CVManagement.Data;
using CVManagement.Entities;
using CVManagement.Extensions;
using CVManagement.Repositories;
using CVManagement.Services;
using CVManagement.Validation;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Extensions.Options;
using Serilog;
using Serilog.Events;
using System.Threading.RateLimiting;

// Fallback logger covers failures before the host builds, such as a missing connection string.
Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);

    // Replaces the fallback logger with the configured one during host build.
    builder.Host.UseSerilog((context, configuration) => configuration.ReadFrom.Configuration(context.Configuration));

    builder.Services.AddControllers();

    // The exception handler middleware requires a problem details service before it can be used without a path.
    builder.Services.AddProblemDetails();
    builder.Services.AddExceptionHandler<EncryptionExceptionHandler>();

    builder.Services.Configure<FormOptions>(options =>
    {
        // Cap uploads so one request cannot exhaust memory.
        options.MultipartBodyLengthLimit = CvLimits.MaxCvBytes;
        // Hold the whole upload in memory. Above this, ASP.NET Core writes it to a temporary file, unencrypted.
        options.MemoryBufferThreshold = (int)CvLimits.MaxCvBytes;
        options.ValueLengthLimit = int.MaxValue;
        options.KeyLengthLimit = int.MaxValue;
    });

    // nginx streams CV uploads, so a slow client reaches Kestrel directly. Its default gives up after 5
    // seconds without data; this matches the 60 seconds nginx waits.
    builder.WebHost.ConfigureKestrel(options =>
        options.Limits.MinRequestBodyDataRate = new(bytesPerSecond: 240, gracePeriod: TimeSpan.FromSeconds(60)));

    builder.Services.AddHealthChecks()
        .AddCheck<SqlHealthCheck>("sqlserver");

    var connectionString = builder.Configuration.GetConnectionString("CVManagement")
        ?? throw new InvalidOperationException(
            "Connection string 'CVManagement' is not configured. Set it with " +
            "'dotnet user-secrets set ConnectionStrings:CVManagement <value>' (Development) " +
            "or the ConnectionStrings__CVManagement environment variable.");

    var encryptionKeys = EncryptionKeys.Parse(
        builder.Configuration["CvEncryption:Key"],
        builder.Configuration["CvEncryption:KeyId"],
        builder.Configuration["CvEncryption:PreviousKey"],
        builder.Configuration["CvEncryption:PreviousKeyId"]);

    builder.Services.AddSingleton<IEncryptor>(_ => new AesGcmEncryptor(
        encryptionKeys.Key, encryptionKeys.KeyId, encryptionKeys.PreviousKey, encryptionKeys.PreviousKeyId));

    // The auth configuration follows the same rules as the encryption key: fail fast when it is
    // missing, because an API that silently boots with no authentication is the worst outcome.
    var authOptions = new AuthOptions();
    builder.Configuration.GetSection(AuthOptions.SectionName).Bind(authOptions);

    if (string.IsNullOrWhiteSpace(authOptions.SigningKey))
    {
        throw new InvalidOperationException(
            "Auth signing key 'CvAuth:SigningKey' is not configured. Set it with " +
            "'dotnet user-secrets set CvAuth:SigningKey <base64>' (Development) or the " +
            "CvAuth__SigningKey environment variable. Generate one with 'openssl rand -base64 32'.");
    }

    byte[] signingKeyBytes;
    try
    {
        signingKeyBytes = Convert.FromBase64String(authOptions.SigningKey);
    }
    catch (FormatException)
    {
        throw new InvalidOperationException("CvAuth:SigningKey must be a base64-encoded key.");
    }

    if (signingKeyBytes.Length < 32)
    {
        throw new InvalidOperationException("CvAuth:SigningKey must be at least 32 bytes for HS256.");
    }

    if (encryptionKeys.Contains(signingKeyBytes))
    {
        throw new InvalidOperationException(
            "CvAuth:SigningKey must differ from CvEncryption:Key and CvEncryption:PreviousKey. Sharing one value would let anyone " +
            "who can decrypt stored data also forge authentication tokens.");
    }

    // The blind-index key is the third secret: it keys the account email digest, and it is validated
    // here so a wrong value aborts the host instead of silently missing every lookup at runtime.
    var blindIndexKey = builder.Configuration["CvBlindIndex:Key"]
        ?? throw new InvalidOperationException(
            "Blind-index key 'CvBlindIndex:Key' is not configured. Set it with " +
            "'dotnet user-secrets set CvBlindIndex:Key <base64>' (Development) " +
            "or the CvBlindIndex__Key environment variable. Generate one with 'openssl rand -base64 32'.");

    byte[] blindIndexKeyBytes;
    try
    {
        blindIndexKeyBytes = Convert.FromBase64String(blindIndexKey);
    }
    catch (FormatException)
    {
        throw new InvalidOperationException("CvBlindIndex:Key must be a base64-encoded 32-byte key.");
    }

    if (blindIndexKeyBytes.Length != 32)
    {
        throw new InvalidOperationException("CvBlindIndex:Key must decode to exactly 32 bytes for HMAC-SHA256.");
    }

    if (encryptionKeys.Contains(blindIndexKeyBytes))
    {
        throw new InvalidOperationException(
            "CvBlindIndex:Key must differ from CvEncryption:Key and CvEncryption:PreviousKey. Reusing the encryption key as the " +
            "blind-index key would let anyone holding an email digest also decrypt the stored address.");
    }

    if (blindIndexKeyBytes.SequenceEqual(signingKeyBytes))
    {
        throw new InvalidOperationException(
            "CvBlindIndex:Key must differ from CvAuth:SigningKey. Sharing one value would let anyone " +
            "who can forge authentication tokens also compute account email lookups.");
    }

    if (string.IsNullOrWhiteSpace(authOptions.Issuer) || string.IsNullOrWhiteSpace(authOptions.Audience))
    {
        throw new InvalidOperationException(
            "CvAuth:Issuer and CvAuth:Audience must be configured so tokens cannot be replayed across systems.");
    }

    if (authOptions.RefreshTokenLifetimeDays < 1)
    {
        throw new InvalidOperationException(
            "CvAuth:RefreshTokenLifetimeDays must be at least 1, so every issued credential is usable.");
    }

    if (authOptions.SessionLifetimeDays < authOptions.RefreshTokenLifetimeDays)
    {
        throw new InvalidOperationException(
            "CvAuth:SessionLifetimeDays must be at least CvAuth:RefreshTokenLifetimeDays. It caps a session " +
            "from its login, so a shorter value would end sessions before the refresh lifetime is ever reached.");
    }

    if (authOptions.RefreshGraceSeconds is < 0 or > AuthLimits.MaxRefreshGraceSeconds)
    {
        throw new InvalidOperationException(
            $"CvAuth:RefreshGraceSeconds must be between 0 (off) and {AuthLimits.MaxRefreshGraceSeconds}. It is how long a " +
            "just-rotated refresh token is still accepted once, so a long value would shelter a stolen one.");
    }

    var rateLimitSection = builder.Configuration.GetSection(RateLimitOptions.SectionName);

    // A blank value is what compose passes when nobody sets the old variable, so it counts as unset.
    foreach (var retired in RateLimitOptions.RetiredKeys.Where(key => !string.IsNullOrWhiteSpace(rateLimitSection[key])))
    {
        throw new InvalidOperationException(
            $"RateLimit:{retired} is no longer read, so the limit it sets is not in force. Remove it (in compose, " +
            "CV_AUTH_PERMIT_LIMIT in .env) and set RateLimit:LoginPermitLimit and RateLimit:SessionPermitLimit, or " +
            "their WindowSeconds, instead (in compose, CV_LOGIN_PERMIT_LIMIT and CV_SESSION_PERMIT_LIMIT).");
    }

    var rateLimits = new RateLimitOptions();
    rateLimitSection.Bind(rateLimits);

    if (rateLimits.SessionPermitLimit < 1 || rateLimits.SessionWindowSeconds < 1)
    {
        throw new InvalidOperationException(
            "RateLimit:SessionPermitLimit and RateLimit:SessionWindowSeconds must both be at least 1.");
    }

    // One budget per anonymous concern; each pair is deployment policy and each is validated.
    if (rateLimits.LoginPermitLimit < 1 || rateLimits.LoginWindowSeconds < 1)
    {
        throw new InvalidOperationException(
            "RateLimit:LoginPermitLimit and RateLimit:LoginWindowSeconds must both be at least 1.");
    }

    if (rateLimits.LogoutPermitLimit < 1 || rateLimits.LogoutWindowSeconds < 1)
    {
        throw new InvalidOperationException(
            "RateLimit:LogoutPermitLimit and RateLimit:LogoutWindowSeconds must both be at least 1.");
    }

    if (rateLimits.RegisterPermitLimit < 1 || rateLimits.RegisterWindowSeconds < 1)
    {
        throw new InvalidOperationException(
            "RateLimit:RegisterPermitLimit and RateLimit:RegisterWindowSeconds must both be at least 1.");
    }

    if (rateLimits.VerifyPermitLimit < 1 || rateLimits.VerifyWindowSeconds < 1)
    {
        throw new InvalidOperationException(
            "RateLimit:VerifyPermitLimit and RateLimit:VerifyWindowSeconds must both be at least 1.");
    }

    if (rateLimits.RecoveryPermitLimit < 1 || rateLimits.RecoveryWindowSeconds < 1)
    {
        throw new InvalidOperationException(
            "RateLimit:RecoveryPermitLimit and RateLimit:RecoveryWindowSeconds must both be at least 1.");
    }

    if (rateLimits.CvUploadsPerTenant < 1 || rateLimits.CvUploadsTotal < 1)
    {
        throw new InvalidOperationException(
            "RateLimit:CvUploadsPerTenant and RateLimit:CvUploadsTotal must both be at least 1.");
    }

    if (rateLimits.CvDownloadsPerTenant < 1 || rateLimits.CvDownloadsTotal < 1)
    {
        throw new InvalidOperationException(
            "RateLimit:CvDownloadsPerTenant and RateLimit:CvDownloadsTotal must both be at least 1.");
    }

    if (rateLimits.TenantTokenLimit < 1
        || rateLimits.TenantTokensPerMinute is < 1 or > RateLimitOptions.MaxTenantTokensPerMinute)
    {
        throw new InvalidOperationException(
            "RateLimit:TenantTokenLimit must be at least 1 and RateLimit:TenantTokensPerMinute between 1 and " +
            $"{RateLimitOptions.MaxTenantTokensPerMinute}.");
    }

    // Registration token lifetimes differ from the refresh window by design; the values are
    // validated here so a zero or negative lifetime cannot issue instantly-dead links or an
    // unbounded resend allowance.
    var registration = new RegistrationOptions();
    builder.Configuration.GetSection(RegistrationOptions.SectionName).Bind(registration);

    if (registration.VerificationTokenLifetimeMinutes < 1)
    {
        throw new InvalidOperationException(
            "Registration:VerificationTokenLifetimeMinutes must be at least 1, so issued links stay redeemable.");
    }

    if (registration.ResendCooldownSeconds < 0)
    {
        throw new InvalidOperationException(
            "Registration:ResendCooldownSeconds cannot be negative; 0 disables the cooldown.");
    }

    // The reset link has its own lifetime and cooldown, checked for the same reasons.
    var recovery = new RecoveryOptions();
    builder.Configuration.GetSection(RecoveryOptions.SectionName).Bind(recovery);

    if (recovery.ResetTokenLifetimeMinutes < 1)
    {
        throw new InvalidOperationException(
            "Recovery:ResetTokenLifetimeMinutes must be at least 1, so issued links stay redeemable.");
    }

    if (recovery.ResetCooldownSeconds < 0)
    {
        throw new InvalidOperationException(
            "Recovery:ResetCooldownSeconds cannot be negative; 0 disables the cooldown.");
    }

    // Both queues are bounded by configuration rather than growing without limit: a full mail queue
    // makes the account job worker wait, and a full job queue makes the API answer 503.
    var mailQueue = new MailQueueOptions();
    builder.Configuration.GetSection(MailQueueOptions.SectionName).Bind(mailQueue);

    if (mailQueue.Capacity < 1)
    {
        throw new InvalidOperationException(
            "MailQueue:Capacity must be at least 1; 0 would drop every message before it is queued.");
    }

    var accountJobs = new AccountJobOptions();
    builder.Configuration.GetSection(AccountJobOptions.SectionName).Bind(accountJobs);

    if (accountJobs.Capacity < 1)
    {
        throw new InvalidOperationException(
            "AccountJobs:Capacity must be at least 1; 0 would refuse every registration, resend and forgotten password.");
    }

    // Email delivery settings arrive from the environment or user secrets, never as literals in
    // application code, so every one of them is refused here at startup rather than discovered by
    // a failed send. Messages name the setting and how to set it, never the value.
    var emailOptions = new EmailOptions();
    builder.Configuration.GetSection(EmailOptions.SectionName).Bind(emailOptions);

    if (string.IsNullOrWhiteSpace(emailOptions.Host))
    {
        throw new InvalidOperationException(
            "Email:Host is not configured. Set it with 'dotnet user-secrets set Email:Host <host>' " +
            "(Development) or the Email__Host environment variable.");
    }

    if (emailOptions.Port is < 1 or > 65535)
    {
        throw new InvalidOperationException("Email:Port must be between 1 and 65535.");
    }

    if (string.IsNullOrWhiteSpace(emailOptions.FromAddress))
    {
        throw new InvalidOperationException(
            "Email:FromAddress is not configured. Set it with 'dotnet user-secrets set " +
            "Email:FromAddress <address>' (Development) or the Email__FromAddress environment variable.");
    }

    if (!MimeKit.MailboxAddress.TryParse(emailOptions.FromAddress, out _))
    {
        // Same parser as the sender, so a value that passes startup can never fail later inside
        // MailboxAddress.Parse on the send path. The message names the setting, never the value.
        throw new InvalidOperationException("Email:FromAddress must be a valid email address.");
    }

    // The link bases are absolute http(s) URLs so a message never embeds a relative or wrong-scheme
    // link; the values themselves stay out of the failure text.
    static bool IsAbsoluteHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var parsed) &&
        (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps);

    if (string.IsNullOrWhiteSpace(emailOptions.VerificationUrl) || !IsAbsoluteHttpUrl(emailOptions.VerificationUrl))
    {
        throw new InvalidOperationException(
            "Email:VerificationUrl must be configured as an absolute http or https URL, such as " +
            "'https://cv.example.com/verify-email'.");
    }

    if (string.IsNullOrWhiteSpace(emailOptions.ResetUrl) || !IsAbsoluteHttpUrl(emailOptions.ResetUrl))
    {
        throw new InvalidOperationException(
            "Email:ResetUrl must be configured as an absolute http or https URL, such as " +
            "'https://cv.example.com/reset-password'.");
    }

    // Credentials are a pair: one half alone can never authenticate, so startup refuses
    // half-configured login instead of letting it fail on the wire. Values stay out of the text.
    if (string.IsNullOrWhiteSpace(emailOptions.Username) != string.IsNullOrWhiteSpace(emailOptions.Password))
    {
        throw new InvalidOperationException(
            "Email:Username and Email:Password must both be set or both be left empty.");
    }

    // Unencrypted SMTP carries the LOGIN exchange in the clear, so a configured pair requires
    // the TLS upgrade; the development mailbox stays unauthenticated precisely because it has
    // no encryption to offer.
    if (!emailOptions.RequireTls &&
        (!string.IsNullOrWhiteSpace(emailOptions.Username) || !string.IsNullOrWhiteSpace(emailOptions.Password)))
    {
        throw new InvalidOperationException(
            "Email:Username and Email:Password require Email:RequireTls, so credentials are never sent in the clear.");
    }

    builder.Services.AddDbContext<ApplicationDbContext>(options => options.UseEncryptedSqlServer(connectionString));

    builder.Services.AddScoped<IUnitOfWork, UnitOfWork>();
    builder.Services.AddScoped<ICandidateRepository, CandidateRepository>();
    builder.Services.AddScoped<IDegreeRepository, DegreeRepository>();
    builder.Services.AddScoped<IUserRepository, UserRepository>();
    builder.Services.AddScoped<IKeyRotation, KeyRotation>();
    builder.Services.AddScoped<IAccountStatusService, AccountStatusService>();
    builder.Services.AddScoped<CurrentTenant>();
    builder.Services.AddScoped<ICurrentTenant>(provider => provider.GetRequiredService<CurrentTenant>());
    builder.Services.AddSingleton<IEmailService>(provider => new SmtpEmailService(emailOptions, provider.GetRequiredService<ILogger<SmtpEmailService>>()));
    builder.Services.AddSingleton<BoundedMailQueue>(provider =>
        new BoundedMailQueue(mailQueue.Capacity, provider.GetRequiredService<ILogger<BoundedMailQueue>>()));
    builder.Services.AddSingleton<IOutboundMailQueue>(provider => provider.GetRequiredService<BoundedMailQueue>());
    builder.Services.AddHostedService<MailDeliveryWorker>();

    // Registered after the mail worker on purpose: hosted services stop in reverse order, so the
    // jobs finishing at shutdown still find the mail queue being emptied.
    builder.Services.AddSingleton(new BoundedAccountJobQueue(accountJobs.Capacity));
    builder.Services.AddSingleton<IAccountJobQueue>(provider => provider.GetRequiredService<BoundedAccountJobQueue>());
    builder.Services.AddScoped<IAccountJobHandler, AccountJobHandler>();
    builder.Services.AddHostedService<AccountJobWorker>();
    builder.Services.AddScoped<IRefreshTokenRepository, RefreshTokenRepository>();

    builder.Services.AddScoped<ICandidateService, CandidateService>();
    builder.Services.AddScoped<IDegreeService, DegreeService>();

    builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection(AuthOptions.SectionName));
    builder.Services.Configure<BlindIndexOptions>(builder.Configuration.GetSection(BlindIndexOptions.SectionName));

    // Explicit work factor: hashing cost is a security decision, not a framework default.
    builder.Services.Configure<PasswordHasherOptions>(options => options.IterationCount = AuthLimits.Pbkdf2Iterations);
    builder.Services.AddScoped<IPasswordHasher<User>, PasswordHasher<User>>();

    // The login miss path verifies against this constant dummy hash so every failure costs one
    // password derivation. It is built from the REGISTERED IOptions<PasswordHasherOptions> - the
    // same configuration the DI hasher receives, no second options object - over a random
    // high-entropy password for a user that is never stored.
    builder.Services.AddSingleton(sp => new DummyPasswordHash(
        new PasswordHasher<User>(sp.GetRequiredService<IOptions<PasswordHasherOptions>>())
            .HashPassword(new User(), Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)))));

    builder.Services.AddSingleton(TimeProvider.System);
    builder.Services.AddScoped<ITokenProvider, JwtTokenProvider>();
    builder.Services.AddSingleton<IRefreshTokenGenerator, RefreshTokenGenerator>();
    builder.Services.AddSingleton<IEmailBlindIndex, EmailBlindIndex>();
    builder.Services.AddSingleton<EmailTokenService>();
    builder.Services.Configure<RegistrationOptions>(builder.Configuration.GetSection(RegistrationOptions.SectionName));
    builder.Services.Configure<RecoveryOptions>(builder.Configuration.GetSection(RecoveryOptions.SectionName));
    builder.Services.Configure<EmailOptions>(builder.Configuration.GetSection(EmailOptions.SectionName));
    builder.Services.AddScoped<IEmailVerificationTokenRepository, EmailVerificationTokenRepository>();
    builder.Services.AddScoped<IPasswordResetTokenRepository, PasswordResetTokenRepository>();
    builder.Services.AddScoped<IAuthService, AuthService>();

    builder.Services
        .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(options =>
        {
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = authOptions.Issuer,
                ValidateAudience = true,
                ValidAudience = authOptions.Audience,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(signingKeyBytes),
                // The API only ever issues HS256; anything else in an incoming token header means
                // a crafted or downgraded token, and the allow-list rejects it.
                ValidAlgorithms = new[] { SecurityAlgorithms.HmacSha256 },
                ValidateLifetime = true,
                // Small skew so slightly unsynchronized clocks do not reject fresh tokens; it is
                // not a lifetime extension.
                ClockSkew = TimeSpan.FromMinutes(1)
            };

            // Account status rides the signature check: an access token outliving its account
            // (closure deletes the row) or its activation (deactivation) must read and write
            // nothing. The query projects one bit from Users by primary key, so no protected
            // column is touched. A refusal here is a validation failure like any other, so the
            // challenge renders the identical 401 a forged token gets. The handler runs whenever
            // a bearer header arrives, even on routes that allow anonymous; a refusal there
            // simply leaves the request anonymous, which is why an outdated token riding in a
            // header cannot break login.
            options.Events = new JwtBearerEvents
            {
                OnTokenValidated = async context =>
                {
                    var idClaim = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
                    if (!int.TryParse(idClaim, out var userId))
                    {
                        context.Fail("Token carries no usable account identifier.");
                        return;
                    }

                    var accounts = context.HttpContext.RequestServices.GetRequiredService<IAccountStatusService>();
                    if (!await accounts.AcceptsRequestsAsync(userId, context.HttpContext.RequestAborted))
                    {
                        context.Fail("The account behind this token no longer accepts requests.");
                        return;
                    }

                    if (!context.HttpContext.RequestServices.GetRequiredService<CurrentTenant>().TrySet(context.Principal))
                    {
                        context.Fail("Token carries no usable tenant identifier.");
                    }
                }
            };
        });

    builder.Services.AddAuthorization();

    // Each anonymous concern carries its own budget, partitioned by source address: one machine
    // guessing passwords exhausts the login budget only; registration, verification and recovery
    // hold separate allowances. Refresh carries the session policy; logout counts only callers
    // without a valid access token.
    builder.Services.AddRateLimiter(options =>
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

        options.AddPolicy(RateLimitPolicy.Session, context =>
            RateLimitPartition.GetFixedWindowLimiter(
                RateLimitPolicy.PartitionKey(context.Connection.RemoteIpAddress),
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = rateLimits.SessionPermitLimit,
                    Window = TimeSpan.FromSeconds(rateLimits.SessionWindowSeconds),
                    QueueLimit = 0
                }));

        options.AddPolicy(RateLimitPolicy.Login, context =>
            RateLimitPartition.GetFixedWindowLimiter(
                RateLimitPolicy.PartitionKey(context.Connection.RemoteIpAddress),
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = rateLimits.LoginPermitLimit,
                    Window = TimeSpan.FromSeconds(rateLimits.LoginWindowSeconds),
                    QueueLimit = 0
                }));

        // Authentication has already run here, so a signed-in caller is known and never refused.
        options.AddPolicy(RateLimitPolicy.Logout, context => context.User.Identity?.IsAuthenticated == true
            ? RateLimitPartition.GetNoLimiter(RateLimitPolicy.SignedIn)
            : RateLimitPartition.GetFixedWindowLimiter(
                RateLimitPolicy.PartitionKey(context.Connection.RemoteIpAddress),
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = rateLimits.LogoutPermitLimit,
                    Window = TimeSpan.FromSeconds(rateLimits.LogoutWindowSeconds),
                    QueueLimit = 0
                }));

        options.AddPolicy(RateLimitPolicy.Registration, context =>
            RateLimitPartition.GetFixedWindowLimiter(
                RateLimitPolicy.PartitionKey(context.Connection.RemoteIpAddress),
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = rateLimits.RegisterPermitLimit,
                    Window = TimeSpan.FromSeconds(rateLimits.RegisterWindowSeconds),
                    QueueLimit = 0
                }));

        // Verify and resend share this budget; the per-account resend cooldown in the service
        // is the account-scoped limit an address partition cannot express.
        options.AddPolicy(RateLimitPolicy.Verification, context =>
            RateLimitPartition.GetFixedWindowLimiter(
                RateLimitPolicy.PartitionKey(context.Connection.RemoteIpAddress),
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = rateLimits.VerifyPermitLimit,
                    Window = TimeSpan.FromSeconds(rateLimits.VerifyWindowSeconds),
                    QueueLimit = 0
                }));

        // Forgot password and reset share this one.
        options.AddPolicy(RateLimitPolicy.Recovery, context =>
            RateLimitPartition.GetFixedWindowLimiter(
                RateLimitPolicy.PartitionKey(context.Connection.RemoteIpAddress),
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = rateLimits.RecoveryPermitLimit,
                    Window = TimeSpan.FromSeconds(rateLimits.RecoveryWindowSeconds),
                    QueueLimit = 0
                }));

        static RateLimitPartition<TKey> AtOnce<TKey>(TKey key, int permits)
            => RateLimitPartition.GetConcurrencyLimiter(
                key, _ => new ConcurrencyLimiterOptions { PermitLimit = permits, QueueLimit = 0 });

        options.AddPolicy(RateLimitPolicy.CvUpload,
            context => AtOnce(TenantRequestLimit.Tenant(context), rateLimits.CvUploadsPerTenant));

        options.AddPolicy(RateLimitPolicy.CvDownload,
            context => AtOnce(TenantRequestLimit.Tenant(context), rateLimits.CvDownloadsPerTenant));

        // An endpoint has one policy, so what comes on top of it is the global limiter: first the tenant's
        // request budget, then the CV transfers over all tenants. Tenant ids start at 1.
        options.GlobalLimiter = PartitionedRateLimiter.CreateChained(
            PartitionedRateLimiter.Create<HttpContext, int>(context => TenantRequestLimit.Covers(context.GetEndpoint())
                ? RateLimitPartition.GetTokenBucketLimiter(
                    TenantRequestLimit.Tenant(context),
                    _ => new TokenBucketRateLimiterOptions
                    {
                        TokenLimit = rateLimits.TenantTokenLimit,
                        TokensPerPeriod = 1,
                        ReplenishmentPeriod = TimeSpan.FromMinutes(1) / rateLimits.TenantTokensPerMinute,
                        QueueLimit = 0
                    })
                : RateLimitPartition.GetNoLimiter(0)),
            PartitionedRateLimiter.Create<HttpContext, string>(context => TenantRequestLimit.PolicyOf(context.GetEndpoint()) switch
            {
                RateLimitPolicy.CvUpload => AtOnce(RateLimitPolicy.CvUpload, rateLimits.CvUploadsTotal),
                RateLimitPolicy.CvDownload => AtOnce(RateLimitPolicy.CvDownload, rateLimits.CvDownloadsTotal),
                _ => RateLimitPartition.GetNoLimiter(string.Empty)
            }));

        // One line per tenant per minute.
        var warnings = PartitionedRateLimiter.Create<int, int>(tenant => RateLimitPartition.GetFixedWindowLimiter(
            tenant, _ => new FixedWindowRateLimiterOptions { PermitLimit = 1, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        options.OnRejected = (rejected, _) => TenantRequestLimit.OnRejected(rejected, warnings);
    });

    builder.Services.AddScoped<IDatabaseInitialiser, DatabaseInitialiser>();

    var allowedOrigins = AllowedOrigins.Parse(
        builder.Configuration.GetSection(AllowedOrigins.SectionName).Get<string[]>() ?? []);
    InsecureCookieGuard.Check(authOptions.AllowInsecureRefreshCookie, allowedOrigins);
    builder.Services.AddSingleton(allowedOrigins);

    AllowedHostsGuard.Check(builder.Configuration[AllowedHostsGuard.SettingName]);

    // Client-address forwarding: X-Forwarded-* headers are honoured only when the TCP peer is
    // a proxy named in configuration. From any other source the headers are ignored outright, so
    // an arbitrary sender cannot forge its way into a different rate-limit partition.
    var proxyOptions = new TrustedProxyOptions();
    builder.Configuration.GetSection(TrustedProxyOptions.SectionName).Bind(proxyOptions);
    var trustedProxies = TrustedProxies.Parse(proxyOptions.Proxies);

    var forwardedHeaders = new ForwardedHeadersOptions
    {
        ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
    };
    // Clear every default: the option type ships loopback entries pre-trusted, and a
    // forgotten list here would silently honour forged headers from the machine itself.
    forwardedHeaders.KnownNetworks.Clear();
    forwardedHeaders.KnownProxies.Clear();
    forwardedHeaders.KnownIPNetworks.Clear();

    foreach (var address in trustedProxies.Addresses)
    {
        forwardedHeaders.KnownProxies.Add(address);
    }

    foreach (var network in trustedProxies.Networks)
    {
        forwardedHeaders.KnownIPNetworks.Add(network);
    }

    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen();

    var app = builder.Build();

    if (args is [RotateKeysCommand.Name])
    {
        return await RotateKeysCommand.RunAsync(app.Services);
    }

    // Mint the dummy login hash now, from the registered options, before the host accepts a
    // request: the first failed login must not pay the setup and no failure may look cheap.
    _ = app.Services.GetRequiredService<DummyPasswordHash>();

    Log.Information("CVManagement API starting in {Environment} environment", app.Environment.EnvironmentName);

    // First in the pipeline: everything downstream - request logging, authentication, the rate
    // limiter partitions - must see the real client address when a trusted proxy forwarded it.
    // Register the middleware only when proxies are configured. Without a configured proxy
    // there is nothing to attest, and the framework itself skips the trust check when a
    // request carries no peer address at all (pipes, sockets, TestServer) - registering an
    // empty trust list would therefore honour forged headers instead of ignoring them.
    if (trustedProxies.Any)
    {
        app.UseForwardedHeaders(forwardedHeaders);
    }

    app.UseExceptionHandler();

    app.UseSerilogRequestLogging(options =>
    {
        // A tenant over its budget has its own log line, so its refused requests write none.
        var usual = options.GetLevel;
        options.GetLevel = (context, elapsed, error)
            => TenantRequestLimit.Refused(context) ? LogEventLevel.Verbose : usual(context, elapsed, error);
    });

    using (var scope = app.Services.CreateScope())
    {
        await scope.ServiceProvider.GetRequiredService<IDatabaseInitialiser>().InitialiseAsync();
    }

    if (app.Environment.IsDevelopment())
    {
        app.UseSwagger();
        app.UseSwaggerUI();
    }

    // No CORS policy by design: the browser reaches the API through the same origin that served
    // the app (nginx in compose, the Vite dev server in development), and the routes marked
    // RequireAllowedOrigin are guarded by the Origin check instead. Swagger UI in Development still
    // loads and lists the API - it is served by this very host - but try-it-out sends that page's
    // origin, so exercising those routes from Swagger requires the API's own origin in
    // 'Cors:AllowedOrigins'.

    app.UseAuthentication();

    app.UseAuthorization();

    // Before the limiter, so a request refused for its Origin spends nobody's budget.
    app.UseMiddleware<AuthOriginMiddleware>();

    app.UseRateLimiter();

    app.MapControllers();

    app.MapHealthChecks("/health");

    await app.RunAsync();

    return 0;
}
catch (Exception ex)
{
    Log.Fatal(ex, "Host terminated unexpectedly");
    throw;
}
finally
{
    await Log.CloseAndFlushAsync();
}

public partial class Program;
