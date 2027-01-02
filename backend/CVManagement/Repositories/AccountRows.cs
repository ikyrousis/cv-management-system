using CVManagement.Data;
using Microsoft.EntityFrameworkCore;

namespace CVManagement.Repositories;

/// The statements that end an account's sessions and links. Each names the index on the account: left
/// to choose, SQL Server reads a small table from end to end and waits for rows that other accounts'
/// transactions hold. Two resets on different accounts can deadlock that way. EF Core cannot name an
/// index, hence the SQL. No protected column is involved.
internal static class AccountRows
{
    public static Task EndSessionsAsync(ApplicationDbContext context, int userId, DateTime nowUtc, CancellationToken cancellationToken)
        => context.Database.ExecuteSqlAsync(
            $"""
            UPDATE r SET [RevokedAtUtc] = {nowUtc}
            FROM [RefreshTokens] AS r WITH (INDEX([IX_RefreshTokens_UserId]))
            WHERE r.[UserId] = {userId} AND r.[RevokedAtUtc] IS NULL
            """, cancellationToken);

    /// One session, by the token presented or, if that was just rotated, by the token that replaced it.
    public static async Task<bool> EndSessionAsync(ApplicationDbContext context, string tokenHash, int userId, DateTime nowUtc, CancellationToken cancellationToken)
        => await context.Database.ExecuteSqlAsync(
            $"""
            UPDATE r SET [RevokedAtUtc] = {nowUtc}
            FROM [RefreshTokens] AS r WITH (INDEX([IX_RefreshTokens_UserId]))
            WHERE r.[UserId] = {userId} AND r.[RevokedAtUtc] IS NULL
                AND (r.[TokenHash] = {tokenHash} OR EXISTS (
                    SELECT 1 FROM [RefreshTokens] AS presented
                    WHERE presented.[TokenHash] = {tokenHash} AND presented.[UserId] = {userId}
                        AND presented.[ReplacedByTokenHash] = r.[TokenHash]))
            """, cancellationToken) == 1;

    public static Task CancelResetLinksAsync(ApplicationDbContext context, int userId, DateTime nowUtc, CancellationToken cancellationToken)
        => context.Database.ExecuteSqlAsync(
            $"""
            UPDATE t SET [UsedAtUtc] = {nowUtc}
            FROM [PasswordResetTokens] AS t WITH (INDEX([IX_PasswordResetTokens_UserId]))
            WHERE t.[UserId] = {userId} AND t.[UsedAtUtc] IS NULL
            """, cancellationToken);

    public static Task CancelVerificationLinksAsync(ApplicationDbContext context, int userId, DateTime nowUtc, CancellationToken cancellationToken)
        => context.Database.ExecuteSqlAsync(
            $"""
            UPDATE t SET [UsedAtUtc] = {nowUtc}
            FROM [EmailVerificationTokens] AS t WITH (INDEX([IX_EmailVerificationTokens_UserId]))
            WHERE t.[UserId] = {userId} AND t.[UsedAtUtc] IS NULL
            """, cancellationToken);

    /// Closure: the rows themselves go.
    public static async Task DeleteSessionsAndLinksAsync(ApplicationDbContext context, int userId, CancellationToken cancellationToken)
    {
        await context.Database.ExecuteSqlAsync(
            $"DELETE r FROM [RefreshTokens] AS r WITH (INDEX([IX_RefreshTokens_UserId])) WHERE r.[UserId] = {userId}", cancellationToken);
        await context.Database.ExecuteSqlAsync(
            $"DELETE t FROM [EmailVerificationTokens] AS t WITH (INDEX([IX_EmailVerificationTokens_UserId])) WHERE t.[UserId] = {userId}", cancellationToken);
        await context.Database.ExecuteSqlAsync(
            $"DELETE t FROM [PasswordResetTokens] AS t WITH (INDEX([IX_PasswordResetTokens_UserId])) WHERE t.[UserId] = {userId}", cancellationToken);
    }
}
