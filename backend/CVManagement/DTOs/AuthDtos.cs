using System.ComponentModel.DataAnnotations;
using CVManagement.Validation;

namespace CVManagement.DTOs;

/// Credentials for the login endpoint. The password is deliberately not trimmed: spaces can be
/// legitimate password characters, so trimming would silently change the credential.
public sealed class LoginRequest
{
    private string _username = string.Empty;

    [Required(ErrorMessage = "Username is required")]
    [StringLength(AuthLimits.UsernameMaxLength, MinimumLength = AuthLimits.UsernameMinLength,
        ErrorMessage = "Username must be between 3 and 50 characters")]
    [RegularExpression(Patterns.Username,
        ErrorMessage = "Username may contain letters, digits, dots, underscores and hyphens only")]
    public string Username
    {
        get => _username;
        set => _username = value?.Trim() ?? string.Empty;
    }

    [Required(ErrorMessage = "Password is required")]
    [StringLength(AuthLimits.PasswordMaxLength, MinimumLength = AuthLimits.PasswordMinLength,
        ErrorMessage = "Password must be at least 12 characters")]
    public string Password { get; set; } = string.Empty;
}

/// Same shape as login, kept separate so the bootstrap endpoint states its own contract.
public sealed class BootstrapRequest
{
    private string _username = string.Empty;

    [Required(ErrorMessage = "Username is required")]
    [StringLength(AuthLimits.UsernameMaxLength, MinimumLength = AuthLimits.UsernameMinLength,
        ErrorMessage = "Username must be between 3 and 50 characters")]
    [RegularExpression(Patterns.Username,
        ErrorMessage = "Username may contain letters, digits, dots, underscores and hyphens only")]
    public string Username
    {
        get => _username;
        set => _username = value?.Trim() ?? string.Empty;
    }

    [Required(ErrorMessage = "Password is required")]
    [StringLength(AuthLimits.PasswordMaxLength, MinimumLength = AuthLimits.PasswordMinLength,
        ErrorMessage = "Password must be at least 12 characters")]
    public string Password { get; set; } = string.Empty;
}

/// Account creation is an admin action, never self-registration, hence the role is chosen here.
public sealed class CreateUserRequest
{
    private string _username = string.Empty;

    [Required(ErrorMessage = "Username is required")]
    [StringLength(AuthLimits.UsernameMaxLength, MinimumLength = AuthLimits.UsernameMinLength,
        ErrorMessage = "Username must be between 3 and 50 characters")]
    [RegularExpression(Patterns.Username,
        ErrorMessage = "Username may contain letters, digits, dots, underscores and hyphens only")]
    public string Username
    {
        get => _username;
        set => _username = value?.Trim() ?? string.Empty;
    }

    [Required(ErrorMessage = "Password is required")]
    [StringLength(AuthLimits.PasswordMaxLength, MinimumLength = AuthLimits.PasswordMinLength,
        ErrorMessage = "Password must be at least 12 characters")]
    public string Password { get; set; } = string.Empty;

    [Required(ErrorMessage = "Role is required")]
    public string Role { get; set; } = string.Empty;
}

/// Admin reset contract. The caller's authorization is the proof, so there is no current-password
/// field by design: the same trust that creates accounts and chooses their first passwords sets
/// their replacements. Like every password contract, the value is never trimmed.
public sealed class ResetPasswordRequest
{
    [Required(ErrorMessage = "New password is required")]
    [StringLength(AuthLimits.PasswordMaxLength, MinimumLength = AuthLimits.PasswordMinLength,
        ErrorMessage = "New password must be at least 12 characters")]
    public string NewPassword { get; set; } = string.Empty;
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

/// The projection every user surface answers with; the password hash never leaves persistence.
public sealed record UserDto(int Id, string Username, string Role, bool IsActive);

/// Self-service account creation. There is no username field by design: the account's login
/// identifier becomes the email address when the username path is removed, and the stored
/// placeholder is a generated value no caller supplies; it is visible in the admin user list
/// until the username column is removed, and it is not a login identifier either way.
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
