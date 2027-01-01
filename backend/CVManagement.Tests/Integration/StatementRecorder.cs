using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace CVManagement.Tests.Integration;

/// The text of every statement EF Core sends, and how its transactions end, for tests that compare what
/// two requests cost. The end matters because only a commit writes the log to disk.
internal sealed class StatementRecorder : DbCommandInterceptor, IDbTransactionInterceptor
{
    public List<string> Seen { get; } = [];

    // EF Core runs its queries and its inserts as readers here, and the account lock as a
    // non-query.
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Seen.Add(command.CommandText);

        return ValueTask.FromResult(result);
    }

    // No request reads synchronously. Recorded all the same, so that one that did would not go unseen.
    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Seen.Add(command.CommandText);

        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Seen.Add(command.CommandText);

        return ValueTask.FromResult(result);
    }

    public ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData,
        InterceptionResult result, CancellationToken cancellationToken = default)
    {
        Seen.Add("COMMIT");

        return ValueTask.FromResult(result);
    }

    public ValueTask<InterceptionResult> TransactionRollingBackAsync(DbTransaction transaction, TransactionEventData eventData,
        InterceptionResult result, CancellationToken cancellationToken = default)
    {
        Seen.Add("ROLLBACK");

        return ValueTask.FromResult(result);
    }

    public ValueTask<InterceptionResult> CreatingSavepointAsync(DbTransaction transaction, TransactionEventData eventData,
        InterceptionResult result, CancellationToken cancellationToken = default)
    {
        Seen.Add("SAVEPOINT");

        return ValueTask.FromResult(result);
    }

    public ValueTask<InterceptionResult> RollingBackToSavepointAsync(DbTransaction transaction, TransactionEventData eventData,
        InterceptionResult result, CancellationToken cancellationToken = default)
    {
        Seen.Add("ROLLBACK TO SAVEPOINT");

        return ValueTask.FromResult(result);
    }
}
