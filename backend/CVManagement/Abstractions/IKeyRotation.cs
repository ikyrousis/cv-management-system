namespace CVManagement.Abstractions;

/// Rewrites stored values that the current encryption key did not write. Every value names its key, so
/// this can stop anywhere and start again: what is already rewritten is skipped.
public interface IKeyRotation
{
    Task<IReadOnlyList<int>> GetTenantsAsync(CancellationToken cancellationToken = default);

    /// Returns how many accounts were rewritten. One that cannot be read is logged and left as it is.
    Task<int> RewriteAccountsAsync(CancellationToken cancellationToken = default);

    /// The same for one tenant's candidates.
    Task<int> RewriteCandidatesAsync(int tenantId, CancellationToken cancellationToken = default);

    Task<int> CountOldAccountsAsync(CancellationToken cancellationToken = default);

    Task<int> CountOldCandidatesAsync(int tenantId, CancellationToken cancellationToken = default);
}
