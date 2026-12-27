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

/// The timing contract of the routes that leave their work to the background worker (S5a, S7):
/// neither the answer to register, resend or forgot password, nor the requests sent right behind it,
/// may tell one kind of address from another. TimingScore says how that is judged.
///
/// Mail is recorded here, not sent, so what a real send costs is outside this test: the README says
/// what was measured for it, and SmtpConnectionTests covers the open connection that keeps it cheap.
/// It also needs few CPUs to mean much: with many to spare, the worker and the burst never meet.
/// EveryAddress_CostsTheSameStatements in AccountJobTests holds on any machine.
[Collection(SqlApiCollection.Name)]
public sealed class RegistrationTimingTests
{
    private const int WarmUps = 15;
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
    [InlineData("forgot-password", "verify")]
    [InlineData("forgot-password", "logout burst")]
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
        var deactivated = NewAddress();
        await _fixture.SeedAccountAsync(unverified, Password, verified: false);
        await _fixture.SeedAccountAsync(deactivated, Password, active: false);

        (string Name, Func<string> Address)[] kinds = route switch
        {
            "register" => [("new", NewAddress), ("existing", () => verified)],
            "resend" => [("unverified", () => unverified), ("unknown", NewAddress), ("verified", () => verified)],
            _ => [("active", () => verified), ("unknown", NewAddress), ("unverified", () => unverified), ("deactivated", () => deactivated)],
        };
        var answers = kinds.ToDictionary(k => k.Name, _ => new List<double>());
        var followUps = kinds.ToDictionary(k => k.Name, _ => new List<double>());
        var jobTimes = new List<double>();
        var window = TimeSpan.FromMilliseconds(100);

        for (var round = -WarmUps; round < TimingScore.Samples; round++)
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
                var answer = await TimingScore.TimeAsync(client, route,
                    route == "register" ? new { email, password = Password } : new { email }, HttpStatusCode.Accepted);
                var answered = Stopwatch.GetTimestamp();
                var followUp = next == "verify"
                    ? await TimingScore.TimeAsync(client, next, new { token = "not-a-real-token" }, HttpStatusCode.BadRequest)
                    : await TimingScore.SlowTimeInBurstAsync(client, window);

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
        _output.WriteLine($"TIMING {route}, {next}: worker done after {TimingScore.Median(jobTimes):N1} ms (slowest {jobTimes.Max():N1}); "
            + $"window {window.TotalMilliseconds:N0} ms, covers {covered:P0} of the jobs");
        if (next != "verify")
        {
            Assert.True(covered >= 0.95, $"The burst outlasted the worker in only {covered:P0} of the samples.");
        }

        TimingScore.AssertIndistinguishable(_output, route, ("answer", answers), (next, followUps));
    }

    private static string NewAddress() => $"timing-{Guid.NewGuid():N}@example.invalid";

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
