using CVManagement.Abstractions;
using CVManagement.Data;
using CVManagement.DTOs;
using CVManagement.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CVManagement.Tests.Integration;

/// Each layer of the tenant isolation with the others out of the way, and what the database refuses
/// on its own.
[Collection(SqlApiCollection.Name)]
public sealed class TenantIsolationLayerTests : IAsyncLifetime
{
    private const string DegreeKey = "FK_Candidates_Degrees_TenantId_DegreeId";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private readonly SqlApiFixture _fixture;
    private TwoTenants _both = null!;

    public TenantIsolationLayerTests(SqlApiFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync() => _both = await TwoTenants.CreateAsync(_fixture);

    public Task DisposeAsync() => _both.CloseAsync();

    /// Every repository method that takes a tenant, and whether it reached the owner's rows. The two
    /// that delete a candidate or its CV come last.
    private (string Method, Func<IServiceProvider, int, Task<bool>> Reaches)[] Methods =>
    [
        Candidates("GetAllAsync", async (r, t) => (await r.GetAllAsync(t)).Count > 0),
        Candidates("CountAsync", async (r, t) => await r.CountAsync(t) > 0),
        Candidates("GetAsync", async (r, t) => await r.GetAsync(_both.CandidateId, t) is not null),
        Candidates("FindAsync", async (r, t) => await r.FindAsync(_both.CandidateId, t) is not null),
        Candidates("GetCvAsync", async (r, t) => await r.GetCvAsync(_both.CandidateId, t) is not null),
        Candidates("ExistsAsync", (r, t) => r.ExistsAsync(_both.CandidateId, t)),
        Degrees("GetAllAsync", async (r, t) => (await r.GetAllAsync(t)).Count > 0),
        Degrees("CountAsync", async (r, t) => await r.CountAsync(t) > 0),
        Degrees("GetAsync", async (r, t) => await r.GetAsync(_both.UsedDegreeId, t) is not null),
        Degrees("FindAsync", async (r, t) => await r.FindAsync(_both.UsedDegreeId, t) is not null),
        Degrees("ExistsAsync", (r, t) => r.ExistsAsync(_both.UsedDegreeId, t)),
        Degrees("NameTakenAsync", (r, t) => r.NameTakenAsync(_both.UsedDegreeName, t)),
        Degrees("IsAssignedToCandidatesAsync", (r, t) => r.IsAssignedToCandidatesAsync(_both.UsedDegreeId, t)),
        Degrees("RemoveAsync", async (r, t) => await r.RemoveAsync(_both.UsedDegreeId, t) != DegreeRemoval.NotFound),
        Degrees("RemoveUnassignedAsync", async (r, t) => (await r.RemoveUnassignedAsync(t)).Count > 0),
        Candidates("DetachCvAsync", (r, t) => r.DetachCvAsync(_both.CandidateId, t)),
        Candidates("RemoveAsync", (r, t) => r.RemoveAsync(_both.CandidateId, t)),
    ];

    [Fact]
    public async Task EveryRepositoryMethod_NeedsBothTheTenantItIsGivenAndTheTenantOfTheRequest()
    {
        var (owner, prober) = (_both.Owner.Id, _both.Prober.Id);
        var before = await _both.OwnersRowsAsync();
        Assert.Equal(
            new[] { typeof(ICandidateRepository), typeof(IDegreeRepository) }
                .SelectMany(r => r.GetMethods().Where(m => m.Name != "Add").Select(m => $"{r.Name}.{m.Name}")).Order(),
            Methods.Select(m => m.Method).Order());

        foreach (var (method, reaches) in Methods)
        {
            // The filter lets the owner's rows through, so only the tenant in the statement can refuse.
            Assert.False(await ReachesAsync(owner, prober), $"{method} ignores the tenant it is given");
            // And the other way round: only the filter can refuse.
            Assert.False(await ReachesAsync(prober, owner), $"{method} is not behind the query filter");
            Assert.False(await ReachesAsync(null, owner), $"{method} works without a signed-in tenant");

            async Task<bool> ReachesAsync(int? request, int given)
            {
                using var scope = request is { } tenant ? _fixture.CreateTenantScope(tenant) : _fixture.Factory.Services.CreateScope();
                return await reaches(scope.ServiceProvider, given);
            }
        }

        Assert.Equal(before, await _both.OwnersRowsAsync());

        foreach (var (method, reaches) in Methods)
        {
            using var scope = _fixture.CreateTenantScope(owner);
            Assert.True(await reaches(scope.ServiceProvider, owner), $"{method} does not reach the owner's own rows");
        }
    }

    /// What a save sends names the row by id. Without the tenant beside it, an object built from an id
    /// alone would change any tenant's row, and no query filter would see it.
    [Fact]
    public async Task ASave_ChangesNoRowOfAnotherTenant()
    {
        var before = await _both.OwnersRowsAsync();
        Action<ApplicationDbContext>[] writes =
        [
            context => context.Remove(new Candidate { Id = _both.CandidateId }),
            context => context.Remove(new Candidate { Id = _both.CandidateId, TenantId = _both.Prober.Id }),
            context => context.Remove(new Degree { Id = _both.UnusedDegreeId, TenantId = _both.Prober.Id }),
            context => context.Attach(new Candidate { Id = _both.CandidateId, TenantId = _both.Prober.Id }).Property(c => c.CVFile).IsModified = true,
            context => context.Attach(new Degree { Id = _both.UsedDegreeId, TenantId = _both.Prober.Id }).Entity.Name = "Taken over",
        ];

        foreach (var write in writes)
        {
            using var scope = _fixture.CreateTenantScope(_both.Prober.Id);
            var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            write(context);
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());
        }

        Assert.Equal(before, await _both.OwnersRowsAsync());
    }

