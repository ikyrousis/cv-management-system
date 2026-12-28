using CVManagement.Data;
using CVManagement.Entities;
using CVManagement.Extensions;
using CVManagement.Tests.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CVManagement.Tests.Unit;

/// What EF Core sees as a change to a stored CV, and so what a save sends.
public sealed class CvChangeTrackingTests
{
    private static readonly byte[] Stored = [1, 2, 3];

    [Theory]
    [InlineData(new byte[] { 1, 2, 3, 4 }, true)]
    [InlineData(new byte[] { 1, 2, 4 }, true)]
    [InlineData(new byte[0], true)]
    [InlineData(null, true)]
    [InlineData(new byte[] { 1, 2, 3 }, false)]
    public void AStoredCv_IsChangedByOtherContentAndByRemoval(byte[]? replacement, bool changed)
        => Assert.Equal(changed, IsChanged(Stored, replacement));

    [Theory]
    [InlineData(new byte[] { 1, 2, 3 }, true)]
    [InlineData(new byte[0], true)]
    [InlineData(null, false)]
    public void ACandidateWithoutACv_IsChangedByAFirstOne(byte[]? first, bool changed)
        => Assert.Equal(changed, IsChanged(null, first));

    /// EF Core warns about a converted collection that has no comparer.
    [Fact]
    public void TheModel_IsBuiltWithoutAWarning()
    {
        var log = new CapturingProvider();
        using var loggers = new LoggerFactory([log]);
        using var encryptor = new AesGcmEncryptor(new byte[32]);
        using var context = NewContext(encryptor, loggers);

        _ = context.Model;

        var validation = log.Snapshot().Where(e => e.Category == DbLoggerCategory.Model.Validation.Name).ToArray();
        Assert.DoesNotContain(validation, e => e.Level >= LogLevel.Warning);
    }

    private static bool IsChanged(byte[]? stored, byte[]? replacement)
    {
        using var encryptor = new AesGcmEncryptor(new byte[32]);
        using var context = NewContext(encryptor);
        var candidate = new Candidate { Id = 1, TenantId = 1, CVFile = stored };
        var entry = context.Attach(candidate);

        candidate.CVFile = replacement;
        context.ChangeTracker.DetectChanges();

        Assert.Equal(entry.Property(c => c.CVFile).IsModified, entry.State == EntityState.Modified);

        return entry.Property(c => c.CVFile).IsModified;
    }

    private static ApplicationDbContext NewContext(AesGcmEncryptor encryptor, ILoggerFactory? loggers = null)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>();
        options.UseEncryptedSqlServer("Server=nowhere;Database=none;Trusted_Connection=False");
        options.UseLoggerFactory(loggers);

        return new ApplicationDbContext(options.Options, encryptor, new CurrentTenant());
    }
}
