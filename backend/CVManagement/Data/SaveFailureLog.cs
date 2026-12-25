using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;

namespace CVManagement.Data;

/// Stands in for EF Core's own "save failed" log line, which prints the whole database error: for a
/// duplicate key that error quotes the key, and on Users the key is the email lookup digest. This
/// line names the exception type and the SQL error number only.
internal sealed class SaveFailureLog : SaveChangesInterceptor
{
    public static readonly SaveFailureLog Instance = new();

    private SaveFailureLog()
    {
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData) => Write(eventData);

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Write(eventData);

        return Task.CompletedTask;
    }

    private static void Write(DbContextErrorEventData eventData)
    {
        var error = eventData.Exception;
        var sqlError = error as SqlException ?? error.InnerException as SqlException;

        eventData.Context?.GetService<ILoggerFactory>().CreateLogger<SaveFailureLog>().LogError(
            "Saving to the database failed ({ExceptionType}, SQL error {SqlErrorNumber}).",
            error.GetType().Name, sqlError?.Number);
    }
}
