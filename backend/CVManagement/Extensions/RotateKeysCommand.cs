using CVManagement.Abstractions;

namespace CVManagement.Extensions;

/// `rotate-keys`: runs instead of the API and may run while the API serves requests. The exit code is 0
/// only if nothing is left that needs the previous key.
internal static class RotateKeysCommand
{
    public const string Name = "rotate-keys";

    public static async Task<int> RunAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(RotateKeysCommand).FullName!);

        var rewritten = await SumAsync(services,
            rotation => rotation.RewriteAccountsAsync(cancellationToken),
            (rotation, tenant) => rotation.RewriteCandidatesAsync(tenant, cancellationToken), cancellationToken);

        // A second look, because an API that still runs with the old settings may have written since.
        var left = await SumAsync(services,
            rotation => rotation.CountOldAccountsAsync(cancellationToken),
            (rotation, tenant) => rotation.CountOldCandidatesAsync(tenant, cancellationToken), cancellationToken);

        if (left > 0)
        {
            logger.LogError("Key rotation is not finished: {Rewritten} rows rewritten, {Left} rows left. Keep the previous key.", rewritten, left);
            return 1;
        }

        logger.LogInformation("Key rotation is finished: {Rewritten} rows rewritten, none left.", rewritten);
        return 0;
    }

    /// Accounts first, then each tenant's candidates in a scope of its own, so the tenant filter stays on.
    private static async Task<int> SumAsync(
        IServiceProvider services, Func<IKeyRotation, Task<int>> accounts, Func<IKeyRotation, int, Task<int>> candidates, CancellationToken cancellationToken)
    {
        IReadOnlyList<int> tenants;
        int sum;

        await using (var scope = services.CreateAsyncScope())
        {
            var rotation = scope.ServiceProvider.GetRequiredService<IKeyRotation>();
            sum = await accounts(rotation);
            tenants = await rotation.GetTenantsAsync(cancellationToken);
        }

        foreach (var tenant in tenants)
        {
            await using var scope = services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<CurrentTenant>().ActFor(tenant);
            sum += await candidates(scope.ServiceProvider.GetRequiredService<IKeyRotation>(), tenant);
        }

        return sum;
    }
}
