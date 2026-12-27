using CVManagement.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace CVManagement.Repositories;

/// Everything that changes an existing account, its sessions or its links runs in one of these. The
/// account's named lock is the first thing taken, so changes to one account run one after the other.
///
/// Whoever waits for it holds nothing yet, so there is no circle to close. That is lost as soon as one
/// path locks something else first or skips this. The lock is a name and not the account's row because
/// SQL Server locks the row by itself too, for the foreign key of every stored session and link.
///
/// Different accounts have different locks, so statements in here must not touch another account's
/// rows. See AccountRows.
internal static class AccountTransaction
{
    private const int MaxRetries = 2;
    private const int DeadlockVictim = 1205;

    /// Runs the change, which commits for itself; returning without a commit undoes it. A safety net
    /// repeats it when SQL Server picked it as a deadlock victim, the one error that says the whole
    /// transaction is already rolled back and may simply run again. The change must therefore hold
    /// every write and nothing that cannot be repeated.
    public static async Task<T> RunAsync<T>(
        ApplicationDbContext context, int userId, Func<IDbContextTransaction, Task<T>> change, CancellationToken cancellationToken)
    {
        for (var retries = 0; ; retries++)
        {
            try
            {
                await using var transaction = await BeginAsync(context, userId, cancellationToken);
                return await change(transaction);
            }
            catch (Exception ex) when (retries < MaxRetries && WasDeadlockVictim(ex))
            {
                // Tried again above.
            }
        }
    }

    /// The same start without the retry, for the background worker: it repeats a failed job as a whole.
    public static async Task<IDbContextTransaction> BeginAsync(
        ApplicationDbContext context, int userId, CancellationToken cancellationToken)
    {
        var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            // Held until the transaction ends. A refusal is a return value, not an error, so it is
            // turned into one: going on without the lock would be worse than failing.
            await context.Database.ExecuteSqlAsync(
                $"""
                DECLARE @outcome int;
                EXEC @outcome = sp_getapplock @Resource = {$"account:{userId}"}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = -1;
                IF @outcome < 0 THROW 50000, 'The account lock was not granted.', 1;
                """, cancellationToken);
            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    /// EF Core wraps the error once when an update fails and twice when a save does.
    private static bool WasDeadlockVictim(Exception? ex)
        => ex is SqlException { Number: DeadlockVictim } || (ex is not null && WasDeadlockVictim(ex.InnerException));
}
