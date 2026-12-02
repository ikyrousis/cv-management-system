using System.Net.Http.Json;
using CVManagement.Abstractions;
using CVManagement.Data;
using CVManagement.Entities;
using CVManagement.Services;
using CVManagement.Validation;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CVManagement.Tests.Integration;

/// The account email storage guarantees, against the real database: the filtered unique index rejects
/// a second account with the same address in any casing, several accounts with no address coexist, the
/// address is stored encrypted while the digest is 32 binary bytes, and a persisted account reads back
/// so its digest recomputes from the decrypted address. These need SQL Server, so they run through the
/// container fixture.
[Collection(SqlApiCollection.Name)]
public sealed class EmailLookupIntegrationTests
{
    private readonly SqlApiFixture _fixture;

    public EmailLookupIntegrationTests(SqlApiFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task TwoAccounts_SameAddressInDifferentCasing_ViolateTheUniqueIndex()
    {
        var first = UniqueUsername("digest-collide-a");
        var second = UniqueUsername("digest-collide-b");

        try
        {
            using var scope = _fixture.Factory.Services.CreateScope();
            var blind = scope.ServiceProvider.GetRequiredService<IEmailBlindIndex>();
            var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var tenant = await AdminTenantIdAsync();

            context.Users.Add(AccountWithAddress(blind, first, "Ada@Example.com", tenant));
            await unitOfWork.SaveChangesAsync();

            context.Users.Add(AccountWithAddress(blind, second, "ada@example.COM", tenant));

            // Same canonical address, so the same digest, so the filtered unique index rejects it and
            // UnitOfWork surfaces that as the typed violation the callers translate.
            await Assert.ThrowsAsync<UniqueConstraintViolationException>(() => unitOfWork.SaveChangesAsync());
        }
        finally
        {
            await DeleteAsync(first, second);
        }
    }

    [Fact]
    public async Task SeveralAccounts_WithNoAddress_Coexist()
    {
        var first = UniqueUsername("no-address-a");
        var second = UniqueUsername("no-address-b");

        try
        {
            using var scope = _fixture.Factory.Services.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var tenant = await AdminTenantIdAsync();

            context.Users.Add(BareAccount(first, tenant));
            context.Users.Add(BareAccount(second, tenant));

            // Both digests are null, and the index filter excludes nulls, so neither collides.
            await unitOfWork.SaveChangesAsync();
        }
        finally
        {
            await DeleteAsync(first, second);
        }
    }

    [Fact]
    public async Task StoredForm_AddressIsCiphertext_AndDigestIsThirtyTwoBytes()
    {
        var username = UniqueUsername("stored-form");
        const string address = "Ada.Lovelace@Example.com";

        try
        {
            using (var scope = _fixture.Factory.Services.CreateScope())
            {
                var blind = scope.ServiceProvider.GetRequiredService<IEmailBlindIndex>();
                var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
                var tenant = await AdminTenantIdAsync();

                context.Users.Add(AccountWithAddress(blind, username, address, tenant));
                await unitOfWork.SaveChangesAsync();
            }

            await using var connection = new SqlConnection(_fixture.ConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT Email, EmailLookupHash FROM Users WHERE Username = @name";
            command.Parameters.AddWithValue("@name", username);

            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());

            var storedEmail = reader.GetString(0);
            var storedDigest = (byte[])reader[1];

            Assert.NotEqual(address, storedEmail);
            Assert.DoesNotContain("@", storedEmail);
            Assert.Equal(32, storedDigest.Length);
        }
        finally
        {
            await DeleteAsync(username);
        }
    }

    [Fact]
    public async Task PersistedAccount_ReadsBackWithAMatchingDigest_AndUsernameLoginStillWorks()
    {
        // The address is not the login path in this phase, so the existing username login must keep
        // working unchanged.
        var login = await _fixture.Factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { username = "admin", password = SqlApiFixture.AdminPassword });

        Assert.True(login.IsSuccessStatusCode);

        var username = UniqueUsername("read-back");
        const string address = "Grace.Hopper@Example.COM";

        try
        {
            using (var writeScope = _fixture.Factory.Services.CreateScope())
            {
                var blind = writeScope.ServiceProvider.GetRequiredService<IEmailBlindIndex>();
                var context = writeScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var unitOfWork = writeScope.ServiceProvider.GetRequiredService<IUnitOfWork>();
                var tenant = await AdminTenantIdAsync();

                context.Users.Add(AccountWithAddress(blind, username, address, tenant));
                await unitOfWork.SaveChangesAsync();
            }

            using (var readScope = _fixture.Factory.Services.CreateScope())
            {
                var blind = readScope.ServiceProvider.GetRequiredService<IEmailBlindIndex>();
                var context = readScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

                var account = await context.Users.FirstOrDefaultAsync(u => u.Username == username);

                Assert.NotNull(account);
                // The converter decrypts the address back to its canonical form ...
                Assert.Equal("grace.hopper@example.com", account!.Email);
                // ... and the digest recomputes from that decrypted address. A missing digest, or one
                // left behind by a different normalization policy, fails here.
                Assert.NotNull(account.EmailLookupHash);
                Assert.Equal(blind.ForLookup(account.Email!), account.EmailLookupHash);
            }
        }
        finally
        {
            await DeleteAsync(username);
        }
    }

    private static string UniqueUsername(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    /// Owned rows cannot exist without a tenant, so the fixture accounts join the bootstrapped
    /// admin's tenant, the same owner every API-created row answers to.
    private async Task<int> AdminTenantIdAsync()
    {
        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT TenantId FROM Users WHERE Username = 'admin'";

        return Convert.ToInt32((await command.ExecuteScalarAsync())!);
    }

    private static User BareAccount(string username, int tenantId) => new()
    {
        TenantId = tenantId,
        Username = username,
        Role = AuthLimits.UserRole,
        IsActive = true,
        PasswordHash = "integration-placeholder"
    };

    private static User AccountWithAddress(IEmailBlindIndex blind, string username, string address, int tenantId)
    {
        var identity = blind.Create(address);

        return new User
        {
            TenantId = tenantId,
            Username = username,
            Role = AuthLimits.UserRole,
            IsActive = true,
            PasswordHash = "integration-placeholder",
            Email = identity.Email,
            EmailLookupHash = identity.LookupHash
        };
    }

    private async Task DeleteAsync(params string[] usernames)
    {
        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();

        foreach (var username in usernames)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM Users WHERE Username = @name";
            command.Parameters.AddWithValue("@name", username);
            await command.ExecuteNonQueryAsync();
        }
    }
}
