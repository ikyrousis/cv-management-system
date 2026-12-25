namespace CVManagement.Validation;

/// Single declaration of the account rules shared by every auth surface.
public static class AuthLimits
{
    /// Length over composition, per current guidance: no forced character classes.
    public const int PasswordMinLength = 12;

    public const int PasswordMaxLength = 128;

    public const int DefaultAccessTokenLifetimeMinutes = 15;

    /// Raw refresh-token entropy: 256 bits of CSPRNG output, base64url-encoded on the wire.
    public const int RefreshTokenByteLength = 32;

    /// Lifetime of the rotating refresh credential: how long an abandoned device keeps access.
    /// Every use issues a new window, up to the session cap below.
    public const int DefaultRefreshTokenLifetimeDays = 7;

    /// Absolute session length, counted from the login. Rotation never extends it.
    public const int DefaultSessionLifetimeDays = 30;

    /// How long after a rotation the token it replaced may still be exchanged, once, for a browser
    /// that never received the answer. Longer than the frontend's refresh timeout, so a refresh that
    /// timed out can still be retried.
    public const int DefaultRefreshGraceSeconds = 10;

    /// The grace is also how long a stolen token can be used without tripping containment at once,
    /// so it stays short.
    public const int MaxRefreshGraceSeconds = 60;

    /// Deliberate work factor for PBKDF2. Raise with hardware review; never lower it silently.
    public const int Pbkdf2Iterations = 220_000;
}
