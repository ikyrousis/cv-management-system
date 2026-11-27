using System.Security.Cryptography;
using CVManagement.Abstractions;
using CVManagement.Data;
using CVManagement.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CVManagement.Tests.Unit;

/// The account email storage shape, read off the built EF model with the SQL Server provider. The
/// address is an encrypted column with no index; the digest is a plaintext binary lookup column with
/// a filtered unique index. Both facts are checked against the real model rather than described.
public sealed class UserEmailModelTests
{
    private const string ConnectionString = "Server=nowhere;Database=none;Trusted_Connection=False";

    [Fact]
    public void Email_IsEncryptedAndUnindexed()
    {
        using var encryptor = new AesGcmEncryptor(RandomNumberGenerator.GetBytes(32));
        var user = UserEntity(encryptor);

        var email = user.FindProperty(nameof(User.Email))!;

        Assert.NotNull(email.GetValueConverter());
        Assert.Equal("nvarchar(max)", email.GetColumnType());
        Assert.Null(user.FindIndex(new[] { email }));
    }

    [Fact]
    public void EmailLookupHash_IsPlaintextBinaryWithAFilteredUniqueIndex()
    {
        using var encryptor = new AesGcmEncryptor(RandomNumberGenerator.GetBytes(32));
        var user = UserEntity(encryptor);

        var digest = user.FindProperty(nameof(User.EmailLookupHash))!;

        // No converter: this is the one column a SQL predicate can seek on.
        Assert.Null(digest.GetValueConverter());
        Assert.Equal("varbinary(32)", digest.GetColumnType());

        var index = user.GetIndexes().Single(
            i => i.Properties.Count == 1 && i.Properties[0].Name == nameof(User.EmailLookupHash));

        Assert.True(index.IsUnique);
        // The filter lets several accounts carry no address without colliding on the unique index.
        Assert.Equal("[EmailLookupHash] IS NOT NULL", index.GetFilter());
    }

    private static Microsoft.EntityFrameworkCore.Metadata.IEntityType UserEntity(IEncryptor encryptor)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>();
        options.UseEncryptedSqlServer(ConnectionString);

        using var context = new ApplicationDbContext(options.Options, encryptor);

        return context.Model.FindEntityType(typeof(User))!;
    }
}
