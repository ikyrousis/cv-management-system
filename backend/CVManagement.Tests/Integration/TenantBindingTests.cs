using CVManagement.Data;
using CVManagement.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CVManagement.Tests.Integration;

/// What someone who can write to the database cannot do: give one tenant a value that was encrypted for
/// another. The API refuses it on every way it reads, and says so in the log.
[Collection(SqlApiCollection.Name)]
public sealed class TenantBindingTests(SqlApiFixture fixture) : IAsyncLifetime
{
    private const string Password = "binding-password-1";

    private TwoTenants _both = null!;
    private LoggedApi _api = null!;
    private int _own;
    private int _second;

    public async Task InitializeAsync()
    {
        _both = await TwoTenants.CreateAsync(fixture);
        _own = await TwoTenants.AddCandidateAsync(_both.Prober);
        _second = await TwoTenants.AddCandidateAsync(_both.Prober);
        foreach (var (client, id) in new[] { (_both.Owner.Client, _both.CandidateId), (_both.Prober.Client, _own), (_both.Prober.Client, _second) })
        {
            (await client.PutAsJsonAsync($"/api/candidates/{id}", Body)).EnsureSuccessStatusCode();
            using var cv = TwoTenants.Cv();
            (await client.PostAsync($"/api/candidates/{id}/cv", cv)).EnsureSuccessStatusCode();
        }

        _api = new LoggedApi(fixture, _both.Prober.Client);
    }

    public async Task DisposeAsync()
    {
        await _api.DisposeAsync();
        await _both.CloseAsync();
    }

    [Theory]
    [InlineData("FirstName", "list", "one", "edit")]
    [InlineData("LastName", "list", "one", "edit")]
    [InlineData("Email", "list", "one", "edit")]
    [InlineData("Mobile", "list", "one", "edit")]
    [InlineData("CVFileName", "list", "one", "cv", "edit")]
    [InlineData("CVFile", "cv")]
    public async Task AnotherTenantsValue_IsRefused_WhereverItIsRead(string column, params string[] readBy)
    {
        await CopyAsync("Candidates", column, _both.CandidateId, _own);

        foreach (var way in new[] { "list", "one", "cv", "edit" })
        {
            var response = await ReadAsync(way);
            Assert.True((readBy.Contains(way) ? HttpStatusCode.InternalServerError : HttpStatusCode.OK) == response.StatusCode, way);
            if (readBy.Contains(way))
            {
                Assert.Contains("Stored candidate data could not be read.", await response.Content.ReadAsStringAsync());
            }
        }

        Assert.Equal(Enumerable.Repeat(Refused("Candidates", column, _own), readBy.Length), _api.RefusedValues);
        await AssertNothingLeakedAsync("Candidates", column, _both.CandidateId, "Bound", "bound@example.test", "0123456789", "cv.pdf");
        Assert.Equal(HttpStatusCode.OK, (await _both.Owner.Client.GetAsync($"/api/candidates/{_both.CandidateId}")).StatusCode);
    }

    /// A change does not read the CV, so the refusal comes at the download.
    [Fact]
    public async Task AnotherTenantsCv_IsLeftAloneByAnEdit_RefusedAtDownload_AndGoneOnceReplaced()
    {
        await CopyAsync("Candidates", "CVFile", _both.CandidateId, _own);
        var copied = (await RowAsync())["CVFile"];

        var edit = await _api.Client.PutAsJsonAsync($"/api/candidates/{_own}", new { firstName = "Edited", lastName = "Person", email = "bound@example.test", mobile = "0123456789" });
        Assert.Equal(HttpStatusCode.NoContent, edit.StatusCode);
        Assert.Equal(copied, (await RowAsync())["CVFile"]);
        Assert.Empty(_api.RefusedValues);

        Assert.Equal(HttpStatusCode.InternalServerError, (await ReadAsync("cv")).StatusCode);
        Assert.Equal([Refused("Candidates", "CVFile", _own)], _api.RefusedValues);

        using var cv = TwoTenants.Cv();
        Assert.Equal(HttpStatusCode.OK, (await _api.Client.PostAsync($"/api/candidates/{_own}/cv", cv)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ReadAsync("cv")).StatusCode);
        Assert.Single(_api.RefusedValues);
    }

