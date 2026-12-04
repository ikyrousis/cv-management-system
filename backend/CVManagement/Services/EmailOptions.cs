namespace CVManagement.Services;

/// Email delivery settings, bound from configuration and validated at startup. No development URL
/// and no SMTP address has a built-in value in application code: presence comes from the
/// environment, user secrets or compose, and startup refuses anything missing or malformed.
public sealed class EmailOptions
{
    public const string SectionName = "Email";

    /// SMTP server. In the compose stack this is the mailpit service name; Mailpit itself is a
    /// dev-profile container and never a production dependency.
    public string Host { get; set; } = string.Empty;

    public int Port { get; set; } = 25;

    /// The From address of every message the API sends.
    public string FromAddress { get; set; } = string.Empty;

    /// Absolute http(s) frontend URLs for the verification and reset links embedded in emails.
    /// They arrive with the registration and recovery flows; the settings exist now so the
    /// provider never grows a literal later.
    public string VerificationUrl { get; set; } = string.Empty;

    public string ResetUrl { get; set; } = string.Empty;

    /// Optional SMTP login. Startup requires Username and Password as a pair and refuses the pair
    /// entirely while RequireTls is off, so credentials never travel in the clear.
    public string Username { get; set; } = string.Empty;

    public string Password { get; set; } = string.Empty;

    /// True by default: the server must upgrade to TLS via STARTTLS or the send fails. False
    /// connects without encryption, a mode reserved for the loopback development mailbox.
    public bool RequireTls { get; set; } = true;
}
