using System.ComponentModel.DataAnnotations;
using CVManagement.Validation;

namespace CVManagement.DTOs;

/// Credentials for the login endpoint: the account email address and the password. The address
/// is trimmed before validation because it is a lookup input; the password is deliberately not
/// trimmed: spaces can be legitimate password characters, so trimming would silently change the
/// credential. Login resolves the account through the blind-index digest of the address; the
/// stored email is never a SQL predicate.
public sealed class LoginRequest
{
    private string _email = string.Empty;

    [Required(ErrorMessage = "Email is required")]
    [StringLength(100, ErrorMessage = "Email cannot exceed 100 characters")]
    [RegularExpression(Patterns.Email, ErrorMessage = "Please enter a valid email address (emailname@domain.com)")]
    public string Email
    {
        get => _email;
        set => _email = value?.Trim() ?? string.Empty;
    }

    [Required(ErrorMessage = "Password is required")]
    [StringLength(AuthLimits.PasswordMaxLength, MinimumLength = AuthLimits.PasswordMinLength,
        ErrorMessage = "Password must be at least 12 characters")]
    public string Password { get; set; } = string.Empty;
}

/// The access half of a session: a short-lived bearer token and its expiry. The refresh half is
/// issued alongside it and travels only in the combined TokenResponse.
public sealed record AccessTokenResponse(string Token, DateTime ExpiresAtUtc);

/// The full session the auth endpoints hand out: a short-lived access token plus the single-use
/// refresh credential that replaces it. The refresh token is shown once here and never stored.
public sealed record TokenResponse(
    string Token,
    DateTime ExpiresAtUtc,
    string RefreshToken,
    DateTime RefreshExpiresAtUtc);

/// The refresh endpoint's contract: the opaque credential issued with the previous session.
/// It is sent exactly as received, because it is an opaque credential, not text to normalize.
public sealed class RefreshRequest
{
    [Required(ErrorMessage = "Refresh token is required")]
    public string RefreshToken { get; set; } = string.Empty;
}

/// Self-service account creation. There is no username field by design: the email address IS the
/// account, and the blind-index digest of it is the login identifier.
public sealed class RegisterRequest
{
    private string _email = string.Empty;

    [Required(ErrorMessage = "Email is required")]
    [StringLength(100, ErrorMessage = "Email cannot exceed 100 characters")]
    [RegularExpression(Patterns.Email, ErrorMessage = "Please enter a valid email address (emailname@domain.com)")]
    public string Email
    {
        get => _email;
        set => _email = value?.Trim() ?? string.Empty;
    }

    [Required(ErrorMessage = "Password is required")]
    [StringLength(AuthLimits.PasswordMaxLength, MinimumLength = AuthLimits.PasswordMinLength,
        ErrorMessage = "Password must be at least 12 characters")]
    public string Password { get; set; } = string.Empty;
}

/// Account closure confirmation: the current password, and nothing else. The account comes
/// from the caller's claim, so the body can name no target.
public sealed class CloseAccountRequest
{
    [Required(ErrorMessage = "Password is required")]
    [StringLength(AuthLimits.PasswordMaxLength, MinimumLength = AuthLimits.PasswordMinLength,
        ErrorMessage = "Password must be between 12 and 128 characters")]
    public string Password { get; set; } = string.Empty;
}

/// The raw verification value from the email link. Only its SHA-256 digest is looked up.
public sealed class VerifyRequest
{
    [Required(ErrorMessage = "Token is required")]
    [StringLength(64, ErrorMessage = "Token is not valid")]
    public string Token { get; set; } = string.Empty;
}

/// Resend body carrying only the address; the per-account cooldown, not this request, decides
/// whether a new message goes out, and the response is identical either way.
public sealed class ResendRequest
{
    private string _email = string.Empty;

    [Required(ErrorMessage = "Email is required")]
    [StringLength(100, ErrorMessage = "Email cannot exceed 100 characters")]
    [RegularExpression(Patterns.Email, ErrorMessage = "Please enter a valid email address (emailname@domain.com)")]
    public string Email
    {
        get => _email;
        set => _email = value?.Trim() ?? string.Empty;
    }
}
