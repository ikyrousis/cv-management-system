using CVManagement.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace CVManagement.Data;

/// The account-status read, kept in the persistence layer like every other statement over the
/// store. The projection selects only User.IsActive: the query never materializes a row, so the
/// encrypted columns are not read and their converters never run.
internal sealed class AccountStatusService : IAccountStatusService
{
    private readonly ApplicationDbContext _context;

    public AccountStatusService(ApplicationDbContext context) => _context = context;

    public Task<bool> AcceptsRequestsAsync(int userId, CancellationToken cancellationToken = default)
        => _context.Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.IsActive)
            .AnyAsync(active => active, cancellationToken);
}