    [Fact]
    public async Task ARowMovedToAnotherTenant_IsRefused()
    {
        await _both.ExecuteAsync($"UPDATE Candidates SET TenantId = {_both.Prober.Id}, DegreeId = NULL WHERE Id = {_both.CandidateId}");

        Assert.Equal(HttpStatusCode.InternalServerError, (await _api.Client.GetAsync($"/api/candidates/{_both.CandidateId}")).StatusCode);
        Assert.Equal([Refused("Candidates", "FirstName", _both.CandidateId)], _api.RefusedValues);
    }

    [Fact]
    public async Task APageWithSeveralRefusedRows_NamesEachOfThem()
    {
        await CopyAsync("Candidates", "Email", _both.CandidateId, _own);
        await _both.ExecuteAsync($"UPDATE Candidates SET Mobile = N'not-ciphertext' WHERE Id = {_second}");

        Assert.Equal(HttpStatusCode.InternalServerError, (await ReadAsync("list")).StatusCode);

        Assert.Equal([Refused("Candidates", "Email", _own), Refused("Candidates", "Mobile", _second, "not valid base64")], _api.RefusedValues);
        Assert.DoesNotContain("not-ciphertext", _api.WholeLog);
    }

    /// A known limit, pinned so that a change to it is noticed: the README states it.
    [Fact]
    public async Task AValueOfAnotherRowOfTheSameTenant_IsStillAccepted()
    {
        foreach (var column in new[] { "FirstName", "LastName", "Email", "Mobile", "CVFileName", "CVFile" })
        {
            await CopyAsync("Candidates", column, _second, _own);
        }

        foreach (var way in new[] { "list", "one", "cv", "edit" })
        {
            Assert.True(HttpStatusCode.OK == (await ReadAsync(way)).StatusCode, way);
        }

        Assert.Empty(_api.RefusedValues);
    }

    /// Both accounts have the same password, so without the tenant the copied hash would let the login in.
    /// The forgotten password is read by the background worker, which has no request and no tenant.
    [Theory]
    [InlineData("PasswordHash")]
    [InlineData("Email")]
    public async Task AnotherAccountsValue_IsRefused_ByALoginAndByTheWorker(string column)
    {
        var email = $"binding-{Guid.NewGuid():N}@example.test";
        var account = await fixture.SeedAccountAsync(email, Password);
        var donor = await fixture.SeedAccountAsync($"binding-donor-{Guid.NewGuid():N}@example.test", Password);
        try
        {
            await CopyAsync("Users", column, donor, account);

            var login = await _api.Client.PostAsJsonAsync("/api/auth/login", new { email, password = Password });
            Assert.Equal(HttpStatusCode.InternalServerError, login.StatusCode);
            Assert.False(login.Headers.Contains("Set-Cookie"));
            Assert.Equal([Refused("Users", column, account)], _api.RefusedValues);

            var forgot = await _api.Client.PostAsJsonAsync("/api/auth/forgot-password", new { email });
            Assert.True(forgot.IsSuccessStatusCode);
            for (var deadline = DateTime.UtcNow.AddSeconds(15); _api.RefusedValues.Length < 2 && DateTime.UtcNow < deadline;)
            {
                await Task.Delay(25);
            }

            Assert.True(_api.RefusedValues.Length > 1, "The worker logged nothing.");
            Assert.All(_api.RefusedValues, line => Assert.Equal(Refused("Users", column, account), line));
            await AssertNothingLeakedAsync("Users", column, donor, email, "binding-donor-");
        }
        finally
        {
            await _both.ExecuteAsync($"DELETE FROM Users WHERE Id IN ({account}, {donor})");
        }
    }

