using CVManagement.Abstractions;
using CVManagement.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace CVManagement.Repositories;

internal sealed class UnitOfWork : IUnitOfWork
{
    private readonly ApplicationDbContext _context;

    public UnitOfWork(ApplicationDbContext context) => _context = context;

    public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            // The context keeps its changes when a save fails, so a retry sends the same ones.
            return await DeadlockRetry.RunAsync(() => _context.SaveChangesAsync(cancellationToken));
        }
        catch (DbUpdateConcurrencyException ex)
        {
            // The only concurrency token is the tenant, which never changes, so the row itself is gone.
            throw new MissingRowException("A row that the change is for does not exist.", ex);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            throw new UniqueConstraintViolationException("A database uniqueness constraint was violated.", ex);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 547 })
        {
            throw new ReferenceViolationException("A row that the change refers to does not exist.", ex);
        }
    }
}