    [Fact]
    public async Task ARow_NeverChangesItsOwner()
    {
        using var scope = _fixture.CreateTenantScope(_both.Owner.Id);
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        (await context.Candidates.SingleAsync()).TenantId = _both.Prober.Id;

        await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());
    }

    [Fact]
    public void TheTenant_BelongsToOneScope()
    {
        using var owner = _fixture.CreateTenantScope(_both.Owner.Id);
        using var prober = _fixture.CreateTenantScope(_both.Prober.Id);
        using var nobody = _fixture.Factory.Services.CreateScope();

        Assert.Equal(
            [_both.Owner.Id, _both.Prober.Id, null],
            new[] { owner, prober, nobody }.Select(s => s.ServiceProvider.GetRequiredService<ICurrentTenant>().Id));
    }

    /// No code of the API is involved: this is the last line behind the service's own check.
    [Fact]
    public async Task TheDatabase_RefusesAnotherTenantsDegree()
    {
        var own = await TwoTenants.AddCandidateAsync(_both.Prober);
        string[] writes =
        [
            $"UPDATE Candidates SET DegreeId = {_both.UsedDegreeId} WHERE Id = {own}",
            $"INSERT Candidates (TenantId, FirstName, LastName, Email, CreationTime, DegreeId) VALUES ({_both.Prober.Id}, '', '', '', GETUTCDATE(), {_both.UsedDegreeId})",
            $"UPDATE Candidates SET TenantId = {_both.Prober.Id} WHERE Id = {_both.CandidateId}",
            $"UPDATE Degrees SET TenantId = {_both.Prober.Id} WHERE Id = {_both.UsedDegreeId}",
            $"DELETE Degrees WHERE Id = {_both.UsedDegreeId}",
        ];

        foreach (var write in writes)
        {
            var refusal = await Assert.ThrowsAsync<SqlException>(() => _both.ExecuteAsync(write));
            Assert.Equal(547, refusal.Number);
            Assert.Contains(DegreeKey, refusal.Message);
        }

        // The tenant's own degree and no degree are both fine.
        var degree = await TwoTenants.AddDegreeAsync(_both.Prober, "Own");
        await _both.ExecuteAsync($"UPDATE Candidates SET DegreeId = {degree} WHERE Id = {own}");
        await _both.ExecuteAsync($"UPDATE Candidates SET DegreeId = NULL WHERE Id = {own}");
    }

    /// The database allows no such reference, so its check is switched off to create one.
    [Fact]
    public async Task ADegree_CountsAndNamesOnlyWithinItsTenant()
    {
        var own = await TwoTenants.AddCandidateAsync(_both.Prober);
        await _both.ExecuteAsync($"ALTER TABLE Candidates NOCHECK CONSTRAINT {DegreeKey}; UPDATE Candidates SET DegreeId = {_both.UsedDegreeId} WHERE Id = {own}");
        try
        {
            var degree = await _both.Owner.Client.GetFromJsonAsync<DegreeDto>($"/api/degrees/{_both.UsedDegreeId}");
            var candidate = await _both.Prober.Client.GetFromJsonAsync<CandidateDto>($"/api/candidates/{own}");

            Assert.Equal(1, degree!.CandidateCount);
            Assert.Null(candidate!.DegreeName);
        }
        finally
        {
            await _both.ExecuteAsync($"UPDATE Candidates SET DegreeId = NULL WHERE Id = {own}; ALTER TABLE Candidates WITH CHECK CHECK CONSTRAINT {DegreeKey}");
        }
    }

    /// The degree is unused when it is checked. Another transaction gives it to a candidate and commits
    /// only once the delete is waiting for it, so what refuses is the database. With a deadlock on top,
    /// SQL Server ends the delete, and it is the second try that is refused.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADegreeThatComesIntoUseDuringItsDelete_IsKept(bool deadlock)
    {
        var degree = _both.UnusedDegreeId;
        await using var api = LoggedOwner();
        await using var outside = await GiveCandidateAsync(degree);

        var running = api.Client.DeleteAsync($"/api/degrees/{degree}");
        await CommitOnceWaitedForAsync(outside, running, degree, deadlock);
        var response = await running.WaitAsync(Timeout);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Cannot delete degree that is assigned to candidates", await response.Content.ReadAsStringAsync());
        Assert.Equal(degree, await _both.ScalarAsync<int>($"SELECT DegreeId FROM Candidates WHERE Id = {_both.CandidateId}"));
        Assert.Equal(StatementWarnings(deadlock), api.DatabaseFailures);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADegreeThatComesIntoUseDuringCleanup_IsSkipped(bool deadlock)
    {
        // One before it and one after it, so that skipping neither undoes nor ends the rest.
        var first = _both.UnusedDegreeId;
        var raced = await TwoTenants.AddDegreeAsync(_both.Owner, "Raced");
        var last = await TwoTenants.AddDegreeAsync(_both.Owner, "Last");
        // The candidate leaves its degree in the same transaction. A second one stays, or a cleanup that
        // starts over after the commit would rightly delete that degree too.
        await TwoTenants.AddCandidateAsync(_both.Owner, _both.UsedDegreeId);
        await using var api = LoggedOwner();
        await using var outside = await GiveCandidateAsync(raced);

        var running = api.Client.DeleteAsync("/api/degrees/cleanup");
        await CommitOnceWaitedForAsync(outside, running, raced, deadlock);
        var response = await running.WaitAsync(Timeout);
        var cleaned = (await response.Content.ReadFromJsonAsync<DegreeCleanupDto>())!;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([first, last], cleaned.DeletedDegrees.Select(d => d.Id));
        Assert.Equal(2, cleaned.DeletedCount);
        Assert.Equal(raced, await _both.ScalarAsync<int>($"SELECT DegreeId FROM Candidates WHERE Id = {_both.CandidateId}"));
        Assert.Equal(2, await _both.ScalarAsync<int>($"SELECT COUNT(*) FROM Degrees WHERE TenantId = {_both.Owner.Id}"));
        Assert.Equal(StatementWarnings(deadlock), api.DatabaseFailures);
    }

    /// The other side of the same race: the degree is there when it is checked, and its delete commits
    /// only once the save is waiting for it.
    [Theory]
    [InlineData("POST", false)]
    [InlineData("POST", true)]
    [InlineData("PUT", false)]
    [InlineData("PUT", true)]
    public async Task ACandidateWhoseDegreeIsDeletedDuringItsSave_IsRefusedLikeOneWithAnUnknownDegree(string method, bool deadlock)
    {
        var before = await _both.ScalarAsync<string>($"SELECT (SELECT * FROM Candidates WHERE TenantId = {_both.Owner.Id} FOR JSON PATH)");
        var save = Probe.ByDegreeInBody(_both.CandidateId).Single(p => p.Method == method);
        var unknown = await save.SendAsync(_both.Owner.Client, int.MaxValue);
        // The row the save will hold: the one it changes, or the one it is about to add.
        var held = method == "PUT"
            ? _both.CandidateId
            : await _both.ScalarAsync<int>("SELECT CAST(IDENT_CURRENT('Candidates') AS int)") + 1;
        await using var api = LoggedOwner();
        await using var outside = await OutsideTransaction.BeginAsync(_fixture.ConnectionString);
        await outside.ExecuteAsync("DELETE Degrees WHERE Id = @id", _both.UnusedDegreeId);

        var running = save.SendAsync(api.Client, _both.UnusedDegreeId);
        await CommitOnceWaitedForAsync(outside, running, held, deadlock, "Candidates");
        var response = await running.WaitAsync(Timeout);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Invalid degree ID", await response.Content.ReadAsStringAsync());
        Assert.Equal(await unknown.Content.ReadAsStringAsync(), await response.Content.ReadAsStringAsync());
        Assert.Equal(before, await _both.ScalarAsync<string>($"SELECT (SELECT * FROM Candidates WHERE TenantId = {_both.Owner.Id} FOR JSON PATH)"));
        Assert.Equal(SaveWarnings(deadlock), api.DatabaseFailures);
    }

    /// The candidate is there when it is looked up, and its delete commits only once the change is
    /// waiting for it.
    [Theory]
    [InlineData("PUT api/Candidates/{id:int}")]
    [InlineData("POST api/Candidates/{id:int}/cv")]
    public async Task ACandidateDeletedDuringAChangeToIt_IsNotFound(string route)
    {
        var change = Probe.ByPath.Single(p => p.Name == route);
        if (route.EndsWith("/cv"))
        {
            // Not the size that is stored: the same file again would be no change, and nothing would be sent.
            change = change with { Body = _ => TwoTenants.Cv(65) };
        }

        await using var api = LoggedOwner();
        await using var outside = await OutsideTransaction.BeginAsync(_fixture.ConnectionString);
        await outside.ExecuteAsync("DELETE Candidates WHERE Id = @id", _both.CandidateId);

        var running = TenantIsolationTests.AnswerAsync(api.Client, change, _both.CandidateId);
        await CommitOnceWaitedForAsync(outside, running, _both.CandidateId, deadlock: false);
        var answer = await running.WaitAsync(Timeout);

        Assert.StartsWith("404", answer);
        // The same request once more, now for an id that is missing from the start.
        Assert.Equal(await TenantIsolationTests.AnswerAsync(api.Client, change, _both.CandidateId), answer);
        Assert.Equal(0, await _both.ScalarAsync<int>($"SELECT COUNT(*) FROM Candidates WHERE TenantId = {_both.Owner.Id}"));
        Assert.Empty(api.DatabaseFailures);
    }

    /// Closure deletes through the filter as well. Outside the tenant's own request it finds no rows, the
    /// tenant row is then still referenced, and everything rolls back.
    [Fact]
    public async Task Closure_OutsideTheTenantsOwnRequest_DeletesNothing()
    {
        var before = await _both.OwnersRowsAsync();
        using (var scope = _fixture.CreateTenantScope(_both.Prober.Id))
        {
            await Assert.ThrowsAsync<SqlException>(() => scope.ServiceProvider.GetRequiredService<IUserRepository>()
                .CloseWithTenantAsync(_both.Owner.UserId, _both.Owner.Id));
        }

        Assert.Equal(before, await _both.OwnersRowsAsync());
        Assert.Equal(1, await _both.ScalarAsync<int>($"SELECT COUNT(*) FROM Users WHERE Id = {_both.Owner.UserId}"));
    }

    private static string[] StatementWarnings(bool deadlock)
        => Attempts(deadlock, n => $"Warning: A database command failed (SqlException, SQL error {n}).");

    private static string[] SaveWarnings(bool deadlock)
        => Attempts(deadlock, n => $"Warning: Saving to the database failed ({(n == 1205 ? "InvalidOperationException" : "DbUpdateException")}, SQL error {n}).");

    /// One line for each time the database said no: first as a deadlock, if there is one, then for the
    /// missing or used degree.
    private static string[] Attempts(bool deadlock, Func<int, string> line)
        => (deadlock ? new[] { 1205, 547 } : [547]).Select(line).ToArray();

    private LoggedApi LoggedOwner() => new(_fixture, _both.Owner.Client);

    private async Task<OutsideTransaction> GiveCandidateAsync(int degreeId)
    {
        var outside = await OutsideTransaction.BeginAsync(_fixture.ConnectionString);
        await outside.ExecuteAsync($"UPDATE Candidates SET DegreeId = {degreeId} WHERE Id = @id", _both.CandidateId);

        return outside;
    }

    private static async Task CommitOnceWaitedForAsync(
        OutsideTransaction outside, Task running, int id, bool deadlock, string table = "Degrees")
    {
        await outside.WaitForWaiterAsync(running);
        if (deadlock)
        {
            // The request holds this row while it waits, so this read can only end with the request made
            // the victim; the outside transaction has the higher priority. It reads no other row, or it
            // could meet the second try and force another deadlock.
            await outside.ExecuteAsync($"SELECT * FROM {table} WITH (READCOMMITTEDLOCK) WHERE Id = @id", id).WaitAsync(Timeout);
            // The second try has to wait too: after the commit it could see the change before it writes.
            await outside.WaitForWaiterAsync(running);
        }

        await outside.CommitAsync();
    }

    private static (string, Func<IServiceProvider, int, Task<bool>>) Candidates(string method, Func<ICandidateRepository, int, Task<bool>> reaches)
        => ($"ICandidateRepository.{method}", (services, tenant) => reaches(services.GetRequiredService<ICandidateRepository>(), tenant));

    private static (string, Func<IServiceProvider, int, Task<bool>>) Degrees(string method, Func<IDegreeRepository, int, Task<bool>> reaches)
        => ($"IDegreeRepository.{method}", (services, tenant) => reaches(services.GetRequiredService<IDegreeRepository>(), tenant));
}
