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

/// The access half of a session: a short-lived bearer token and its expiry.
public sealed record AccessTokenResponse(string Token, DateTime ExpiresAtUtc);

/// The only session view a browser gets: the access token and its expiry. The refresh
/// credential never appears in any response body - it travels exclusively in an HttpOnly
/// cookie set by login and refresh and cleared by logout and by any failed refresh.
public sealed record TokenResponse(string Token, DateTime ExpiresAtUtc);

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

/// Forgot-password body carrying only the address; the response is the same whatever it belongs to.
public sealed class ForgotPasswordRequest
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

/// The raw value from the reset link and the password to set. The token alone names the account.
public sealed class ResetPasswordRequest
{
    [Required(ErrorMessage = "Token is required")]
    [StringLength(64, ErrorMessage = "Token is not valid")]
    public string Token { get; set; } = string.Empty;

    [Required(ErrorMessage = "Password is required")]
    [StringLength(AuthLimits.PasswordMaxLength, MinimumLength = AuthLimits.PasswordMinLength,
        ErrorMessage = "Password must be between 12 and 128 characters")]
    public string NewPassword { get; set; } = string.Empty;
}

/// Password change while signed in. The account comes from the caller's claim, so the body can
/// name no target.
public sealed class ChangePasswordRequest
{
    [Required(ErrorMessage = "Current password is required")]
    [StringLength(AuthLimits.PasswordMaxLength, MinimumLength = AuthLimits.PasswordMinLength,
        ErrorMessage = "Password must be between 12 and 128 characters")]
    public string CurrentPassword { get; set; } = string.Empty;

    [Required(ErrorMessage = "New password is required")]
    [StringLength(AuthLimits.PasswordMaxLength, MinimumLength = AuthLimits.PasswordMinLength,
        ErrorMessage = "Password must be between 12 and 128 characters")]
    public string NewPassword { get; set; } = string.Empty;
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
