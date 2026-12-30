using System.Diagnostics.CodeAnalysis;

namespace CVManagement.Entities;

/// A file that is stored encrypted for one tenant. Assigning a plain value is enough: the save adds the
/// tenant of the row. From the database it comes sealed, and it can be read only once it was opened with
/// the tenant of its row. The array is not copied, so it must never be edited in place.
public sealed class ProtectedBytes
{
    private readonly byte[]? _value;
    private readonly int? _tenantId;

    private ProtectedBytes(byte[]? value, int? tenantId, byte[]? payload, string? column)
    {
        _value = value;
        _tenantId = tenantId;
        Payload = payload;
        Column = column;
    }

    public byte[] Value => _value ?? throw new InvalidOperationException($"{Column} was read without being opened.");

    internal int TenantId => _tenantId ?? throw new InvalidOperationException("A protected value cannot be stored without a tenant.");

    /// Set only while the value is sealed, with the column it was read from.
    internal byte[]? Payload { get; }

    internal string? Column { get; }

    [return: NotNullIfNotNull(nameof(value))]
    public static implicit operator ProtectedBytes?(byte[]? value) => value is null ? null : new(value, null, null, null);

    internal static ProtectedBytes Sealed(byte[] payload, string column) => new(null, null, payload, column);

    internal ProtectedBytes For(int tenantId) => new(Value, tenantId, null, null);

    /// EF Core compares with this to see what changed, so writing the same value again changes nothing.
    public override bool Equals(object? obj)
        => ReferenceEquals(this, obj) || (obj is ProtectedBytes other && _value is not null && other._value is not null && _value.AsSpan().SequenceEqual(other._value));

    public override int GetHashCode() => _value?.Length ?? 0;

    /// Never the value, so that it cannot reach a log or a message by accident.
    public override string ToString() => "[protected]";
}
