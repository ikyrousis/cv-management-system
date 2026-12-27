namespace CVManagement.Validation;

/// Bound from the Registration configuration section: the lifetime of issued verification
/// links and the per-account resend cooldown. Kept separate from AuthOptions because the refresh
/// window (seven days) must not be shortened to reuse its single lifetime field.
public sealed class RegistrationOptions
{
    public const string SectionName = "Registration";

    /// Minutes an issued verification token stays redeemable. Validated at startup, at least 1.
    public int VerificationTokenLifetimeMinutes { get; set; } = 240;

    /// Minimum seconds between verification emails to the same account. Validated at startup,
    /// never negative; 0 allows immediate resend (the development posture).
    public int ResendCooldownSeconds { get; set; } = 60;
}
