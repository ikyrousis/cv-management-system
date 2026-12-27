namespace CVManagement.Validation;

/// Bound from the Recovery configuration section. Separate from RegistrationOptions because a reset
/// link opens the account, while a verification link only confirms an address, so it lives shorter.
public sealed class RecoveryOptions
{
    public const string SectionName = "Recovery";

    /// Minutes an issued reset token stays redeemable. Validated at startup, at least 1.
    public int ResetTokenLifetimeMinutes { get; set; } = 15;

    /// Minimum seconds between reset emails to the same account. Validated at startup, never
    /// negative; 0 turns the cooldown off.
    public int ResetCooldownSeconds { get; set; } = 60;
}
