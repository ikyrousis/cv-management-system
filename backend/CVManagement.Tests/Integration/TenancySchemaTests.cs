using System.Net;
using System.Net.Http.Json;
using CVManagement.Abstractions;
using CVManagement.Data;
using CVManagement.DTOs;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CVManagement.Tests.Integration;

/// S1 at-rest shape: the tenanted schema actually created by EnsureCreatedAsync against a real
/// SQL Server, plus the ownership rules that follow from it. Every assertion here runs against
/// the live database, not a model inspection.
[Collection(SqlApiCollection.Name)]
public sealed class TenancySchemaTests
{
    private readonly SqlApiFixture _fixture;

    public TenancySchemaTests(SqlApiFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task FreshDatabase_CarriesTenantedShape()
    {
        // The tenant table exists because the store was built from the model.
        Assert.Equal(1, await ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name = 'Tenants'"));

        // TenantId is a required column on every owned table.
        foreach (var table in new[] { "Users", "Candidates", "Degrees" })
        {
            Assert.Equal(1, await ScalarAsync(
                "SELECT COUNT(*) FROM sys.columns c JOIN sys.tables t ON c.object_id = t.object_id " +
                $"WHERE t.name = '{table}' AND c.name = 'TenantId' AND c.is_nullable = 0"));
        }

        // Degree name uniqueness is composite per tenant, and the old global name index is gone.
        Assert.Equal(1, await ScalarAsync(
            "SELECT COUNT(*) FROM sys.indexes i JOIN sys.tables t ON i.object_id = t.object_id " +
            "WHERE t.name = 'Degrees' AND i.is_unique = 1 AND " +
            "(SELECT COUNT(*) FROM sys.index_columns ic WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id) = 2 AND " +
            "EXISTS (SELECT 1 FROM sys.index_columns ic JOIN sys.columns c ON ic.object_id = c.object_id AND ic.column_id = c.column_id " +
            "WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND c.name = 'TenantId') AND " +
            "EXISTS (SELECT 1 FROM sys.index_columns ic JOIN sys.columns c ON ic.object_id = c.object_id AND ic.column_id = c.column_id " +
            "WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND c.name = 'Name')"));
        Assert.Equal(0, await ScalarAsync(
            "SELECT COUNT(*) FROM sys.indexes i JOIN sys.tables t ON i.object_id = t.object_id " +
            "WHERE t.name = 'Degrees' AND i.is_unique = 1 AND i.name <> 'PK_Degrees' AND " +
            "(SELECT COUNT(*) FROM sys.index_columns ic WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id) = 1 AND " +
            "EXISTS (SELECT 1 FROM sys.index_columns ic JOIN sys.columns c ON ic.object_id = c.object_id AND ic.column_id = c.column_id " +
            "WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND c.name = 'Name')"));

        // Tenant-scoped queries get their indexes: Candidate.TenantId comes from the FK
        // convention, and the account digest and username indexes survived the change intact.
        Assert.Equal(1, await ScalarAsync(
            "SELECT COUNT(*) FROM sys.indexes i JOIN sys.tables t ON i.object_id = t.object_id " +
            "WHERE t.name = 'Candidates' AND i.name = 'IX_Candidates_TenantId'"));
        Assert.Equal(1, await ScalarAsync(
            "SELECT COUNT(*) FROM sys.indexes i JOIN sys.tables t ON i.object_id = t.object_id " +
            "WHERE t.name = 'Users' AND i.name = 'IX_Users_Username' AND i.is_unique = 1"));
        Assert.Equal(1, await ScalarAsync(
            "SELECT COUNT(*) FROM sys.indexes i JOIN sys.tables t ON i.object_id = t.object_id " +
            "WHERE t.name = 'Users' AND i.name = 'IX_Users_EmailLookupHash' AND i.is_unique = 1 AND i.has_filter = 1"));
        Assert.Equal(1, await ScalarAsync(
            "SELECT COUNT(*) FROM sys.indexes i JOIN sys.tables t ON i.object_id = t.object_id " +
            "WHERE t.name = 'RefreshTokens' AND i.name = 'IX_RefreshTokens_UserId'"));
    }

    [Fact]
    public async Task CreatedRows_AllHaveOwners()
    {
        // Creation goes through the API, exactly as a real caller reaches it.
        var admin = await _fixture.CreateAuthenticatedClientAsync();
        var adminTenant = await ScalarAsync("SELECT TenantId FROM Users WHERE Username = 'admin'");

        var degreeName = $"owned-probe-{Guid.NewGuid():N}";
        var degree = await admin.PostAsJsonAsync("/api/degrees", new DegreeRequest { Name = degreeName });
        Assert.Equal(HttpStatusCode.Created, degree.StatusCode);
        var created = await degree.Content.ReadFromJsonAsync<DegreeDto>();

        var candidate = await admin.PostAsJsonAsync("/api/candidates", new CandidateRequest
        {
            FirstName = "Owned",
            LastName = "Probe",
            Email = "owned-probe@example.com",
            DegreeId = created!.Id
        });
        Assert.Equal(HttpStatusCode.Created, candidate.StatusCode);
        var createdCandidate = await candidate.Content.ReadFromJsonAsync<CandidateDto>();

        try
        {
            // No ownerless row anywhere: null, zero and foreign owners all count as zero here.
            Assert.Equal(0, await ScalarAsync("SELECT COUNT(*) FROM Degrees WHERE TenantId IS NULL OR TenantId <= 0"));
            Assert.Equal(0, await ScalarAsync("SELECT COUNT(*) FROM Candidates WHERE TenantId IS NULL OR TenantId <= 0"));
            Assert.Equal(0, await ScalarAsync("SELECT COUNT(*) FROM Users WHERE TenantId IS NULL OR TenantId <= 0"));

            Assert.Equal(adminTenant, await ScalarAsync($"SELECT TenantId FROM Degrees WHERE Id = {created.Id}"));
            Assert.Equal(adminTenant, await ScalarAsync($"SELECT TenantId FROM Candidates WHERE Id = {createdCandidate!.Id}"));
        }
        finally
        {
            await ExecuteAsync($"DELETE FROM Candidates WHERE Id = {createdCandidate!.Id}");
            await ExecuteAsync($"DELETE FROM Degrees WHERE Name = N'{degreeName}'");
        }
    }

    [Fact]
    public async Task AdminCreatedUser_JoinsTheAdminsTenant()
    {
        var admin = await _fixture.CreateAuthenticatedClientAsync();
        var adminTenant = await ScalarAsync("SELECT TenantId FROM Users WHERE Username = 'admin'");

        var username = $"tenant-probe-{Guid.NewGuid():N}";
        var response = await admin.PostAsJsonAsync("/api/users", new
        {
            username,
            password = "tenant-probe-password",
            role = "User"
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        Assert.Equal(adminTenant, await ScalarAsync($"SELECT TenantId FROM Users WHERE Username = '{username}'"));

        await ExecuteAsync($"DELETE FROM Users WHERE Username = '{username}'");
    }

    [Fact]
    public async Task DegreeName_IsUniquePerTenant_AtRestAndThroughTheRepository()
    {
        var name = $"shared-name-{Guid.NewGuid():N}";

        var firstTenant = await InsertTenantAsync();
        var secondTenant = await InsertTenantAsync();
        var thirdTenant = await InsertTenantAsync();

        try
        {
            // The same name in two tenants is exactly what the composite index permits.
            await ExecuteAsync($"INSERT INTO Degrees (TenantId, Name, CreationTime) VALUES ({firstTenant}, N'{name}', GETUTCDATE())");
            await ExecuteAsync($"INSERT INTO Degrees (TenantId, Name, CreationTime) VALUES ({secondTenant}, N'{name}', GETUTCDATE())");

            // The same name twice in one tenant loses on the index itself.
            await Assert.ThrowsAsync<SqlException>(() =>
                ExecuteAsync($"INSERT INTO Degrees (TenantId, Name, CreationTime) VALUES ({firstTenant}, N'{name}', GETUTCDATE())"));

            // The repository's uniqueness question is tenant-scoped: the name is taken in each
            // owning tenant and free in a third one.
            using var scope = _fixture.Factory.Services.CreateScope();
            var degrees = scope.ServiceProvider.GetRequiredService<IDegreeRepository>();

            Assert.True(await degrees.NameTakenAsync(name, firstTenant));
            Assert.True(await degrees.NameTakenAsync(name, secondTenant));
            Assert.False(await degrees.NameTakenAsync(name, thirdTenant));
        }
        finally
        {
            await ExecuteAsync($"DELETE FROM Degrees WHERE Name = N'{name}'");
            await ExecuteAsync($"DELETE FROM Tenants WHERE Id IN ({firstTenant}, {secondTenant}, {thirdTenant})");
        }
    }

    [Fact]
    public async Task TenantDelete_IsRefusedWhileOwnedRowsExist()
    {
        // D5: no cascade in either direction. The database itself refuses, so no code path
        // can delete a tenant by forgetting to clean its rows first.
        var tenant = await InsertTenantAsync();
        var degreeName = $"blocker-{Guid.NewGuid():N}";
        await ExecuteAsync($"INSERT INTO Degrees (TenantId, Name, CreationTime) VALUES ({tenant}, N'{degreeName}', GETUTCDATE())");

        await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync($"DELETE FROM Tenants WHERE Id = {tenant}"));

        await ExecuteAsync($"DELETE FROM Degrees WHERE Name = N'{degreeName}'");
        await ExecuteAsync($"DELETE FROM Tenants WHERE Id = {tenant}");
    }

    [Fact]
    public async Task OwnedRow_NamingAnUnknownTenant_IsRefused()
    {
        // The foreign key is the last line: a service or fixture cannot invent an owner.
        await Assert.ThrowsAsync<SqlException>(() =>
            ExecuteAsync($"INSERT INTO Degrees (TenantId, Name, CreationTime) VALUES (999999, N'orphan-{Guid.NewGuid():N}', GETUTCDATE())"));
    }

    private async Task<int> InsertTenantAsync()
    {
        // A plain insert; the generated id comes straight back.
        await ExecuteAsync("INSERT INTO Tenants (CreatedAtUtc) VALUES (GETUTCDATE())");
        return Convert.ToInt32(await ScalarAsync("SELECT MAX(Id) FROM Tenants"));
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = sql;

        return await command.ExecuteScalarAsync();
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = sql;

        await command.ExecuteNonQueryAsync();
    }
}
