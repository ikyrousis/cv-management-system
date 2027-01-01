using System.Security.Cryptography;
using CVManagement.Abstractions;
using CVManagement.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CVManagement.Tests.Integration;

/// When and how a stored CV is read: only for a download, complete, and not sent before it is verified.
/// The CV is larger than one network packet, so it arrives in parts.
[Collection(SqlApiCollection.Name)]
public sealed class CvReadTests(SqlApiFixture fixture) : IAsyncLifetime
{
    private static readonly byte[] Cv = RandomNumberGenerator.GetBytes(1_000_003);

    private TwoTenants _both = null!;

    private string Path => $"/api/candidates/{_both.CandidateId}";

    public async Task InitializeAsync()
    {
        _both = await TwoTenants.CreateAsync(fixture);
        await UploadAsync(_both.Owner.Client, Cv);
    }

    public Task DisposeAsync() => _both.CloseAsync();

    [Fact]
    public async Task ADownload_IsTheUploadedFile_ByteForByte()
    {
        using var response = await _both.Owner.Client.GetAsync($"{Path}/cv");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/pdf", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("cv.pdf", response.Content.Headers.ContentDisposition?.FileName);
        Assert.Equal(Cv, await response.Content.ReadAsByteArrayAsync());
    }

    /// The last byte, which the API reads last. Everything before it is intact.
    [Fact]
    public async Task ACvWithOneChangedByte_IsRefused_BeforeAnyOfItIsSent()
    {
        await _both.ExecuteAsync($"""
            UPDATE Candidates SET CVFile = SUBSTRING(CVFile, 1, DATALENGTH(CVFile) - 1)
                + CAST(CAST(SUBSTRING(CVFile, DATALENGTH(CVFile), 1) AS int) ^ 1 AS binary(1))
            WHERE Id = {_both.CandidateId}
            """);

        using var response = await _both.Owner.Client.GetAsync($"{Path}/cv", HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Null(response.Content.Headers.ContentDisposition);
        Assert.InRange((await response.Content.ReadAsByteArrayAsync()).Length, 1, 1000);
    }

    /// An edit that loaded a 20 MB CV would cost that much memory, and nothing limits how many edits run at
    /// the same time but the tenant's request budget.
    [Fact]
    public async Task AnEdit_NeitherReadsNorWritesTheCvColumn()
    {
        var before = await StoredCvHashAsync();

        var statements = await StatementsOfAsync(async client =>
            (await client.PutAsJsonAsync(Path, TwoTenants.CandidateBody(_both.UnusedDegreeId))).EnsureSuccessStatusCode());

        Assert.Contains(statements, s => s.Contains("UPDATE [Candidates] SET"));
        Assert.DoesNotContain(statements, s => s.Contains("[CVFile]"));
        Assert.Equal(before, await StoredCvHashAsync());
    }

    [Fact]
    public async Task AReplacement_WritesTheCv_WithoutReadingTheOldOne()
    {
        var statements = await StatementsOfAsync(client => UploadAsync(client, [1, 2, 3]));

        Assert.StartsWith("UPDATE [Candidates] SET", Assert.Single(statements, s => s.Contains("[CVFile]")).Split('\n').Last(l => l.Contains("[CVFile]")));
        Assert.Equal([1, 2, 3], await _both.Owner.Client.GetByteArrayAsync($"{Path}/cv"));
    }

    /// The columns are listed by hand. One that is added to the entity and forgotten there would be empty
    /// in every change.
    [Fact]
    public async Task ACandidateLoadedForAChange_HasEveryColumnButTheCv()
    {
        var full = new { firstName = "Full", lastName = "Person", email = "full@example.test", mobile = "0123456789", degreeId = _both.UsedDegreeId };
        (await _both.Owner.Client.PutAsJsonAsync(Path, full)).EnsureSuccessStatusCode();
        using var scope = fixture.CreateTenantScope(_both.Owner.Id);
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var whole = await context.Candidates.AsNoTracking().SingleAsync(c => c.Id == _both.CandidateId);

        var loaded = (await scope.ServiceProvider.GetRequiredService<ICandidateRepository>().FindAsync(_both.CandidateId, _both.Owner.Id))!;

        Assert.Equal(EntityState.Unchanged, context.Entry(loaded).State);
        Assert.All(context.Entry(loaded).Metadata.GetProperties(), property =>
        {
            var stored = property.PropertyInfo!.GetValue(whole);
            Assert.NotNull(stored);
            Assert.Equal(property.Name == "CVFile" ? null : stored, property.PropertyInfo.GetValue(loaded));
        });
    }

    /// EF Core does not run the download's statement, so its failure log would not hear of it.
    [Fact]
    public async Task ADownloadTheDatabaseRefuses_IsLoggedLikeAnyOtherFailure()
    {
        await using var api = new LoggedApi(fixture, _both.Owner.Client);
        using var scope = api.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<Extensions.CurrentTenant>().ActFor(_both.Owner.Id);
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await context.Database.OpenConnectionAsync();
        await context.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 0");
        // A change of the table itself is the one thing a read does wait for.
        await using var outside = await OutsideTransaction.BeginAsync(fixture.ConnectionString);
        await outside.ExecuteAsync("ALTER TABLE Candidates ADD Unfinished int NULL", 0);

        await Assert.ThrowsAsync<SqlException>(() => scope.ServiceProvider.GetRequiredService<ICandidateRepository>()
            .GetCvAsync(_both.CandidateId, _both.Owner.Id));

        var line = Assert.Single(api.DatabaseFailures);
        Assert.StartsWith("Error: A database command failed (SqlException, SQL error 1222): SELECT", line);
    }

    private async Task<List<string>> StatementsOfAsync(Func<HttpClient, Task> request)
    {
        var statements = new StatementRecorder();
        await using var api = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<ApplicationDbContext>(options => options.AddInterceptors(statements))));
        var client = api.CreateClient();
        client.DefaultRequestHeaders.Authorization = _both.Owner.Client.DefaultRequestHeaders.Authorization;
        statements.Seen.Clear();

        await request(client);

        return statements.Seen;
    }

    private Task<string> StoredCvHashAsync()
        => _both.ScalarAsync<string>($"SELECT CONVERT(varchar(64), HASHBYTES('SHA2_256', CVFile), 2) FROM Candidates WHERE Id = {_both.CandidateId}");

    private async Task UploadAsync(HttpClient client, byte[] content)
    {
        var file = new ByteArrayContent(content) { Headers = { ContentType = new MediaTypeHeaderValue("application/pdf") } };
        using var body = new MultipartFormDataContent { { file, "file", "cv.pdf" } };
        (await client.PostAsync($"{Path}/cv", body)).EnsureSuccessStatusCode();
    }
}
