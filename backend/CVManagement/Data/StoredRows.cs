namespace CVManagement.Data;

/// The encrypted columns as they are stored, without the converters. Read-only: key rotation looks at
/// the first bytes to see which key wrote a value, and never has to load a whole CV for that.
internal sealed class StoredCandidate
{
    public int Id { get; set; }

    public int TenantId { get; set; }

    public string FirstName { get; set; } = string.Empty;

    public string LastName { get; set; } = string.Empty;

    public string Email { get; set; } = string.Empty;

    public string? Mobile { get; set; }

    public string? CVFileName { get; set; }

    public byte[]? CVFile { get; set; }
}

internal sealed class StoredUser
{
    public int Id { get; set; }

    public string Email { get; set; } = string.Empty;

    public string PasswordHash { get; set; } = string.Empty;
}
