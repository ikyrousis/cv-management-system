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

/// The account email storage guarantees, against the real database: the unique digest index rejects
/// a second account with the same address in any casing, the address is stored encrypted while the
/// digest is 32 plaintext binary bytes, and a persisted account reads back so its digest recomputes
/// from the decrypted address. These need SQL Server, so they run through the container fixture.
[Collection(SqlApiCollection.Name)]
public sealed class EmailLookupIntegrationTests
{
    private readonly SqlApiFixture _fixture;

    public EmailLookupIntegrationTests(SqlApiFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task TwoAccounts_SameAddressInDifferentCasing_ViolateTheUniqueIndex()
    {
        var first = UniqueEmail("digest-collide-a");
        var second = UniqueEmail("digest-collide-b");

        try
        {
            using var scope = _fixture.Factory.Services.CreateScope();
            var blind = scope.ServiceProvider.GetRequiredService<IEmailBlindIndex>();
            var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var tenant = await FixtureTenantIdAsync();

            context.Users.Add(AccountWithAddress(blind, "Ada@Example.com", tenant));
            await unitOfWork.SaveChangesAsync();

            context.Users.Add(AccountWithAddress(blind, "ada@example.COM", tenant));

            // Same canonical address, so the same digest, so the unique index rejects it and
            // UnitOfWork surfaces that as the typed violation the callers translate.
            await Assert.ThrowsAsync<UniqueConstraintViolationException>(() => unitOfWork.SaveChangesAsync());
        }
        finally
        {
            await DeleteAsync(first, second);
        }
    }

    [Fact]
    public async Task StoredForm_AddressIsCiphertext_AndDigestIsThirtyTwoBytes()
    {
        var email = UniqueEmail("stored-form");
        const string address = "Ada.Lovelace@Example.com";

        try
        {
            using (var scope = _fixture.Factory.Services.CreateScope())
            {
                var blind = scope.ServiceProvider.GetRequiredService<IEmailBlindIndex>();
                var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
                var tenant = await FixtureTenantIdAsync();

                context.Users.Add(AccountWithAddress(blind, address, tenant));
                await unitOfWork.SaveChangesAsync();
            }

            await using var connection = new SqlConnection(_fixture.ConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT Email, EmailLookupHash FROM Users WHERE EmailLookupHash = @digest";
            command.Parameters.AddWithValue("@digest", await DigestOfAsync(address));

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
            await DeleteAsync(email);
        }
    }

    [Fact]
    public async Task PersistedAccount_ReadsBackWithAMatchingDigest_AndEmailLoginWorks()
    {
        // The digest round-trips through the stored pair, and login runs on exactly this path:
        // seam digest, index seek.
        var fixtureLogin = await _fixture.Factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { email = SqlApiFixture.FixtureEmail, password = SqlApiFixture.FixturePassword });

        Assert.True(fixtureLogin.IsSuccessStatusCode);

        var email = UniqueEmail("read-back");
        const string address = "Grace.Hopper@Example.COM";

        try
        {
            using (var writeScope = _fixture.Factory.Services.CreateScope())
            {
                var blind = writeScope.ServiceProvider.GetRequiredService<IEmailBlindIndex>();
                var context = writeScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var unitOfWork = writeScope.ServiceProvider.GetRequiredService<IUnitOfWork>();
                var tenant = await FixtureTenantIdAsync();

                context.Users.Add(AccountWithAddress(blind, address, tenant));
                await unitOfWork.SaveChangesAsync();
            }

            using (var readScope = _fixture.Factory.Services.CreateScope())
            {
                var blind = readScope.ServiceProvider.GetRequiredService<IEmailBlindIndex>();
                var context = readScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

                var digest = blind.ForLookup(address);
                var account = await context.Users.FirstOrDefaultAsync(u => u.EmailLookupHash == digest);

                Assert.NotNull(account);
                // Loading decrypts the address back to its canonical form ...
                Assert.Equal("grace.hopper@example.com", account!.Email.Value);
                // ... and the digest recomputes from that decrypted address. A missing digest, or one
                // left behind by a different normalization policy, fails here.
                Assert.NotNull(account.EmailLookupHash);
                Assert.Equal(blind.ForLookup(account.Email.Value), account.EmailLookupHash);
            }
        }
        finally
        {
            await DeleteAsync(email);
        }
    }

    private async Task<byte[]> DigestOfAsync(string address)
    {
        using var scope = _fixture.Factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IEmailBlindIndex>().ForLookup(address);
    }

    private static string UniqueEmail(string prefix) => $"{prefix}-{Guid.NewGuid():N}@lookup.test";

    /// Owned rows cannot exist without a tenant, so the fixture accounts join the seeded
    /// account's tenant, the same owner every API-created row answers to.
    private async Task<int> FixtureTenantIdAsync()
    {
        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT TenantId FROM Users WHERE Id = {_fixture.FixtureUserId}";

        return Convert.ToInt32((await command.ExecuteScalarAsync())!);
    }

    private static User AccountWithAddress(IEmailBlindIndex blind, string address, int tenantId)
    {
        var identity = blind.Create(address);

        return new User
        {
            TenantId = tenantId,
            IsActive = true,
            PasswordHash = "integration-placeholder",
            Email = identity.Email,
            EmailLookupHash = identity.LookupHash
        };
    }

    private async Task DeleteAsync(params string[] emails)
    {
        using var scope = _fixture.Factory.Services.CreateScope();
        var blind = scope.ServiceProvider.GetRequiredService<IEmailBlindIndex>();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();

        foreach (var email in emails)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM Users WHERE EmailLookupHash = @digest";
            command.Parameters.AddWithValue("@digest", blind.ForLookup(email));
            await command.ExecuteNonQueryAsync();
        }
    }
}
