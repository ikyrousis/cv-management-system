using System.Security.Cryptography;
using CVManagement.Abstractions;
using CVManagement.Data;
using CVManagement.Entities;
using CVManagement.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using NSubstitute;
using Xunit;

namespace CVManagement.Tests.Unit;

/// The value converters capture the encryptor instance while the model is built, so the cached model
/// has to be keyed by that instance. Two contexts configured with different keys must not share one
/// model, otherwise every write silently uses whichever key built the model first.
public sealed class ModelCacheEncryptionTests
{
    private const string ConnectionString = "Server=nowhere;Database=none;Trusted_Connection=False";
    private const string ProbeEmail = "probe@example.com";

    [Fact]
    public void ContextsWithDifferentEncryptors_EachConverterUsesItsOwnKey()
    {
        using var firstEncryptor = new AesGcmEncryptor(RandomNumberGenerator.GetBytes(32));
        using var secondEncryptor = new AesGcmEncryptor(RandomNumberGenerator.GetBytes(32));

        using var firstContext = NewContext(firstEncryptor);
        using var secondContext = NewContext(secondEncryptor);

        Assert.NotSame(firstContext.Model, secondContext.Model);

        var stored = (string)EmailConverter(secondContext).ConvertToProvider(((ProtectedText)ProbeEmail).For(1))!;

        Assert.Equal(ProbeEmail, secondEncryptor.DecryptString(stored, 1, "Candidate.Email"));
        Assert.ThrowsAny<CryptographicException>(() => firstEncryptor.DecryptString(stored, 1, "Candidate.Email"));
    }

    [Fact]
    public void ContextsSharingOneEncryptor_ReuseTheCachedModel()
    {
        using var encryptor = new AesGcmEncryptor(RandomNumberGenerator.GetBytes(32));

        using var firstContext = NewContext(encryptor);
        using var secondContext = NewContext(encryptor);

        Assert.Same(firstContext.Model, secondContext.Model);
    }

    /// One model serves every tenant, so the filter must take the tenant from the context that runs the
    /// query, and at the moment it runs. A tenant fixed in the cached model would be the first caller's.
    [Fact]
    public void ContextsOfTwoTenants_ShareOneModel_AndEachFiltersByItsOwnTenant()
    {
        using var encryptor = new AesGcmEncryptor(RandomNumberGenerator.GetBytes(32));
        var second = Substitute.For<ICurrentTenant>();
        using var firstContext = NewContext(encryptor, TenantOf(41));
        using var secondContext = NewContext(encryptor, second);

        Assert.Contains("= 41;", FilterOf(firstContext));
        second.Id.Returns(42);
        Assert.Contains("= 42;", FilterOf(secondContext));
        second.Id.Returns(43);
        Assert.Contains("= 43;", FilterOf(secondContext));
        Assert.Contains("= 41;", FilterOf(firstContext));
        Assert.Same(firstContext.Model, secondContext.Model);
    }

    /// The parameter line of each filtered query, for both entities that have a filter.
    private static string FilterOf(ApplicationDbContext context)
    {
        var candidates = context.Candidates.Select(c => c.Id).ToQueryString().Split('\n')[0].Trim();
        var degrees = context.Degrees.Select(d => d.Id).ToQueryString().Split('\n')[0].Trim();
        Assert.Equal(candidates, degrees);

        return candidates;
    }

    private static ICurrentTenant TenantOf(int id)
    {
        var tenant = Substitute.For<ICurrentTenant>();
        tenant.Id.Returns(id);

        return tenant;
    }

    private static ApplicationDbContext NewContext(IEncryptor encryptor, ICurrentTenant? tenant = null)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>();
        options.UseEncryptedSqlServer(ConnectionString);

        return new ApplicationDbContext(options.Options, encryptor, tenant ?? new CurrentTenant());
    }

    private static ValueConverter EmailConverter(ApplicationDbContext context)
        => context.Model.FindEntityType(typeof(Candidate))!
            .FindProperty(nameof(Candidate.Email))!
            .GetValueConverter()!;
}
