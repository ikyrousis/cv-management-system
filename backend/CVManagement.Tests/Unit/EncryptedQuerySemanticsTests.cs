using System.Security.Cryptography;
using System.Text.RegularExpressions;
using CVManagement.Abstractions;
using CVManagement.Data;
using CVManagement.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using NSubstitute;
using Xunit;

namespace CVManagement.Tests.Unit;

/// Pins what encrypting a column does to the SQL EF emits for predicates and ordering on that column.
/// These are descriptions of the current cost of the design, not checks of a desired feature.
public sealed class EncryptedQuerySemanticsTests
{
    private const string ConnectionString = "Server=nowhere;Database=none;Trusted_Connection=False";
    private const string ProbeEmail = "probe@example.com";
    private static readonly ProtectedText ForTenant = ((ProtectedText)ProbeEmail).For(1);

    [Fact]
    public void EmailEquality_EmitsFreshCiphertextAndNeverThePlaintext()
    {
        using var encryptor = new AesGcmEncryptor(RandomNumberGenerator.GetBytes(32));
        using var context = NewContext(encryptor);

        var sql = context.Candidates
            .Where(c => c.Email == ForTenant)
            .Select(c => c.Id)
            .ToQueryString();

        Assert.DoesNotContain(ProbeEmail, sql);

        var match = Regex.Match(sql, @"\[Email\] = N'(?<value>[^']+)'", RegexOptions.CultureInvariant);

        Assert.True(match.Success, sql);

        Assert.Equal(ProbeEmail, encryptor.DecryptString(match.Groups["value"].Value, 1, "Candidate.Email"));
    }

    [Fact]
    public void EmailEquality_WithAPlainOperand_IsRefused()
    {
        using var encryptor = new AesGcmEncryptor(RandomNumberGenerator.GetBytes(32));
        using var context = NewContext(encryptor);
        ProtectedText plain = ProbeEmail;

        var refused = Assert.ThrowsAny<InvalidOperationException>(() => context.Candidates.Where(c => c.Email == plain).Select(c => c.Id).ToQueryString());

        Assert.DoesNotContain(ProbeEmail, refused.ToString());
    }

    [Fact]
    public void EmailEquality_OperandCanNeverMatchStoredCiphertext()
    {
        using var encryptor = new AesGcmEncryptor(RandomNumberGenerator.GetBytes(32));
        var converter = EmailConverter(NewContext(encryptor));

        // The operand of an equality is itself encrypted with a fresh nonce, and the nonce is random,
        // so the value in the predicate differs from every value already stored for the same email.
        var first = (string)converter.ConvertToProvider(ForTenant)!;
        var second = (string)converter.ConvertToProvider(ForTenant)!;

        Assert.NotEqual(first, second);
        Assert.Equal(ProbeEmail, encryptor.DecryptString(first, 1, "Candidate.Email"));
        Assert.Equal(ProbeEmail, encryptor.DecryptString(second, 1, "Candidate.Email"));
    }

    [Fact]
    public void LastNameOrdering_SortsCiphertextNotNames()
    {
        using var encryptor = new AesGcmEncryptor(RandomNumberGenerator.GetBytes(32));
        using var context = NewContext(encryptor);

        var sql = context.Candidates.OrderBy(c => c.LastName).Select(c => c.Id).ToQueryString();

        // Ordering by the stored column orders base64 ciphertext, which is unrelated to name order,
        // so alphabetical sorting needs a plaintext sort key and cannot be pushed down as it stands.
        Assert.Contains("ORDER BY [c].[LastName]", sql);
    }

    private static ApplicationDbContext NewContext(IEncryptor encryptor)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>();
        options.UseEncryptedSqlServer(ConnectionString);

        // Without a tenant EF Core reduces every query over candidates to WHERE 0 = 1.
        var tenant = Substitute.For<ICurrentTenant>();
        tenant.Id.Returns(1);

        return new ApplicationDbContext(options.Options, encryptor, tenant);
    }

    private static ValueConverter EmailConverter(ApplicationDbContext context)
        => context.Model.FindEntityType(typeof(Candidate))!
            .FindProperty(nameof(Candidate.Email))!
            .GetValueConverter()!;
}