    [Fact]
    public async Task AWriteWithoutATenant_IsRefused()
    {
        var before = await RowAsync();
        using var scope = fixture.CreateTenantScope(_both.Prober.Id);
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var row = context.Candidates.Where(c => c.Id == _own);
        ProtectedText plain = "Plain";

        var update = await Assert.ThrowsAnyAsync<Exception>(() => row.ExecuteUpdateAsync(s => s.SetProperty(c => c.FirstName, plain)));
        (await row.SingleAsync()).FirstName = plain;
        var save = Assert.ThrowsAny<Exception>(() => context.SaveChanges());

        Assert.All([update, save], refused =>
        {
            Assert.Contains("cannot be stored without a tenant", refused.ToString());
            Assert.DoesNotContain("Plain", refused.ToString());
        });
        Assert.Equal(before, await RowAsync());

        // The way every service saves.
        await context.SaveChangesAsync();
        Assert.Equal("Plain", (await row.AsNoTracking().SingleAsync()).FirstName.Value);
    }

    /// Opening the values must not look like an edit, or every save would send the whole row and the CV.
    [Fact]
    public async Task ALoadedCandidate_IsUnchanged_AndAnEditSendsOnlyItsColumn()
    {
        var before = await RowAsync();
        using var scope = fixture.CreateTenantScope(_both.Prober.Id);
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var candidate = await context.Candidates.SingleAsync(c => c.Id == _own);

        candidate.FirstName = "Bound";
        candidate.CVFile = (byte[])candidate.CVFile!.Value.Clone();
        Assert.Equal(0, await context.SaveChangesAsync());
        Assert.Equal(before, await RowAsync());

        candidate.LastName = "Edited";
        Assert.Equal(1, await context.SaveChangesAsync());
        var after = await RowAsync();
        Assert.Equal(["LastName"], before.Keys.Where(column => before[column] != after[column]));
    }

    private static object Body => new { firstName = "Bound", lastName = "Person", email = "bound@example.test", mobile = "0123456789" };

    private static string Refused(string table, string column, int row, string reason = "authentication failed")
        => $"Error: Security event: stored value refused, table {table}, column {column}, row {row}, reason: {reason}";

    /// An edit answers 204 and every other way 200; both count as OK here.
    private async Task<HttpResponseMessage> ReadAsync(string way)
    {
        var response = way switch
        {
            "list" => await _api.Client.GetAsync("/api/candidates"),
            "one" => await _api.Client.GetAsync($"/api/candidates/{_own}"),
            "cv" => await _api.Client.GetAsync($"/api/candidates/{_own}/cv"),
            _ => await _api.Client.PutAsJsonAsync($"/api/candidates/{_own}", Body)
        };
        response.StatusCode = response.StatusCode == HttpStatusCode.NoContent ? HttpStatusCode.OK : response.StatusCode;

        return response;
    }

    private Task CopyAsync(string table, string column, int from, int to)
        => _both.ExecuteAsync($"UPDATE {table} SET {column} = (SELECT {column} FROM {table} WHERE Id = {from}) WHERE Id = {to}");

    /// Neither what was stored, nor what it says, nor the key.
    private async Task AssertNothingLeakedAsync(string table, string column, int row, params string[] plain)
    {
        var stored = await _both.ScalarAsync<object>($"SELECT {column} FROM {table} WHERE Id = {row}");
        var log = _api.WholeLog;

        Assert.All(
            [.. plain, stored as string ?? Convert.ToBase64String((byte[])stored), Convert.ToBase64String(fixture.EncryptionKeyBytes)],
            secret => Assert.DoesNotContain(secret, log));
    }

    /// The protected columns of the own candidate as stored. Each write uses a new nonce, so a column that
    /// was sent again differs even if its value is the same.
    private async Task<Dictionary<string, string>> RowAsync()
    {
        var row = new Dictionary<string, string>();
        foreach (var column in new[] { "FirstName", "LastName", "Email", "Mobile", "CVFileName", "CVFile" })
        {
            var stored = await _both.ScalarAsync<object>($"SELECT {column} FROM Candidates WHERE Id = {_own}");
            row[column] = stored as string ?? Convert.ToBase64String((byte[])stored);
        }

        return row;
    }
}
