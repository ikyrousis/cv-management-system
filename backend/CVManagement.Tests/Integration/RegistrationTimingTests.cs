using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using CVManagement.Abstractions;
using CVManagement.Services;
using CVManagement.Tests.Doubles;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CVManagement.Tests.Integration;

/// The registration timing contract (S5a): neither the answer to register or resend, nor the
/// requests sent right behind it, may tell one kind of address from another. The strongest follow-up
/// is a burst of cheap requests: it runs beside the background worker and feels every bit of CPU the
/// worker takes. Anonymous logouts do no work of their own, so they add the least noise.
///
/// The verdict is a score, not a band in milliseconds: given one sample from each of two kinds of
/// address, how often comparing them tells which is which. Guessing scores 0.5, certainty 1. At 100
/// samples a kind, chance alone moves the score by about 0.04 (one standard deviation), so it hardly
/// ever reaches 0.65.
///
/// Mail is recorded here, not sent, so what a real send costs is outside this test: the README says
/// what was measured for it, and SmtpConnectionTests covers the open connection that keeps it cheap.
/// It also needs few CPUs to mean much: with many to spare, the worker and the burst never meet.
/// EveryAddress_CostsTheSameStatements in AccountJobTests holds on any machine.
[Collection(SqlApiCollection.Name)]
public sealed class RegistrationTimingTests
{
    private const int Samples = 100;
    private const int WarmUps = 15;
    private const double MaxScore = 0.65;
    private const string Password = "timing-password-1";
    private static readonly TimeSpan JobTimeout = TimeSpan.FromSeconds(15);

    private readonly SqlApiFixture _fixture;
    private readonly ITestOutputHelper _output;

