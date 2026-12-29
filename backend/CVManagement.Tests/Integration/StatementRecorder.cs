using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace CVManagement.Tests.Integration;

/// The text of every statement EF Core sends, for tests that compare what two requests cost.
internal sealed class StatementRecorder : DbCommandInterceptor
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

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Seen.Add(command.CommandText);

        return ValueTask.FromResult(result);
    }
}
