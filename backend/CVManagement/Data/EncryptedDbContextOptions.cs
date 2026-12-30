using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace CVManagement.Data;

/// Options wiring for the encrypted store. Anything that builds an ApplicationDbContext goes through
/// here, so the encryption-aware model cache key, the opening of protected values and the failure log lines
/// are never configured in one place and forgotten in another.
internal static class EncryptedDbContextOptions
{
    public static DbContextOptionsBuilder UseEncryptedSqlServer(
        this DbContextOptionsBuilder builder,
        string connectionString)
    {
        builder.UseSqlServer(connectionString);
        builder.ReplaceService<IModelCacheKeyFactory, EncryptedModelCacheKeyFactory>();
        builder.ConfigureWarnings(warnings => warnings.Ignore(CoreEventId.SaveChangesFailed, RelationalEventId.CommandError));
        builder.AddInterceptors(DatabaseFailureLog.Instance, ProtectedValuesInterceptor.Instance);

        return builder;
    }
}