    public RegistrationTimingTests(SqlApiFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    [Theory]
    [InlineData("register", "verify")]
    [InlineData("register", "logout burst")]
    [InlineData("resend", "verify")]
    [InlineData("resend", "logout burst")]
    public async Task NeitherTheAnswerNorWhatFollowsIt_TellsOneKindOfAddressFromAnother(string route, string next)
    {
        var jobs = new JobWatch();
        await using var factory = _fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IEmailService>(new RecordingEmailService());
            services.AddScoped<IAccountJobHandler>(provider =>
                new WatchedHandler(ActivatorUtilities.CreateInstance<AccountJobHandler>(provider), jobs));
        }));
        var client = factory.CreateClient();
        var verified = NewAddress();
        var unverified = NewAddress();
        await _fixture.SeedAccountAsync(verified, Password);
        await _fixture.SeedAccountAsync(unverified, Password, verified: false);

        (string Name, Func<string> Address)[] kinds = route == "register"
            ? [("new", NewAddress), ("existing", () => verified)]
            : [("unverified", () => unverified), ("unknown", NewAddress), ("verified", () => verified)];
        var answers = kinds.ToDictionary(k => k.Name, _ => new List<double>());
        var followUps = kinds.ToDictionary(k => k.Name, _ => new List<double>());
        var jobTimes = new List<double>();
        var window = TimeSpan.FromMilliseconds(100);

        for (var round = -WarmUps; round < Samples; round++)
        {
            if (round == 0)
            {
                // Three times what nine in ten jobs needed while a burst competed with them, so that
                // the worker finishes inside the burst; checked below. The same for every kind of address.
                var settled = jobTimes.Skip(jobTimes.Count / 2).Order().ToArray();
                window = TimeSpan.FromMilliseconds(3 * settled[settled.Length * 9 / 10]);
                jobTimes.Clear();
            }

            foreach (var (name, address) in kinds.OrderBy(_ => Random.Shared.Next()))
            {
                var email = address();
                var finished = jobs.WaitForNextAsync();
                var answer = await TimeAsync(client, route,
                    route == "register" ? new { email, password = Password } : new { email }, HttpStatusCode.Accepted);
                var answered = Stopwatch.GetTimestamp();
                var followUp = next == "verify"
                    ? await TimeAsync(client, next, new { token = "not-a-real-token" }, HttpStatusCode.BadRequest)
                    : await SlowTimeInBurstAsync(client, window);

                // The worker has to be done, so one sample cannot leak into the next.
                jobTimes.Add(Stopwatch.GetElapsedTime(answered, await finished.WaitAsync(JobTimeout)).TotalMilliseconds);
                if (round >= 0)
                {
                    answers[name].Add(answer);
                    followUps[name].Add(followUp);
                }

                await Task.Delay(Random.Shared.Next(10, 20));
            }
        }

        var covered = jobTimes.Count(ms => ms <= window.TotalMilliseconds) / (double)jobTimes.Count;
        _output.WriteLine($"TIMING {route}, {next}: worker done after {Median(jobTimes):N1} ms (slowest {jobTimes.Max():N1}); "
            + $"window {window.TotalMilliseconds:N0} ms, covers {covered:P0} of the jobs");
        if (next != "verify")
        {
            Assert.True(covered >= 0.95, $"The burst outlasted the worker in only {covered:P0} of the samples.");
        }

        var scores = Scores("answer", answers).Concat(Scores(next, followUps)).ToArray();
        Assert.All(scores, s => Assert.True(s.Score <= MaxScore,
            $"{route}, {s.What}: one sample tells {s.Pair} apart with score {s.Score:N2}, above {MaxScore}"));
    }

    /// How much of the window was lost to slow answers: the time answers took beyond twice the
    /// typical one. One request at a time on purpose. More senders fill the CPUs themselves, and that
    /// hides the worker.
    private static async Task<double> SlowTimeInBurstAsync(HttpClient client, TimeSpan window)
    {
        var times = new List<double>();
        for (var clock = Stopwatch.StartNew(); clock.Elapsed < window;)
        {
            var sent = Stopwatch.GetTimestamp();
            using var response = await client.PostAsync("/api/auth/logout", null);
            times.Add(Stopwatch.GetElapsedTime(sent).TotalMilliseconds);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        var typical = Median(times);

        return times.Sum(t => Math.Max(0, t - 2 * typical));
    }

    private List<(string What, string Pair, double Score)> Scores(string what, Dictionary<string, List<double>> samples)
    {
        var scores = new List<(string What, string Pair, double Score)>();
        var kinds = samples.Keys.ToArray();
        for (var i = 0; i < kinds.Length; i++)
        {
            for (var j = i + 1; j < kinds.Length; j++)
            {
                var (a, b) = (samples[kinds[i]], samples[kinds[j]]);
                var slower = a.Sum(x => b.Sum(y => x > y ? 1 : x < y ? 0 : 0.5)) / (a.Count * b.Count);
                scores.Add((what, $"{kinds[i]} and {kinds[j]}", Math.Max(slower, 1 - slower)));
                _output.WriteLine($"TIMING {what}: {kinds[i]} {Median(a):N2} ms, {kinds[j]} {Median(b):N2} ms, score {scores[^1].Score:N2}");
            }
        }

        return scores;
    }

    private static async Task<double> TimeAsync(HttpClient client, string route, object body, HttpStatusCode expected)
    {
        var stopwatch = Stopwatch.StartNew();
        var response = await client.PostAsJsonAsync($"/api/auth/{route}", body);
        stopwatch.Stop();
        Assert.Equal(expected, response.StatusCode);

        return stopwatch.Elapsed.TotalMilliseconds;
    }

    private static string NewAddress() => $"timing-{Guid.NewGuid():N}@example.invalid";

    private static double Median(List<double> samples)
    {
        var sorted = samples.Order().ToArray();
        return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
    }

    /// Reports when the worker finished the one job in flight.
    private sealed class JobWatch
    {
        private volatile TaskCompletionSource<long> _next = new();

        public Task<long> WaitForNextAsync()
            => (_next = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        public void Finished() => _next.TrySetResult(Stopwatch.GetTimestamp());
    }

    private sealed class WatchedHandler(IAccountJobHandler inner, JobWatch jobs) : IAccountJobHandler
    {
        public async Task HandleAsync(AccountJob job, CancellationToken cancellationToken)
        {
            await inner.HandleAsync(job, cancellationToken);
            jobs.Finished();
        }
    }
}
