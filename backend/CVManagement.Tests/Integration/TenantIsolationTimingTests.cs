using System.Diagnostics;

namespace CVManagement.Tests.Integration;

/// Does the time of an answer tell another tenant's id from a missing one? SQL Server finds the other
/// tenant's row before it rejects it, so the two can never be exactly equal; TimingScore says how equal
/// is enough. No work is left behind an answer here, so the answer is all there is to time.
/// AnotherTenantsId_CostsTheStatementsOfAMissingOne holds on any machine.
[Collection(SqlApiCollection.Name)]
public sealed class TenantIsolationTimingTests(SqlApiFixture fixture, ITestOutputHelper output) : IAsyncLifetime
{
    private const int WarmUps = 20;

    /// Twice the usual number: eleven routes are compared, and chance must not fail one of them.
    private const int Samples = 2 * TimingScore.Samples;

    private TwoTenants _both = null!;

    /// With a CV of a megabyte, so that a query which reads the row shows.
    public async Task InitializeAsync() => _both = await TwoTenants.CreateAsync(fixture, 1024 * 1024);

    public Task DisposeAsync() => _both.CloseAsync();

    [Fact]
    public async Task TheAnswer_DoesNotTellAnotherTenantsIdFromAMissingOne()
    {
        var own = await TwoTenants.AddCandidateAsync(_both.Prober);
        var deletedCandidate = await TwoTenants.AddCandidateAsync(_both.Owner);
        var deletedDegree = await TwoTenants.AddDegreeAsync(_both.Owner, "Deleted");
        await _both.Owner.Client.DeleteAsync($"/api/candidates/{deletedCandidate}");
        await _both.Owner.Client.DeleteAsync($"/api/degrees/{deletedDegree}");
        var measured = new List<(string, Dictionary<string, List<double>>)>();

        foreach (var probe in Probe.ByPath.Concat(Probe.ByDegreeInBody(own)))
        {
            var foreign = !probe.OnDegree ? _both.CandidateId : _both.UsedDegreeId;
            var deleted = probe.OnDegree ? deletedDegree : deletedCandidate;
            var samples = new Dictionary<string, List<double>> { ["another tenant's"] = [], ["missing"] = [] };

            for (var round = -WarmUps; round < Samples; round++)
            {
                // Missing ids are of two sorts: used once, and never used.
                (string Kind, int Id)[] kinds = [("another tenant's", foreign), ("missing", round % 2 == 0 ? deleted : int.MaxValue - 7)];
                foreach (var (kind, id) in kinds.OrderBy(_ => Random.Shared.Next()))
                {
                    var sent = Stopwatch.GetTimestamp();
                    using var response = await probe.SendAsync(_both.Prober.Client, id);
                    var elapsed = Stopwatch.GetElapsedTime(sent).TotalMilliseconds;
                    Assert.Equal(probe.Refusal, response.StatusCode);
                    if (round >= 0)
                    {
                        samples[kind].Add(elapsed);
                    }
                }
            }

            measured.Add((probe.InBody ? $"{probe.Method} candidate with the degree" : probe.Name, samples));
        }

        TimingScore.AssertIndistinguishable(output, "isolation", [.. measured]);
    }
}
