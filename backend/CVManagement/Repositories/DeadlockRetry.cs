using Microsoft.Data.SqlClient;

namespace CVManagement.Repositories;

/// Repeats a change that SQL Server picked as a deadlock victim, the one error that says the whole
/// transaction is already rolled back and may simply run again. The change must therefore hold every
/// write and nothing that cannot be repeated.
internal static class DeadlockRetry
{
    private const int MaxRetries = 2;
    private const int DeadlockVictim = 1205;

    public static async Task<T> RunAsync<T>(Func<Task<T>> change)
    {
        for (var retries = 0; ; retries++)
        {
            try
            {
                return await change();
            }
            catch (Exception ex) when (retries < MaxRetries && WasDeadlockVictim(ex))
            {
                // Tried again above.
            }
        }
    }

    /// EF Core wraps the error once when an update fails and twice when a save does.
    private static bool WasDeadlockVictim(Exception? ex)
        => ex is SqlException { Number: DeadlockVictim } || (ex is not null && WasDeadlockVictim(ex.InnerException));
}
