using System.Diagnostics.CodeAnalysis;

namespace CVManagement.Entities;

/// A text that is stored encrypted for one tenant. Assigning a plain value is enough: the save adds the
/// tenant of the row. From the database it comes sealed, and it can be read only once it was opened with
/// the tenant of its row.
public sealed class ProtectedText
{
    private readonly string? _value;
    private readonly int? _tenantId;

    private ProtectedText(string? value, int? tenantId, string? payload, string? column)
    {
        _value = value;
        _tenantId = tenantId;
        Payload = payload;
        Column = column;
    }

    public string Value => _value ?? throw new InvalidOperationException($"{Column} was read without being opened.");

    internal int TenantId => _tenantId ?? throw new InvalidOperationException("A protected value cannot be stored without a tenant.");

    /// Set only while the value is sealed, with the column it was read from.
    internal string? Payload { get; }

    internal string? Column { get; }

    [return: NotNullIfNotNull(nameof(value))]
    public static implicit operator ProtectedText?(string? value) => value is null ? null : new(value, null, null, null);

    internal static ProtectedText Sealed(string payload, string column) => new(null, null, payload, column);

    internal ProtectedText For(int tenantId) => new(Value, tenantId, null, null);

    /// EF Core compares with this to see what changed, so writing the same value again changes nothing.
    public override bool Equals(object? obj)
        => ReferenceEquals(this, obj) || (obj is ProtectedText other && _value is not null && other._value is not null && _value == other._value);

    public override int GetHashCode() => _value?.GetHashCode() ?? 0;

    /// Never the value, so that it cannot reach a log or a message by accident.
    public override string ToString() => "[protected]";
}
