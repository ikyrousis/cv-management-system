using CVManagement.Data;
using CVManagement.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CVManagement.Tests.Integration;

/// The failures no request can cause to another. Those that one can are in the race tests: warnings.
[Collection(SqlApiCollection.Name)]
public sealed class DatabaseFailureLogTests(SqlApiFixture fixture)
{
    private const string Secret = "failure-log-secret";

    [Fact]
    public async Task AnyOtherFailure_IsAnError_WithoutWhatTheDatabaseQuotes()
    {
        await using var api = new LoggedApi(fixture, fixture.Factory.CreateClient());
        using var scope = api.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var command = await Assert.ThrowsAsync<SqlException>(
            () => context.Database.ExecuteSqlAsync($"DECLARE @quoted nvarchar(50) = {Secret}; THROW 50001, @quoted, 1;"));
        context.Degrees.Add(new Degree { TenantId = 1, Name = Secret + new string('x', 5000) });
        var save = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        // Both errors do quote it.
        Assert.Contains(Secret, command.Message);
        Assert.Contains(Secret, save.InnerException!.Message);
        Assert.Equal(
            [
                "Error: A database command failed (SqlException, SQL error 50001): DECLARE @quoted nvarchar(50) = @p0; THROW 50001, @quoted, 1;",
                "Error: Saving to the database failed (DbUpdateException, SQL error 2628).",
            ],
            api.DatabaseFailures);
    }
}
