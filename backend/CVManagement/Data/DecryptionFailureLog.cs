using CVManagement.Abstractions;

namespace CVManagement.Data;

/// The one log line for a stored value that was refused: where it is and why, never the value or a key.
internal static class DecryptionFailureLog
{
    public static void Write(ILogger logger, string table, int rowId, DecryptionFailedException failure)
        => logger.LogError(
            "Security event: stored value refused, table {Table}, column {Column}, row {RowId}, reason: {Reason}",
            table, failure.Column[(failure.Column.IndexOf('.') + 1)..], rowId, failure.Reason);
}
