using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;

namespace CVManagement.Data;

/// Stands in for EF Core's own "save failed" and "command failed" log lines. The first prints the whole
/// database error: for a duplicate key that error quotes the key, and on Users the key is the email
/// lookup digest. And it logs both as errors, although most such failures are two requests getting in
/// each other's way, which the repositories handle.
internal sealed class DatabaseFailureLog : DbCommandInterceptor, ISaveChangesInterceptor
{
    public static readonly DatabaseFailureLog Instance = new();

    private DatabaseFailureLog()
    {
    }

    public void SaveChangesFailed(DbContextErrorEventData eventData) => WriteSave(eventData);

    public Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        WriteSave(eventData);

        return Task.CompletedTask;
    }

    public override void CommandFailed(DbCommand command, CommandErrorEventData eventData) => WriteCommand(eventData);

    public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        WriteCommand(eventData);

        return Task.CompletedTask;
    }

    /// For a command that a repository runs itself. Its text comes from EF Core and holds no values either.
    public static void CommandFailed(ApplicationDbContext context, DbCommand command, DbException error)
        => WriteCommand(Logger(context), error, command.CommandText);

    private static void WriteSave(DbContextErrorEventData eventData)
    {
        var number = SqlErrorNumber(eventData.Exception);

        Logger(eventData.Context)?.Log(IsCollision(number) ? LogLevel.Warning : LogLevel.Error,
            "Saving to the database failed ({ExceptionType}, SQL error {SqlErrorNumber}).",
            eventData.Exception.GetType().Name, number);
    }

    private static void WriteCommand(CommandErrorEventData eventData)
    {
        // The save that sent it fails too and has its own line.
        if (eventData.CommandSource == CommandSource.SaveChanges)
        {
            return;
        }

        // EF Core's text for logs, which holds no values.
        WriteCommand(Logger(eventData.Context), eventData.Exception, eventData.LogCommandText);
    }

    private static void WriteCommand(ILogger? logger, Exception error, string statement)
    {
        var number = SqlErrorNumber(error);
        if (IsCollision(number))
        {
            logger?.LogWarning("A database command failed ({ExceptionType}, SQL error {SqlErrorNumber}).", error.GetType().Name, number);
            return;
        }

        logger?.LogError("A database command failed ({ExceptionType}, SQL error {SqlErrorNumber}): {Statement}", error.GetType().Name, number, statement);
    }

    /// A reference to a missing or used row, a duplicate key, a deadlock. One that nobody handles still
    /// ends its request with a 500, and the exception handler logs that as an error.
    private static bool IsCollision(int? sqlErrorNumber) => sqlErrorNumber is 547 or 2601 or 2627 or 1205;

    /// EF Core wraps the database's error once or twice.
    private static int? SqlErrorNumber(Exception? error)
        => error is null ? null : error is SqlException sql ? sql.Number : SqlErrorNumber(error.InnerException);

    private static ILogger? Logger(DbContext? context)
        => context?.GetService<ILoggerFactory>().CreateLogger<DatabaseFailureLog>();
}
