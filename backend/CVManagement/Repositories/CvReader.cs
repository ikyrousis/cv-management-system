using System.Data;
using System.Data.Common;
using CVManagement.Data;
using CVManagement.Entities;
using Microsoft.EntityFrameworkCore;

namespace CVManagement.Repositories;

/// A CV as it is stored, with what a download needs beside it.
internal sealed record SealedCv(ProtectedText? FileName, string? ContentType, ProtectedBytes Content);

/// Reads a stored CV as a stream into an array of its size. EF Core reads a row as a whole, and SqlClient
/// takes seconds for that when the row is read asynchronously and holds a large value.
internal static class CvReader
{
    /// Null if there is no such candidate or it has no CV.
    public static async Task<SealedCv?> ReadAsync(ApplicationDbContext context, IQueryable<Candidate> candidate, CancellationToken cancellationToken)
    {
        // EF Core's statement for the query, with the tenant filter in it. A sequential reader cannot go
        // back, so the columns are read in this order.
        await using var command = candidate
            .Where(c => c.CVFile != null)
            .Select(c => new { c.CVFileName, c.CVContentType, Length = EF.Functions.DataLength((byte[])(object)c.CVFile!), c.CVFile })
            .CreateDbCommand();

        await context.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var reader = await ExecuteAsync(context, command, cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            var fileName = reader.IsDBNull(0) ? null : ProtectedText.Sealed(reader.GetString(0), "Candidate.CVFileName");
            var contentType = reader.IsDBNull(1) ? null : reader.GetString(1);
            var content = new byte[reader.GetInt32(2)];
            await using var stored = reader.GetStream(3);
            await stored.ReadExactlyAsync(content, cancellationToken);

            return new SealedCv(fileName, contentType, ProtectedBytes.Sealed(content, "Candidate.CVFile"));
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    /// EF Core does not run this command, so its failure has to be logged from here.
    private static async Task<DbDataReader> ExecuteAsync(ApplicationDbContext context, DbCommand command, CancellationToken cancellationToken)
    {
        try
        {
            return await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
        }
        catch (DbException ex) when (!cancellationToken.IsCancellationRequested)
        {
            DatabaseFailureLog.CommandFailed(context, command, ex);
            throw;
        }
    }
}
