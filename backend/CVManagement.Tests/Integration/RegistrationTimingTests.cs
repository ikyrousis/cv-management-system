using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using CVManagement.Abstractions;
using CVManagement.Entities;
using CVManagement.Services;
using CVManagement.Tests.Doubles;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CVManagement.Tests.Integration;

/// The registration timing contract (S5a): neither the answer to register or resend, nor the answer
/// to a request sent right behind it, may tell an address that causes work from one that does not.
/// The hardest follow-up is a login for the same address halfway through the worker's transaction:
/// it reads the very row being inserted, and would wait for it without snapshot reads.
///
/// The band is relative. The yardstick is the hidden work itself: what the worker spends on an
/// address that causes work, minus what it spends on one that does not, measured in the same run.
/// Two medians may differ by at most a third of that, so doing the work before answering, which
/// moves a median by all of it, always fails.
[Collection(SqlApiCollection.Name)]
public sealed class RegistrationTimingTests
{
    private const int Samples = 25;
    private const double BandFraction = 1.0 / 3;
    private const string Password = "timing-password-1";

    private readonly SqlApiFixture _fixture;
    private readonly ITestOutputHelper _output;

    public RegistrationTimingTests(SqlApiFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    [Theory]
    [InlineData("register", "verify", false)]
    [InlineData("register", "login", false)]
    [InlineData("register", "login", true)]
    [InlineData("resend", "verify", false)]
    [InlineData("resend", "login", true)]
    public async Task NeitherTheAnswerNorTheNextOne_TellsWhetherTheAddressCausedWork(
        string route, string next, bool halfwayThroughTheWork)
    {
        await using var factory = _fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(
            services => services.AddSingleton<IEmailService>(new RecordingEmailService())));
        var client = factory.CreateClient();
        var verified = NewAddress();
        var unverified = NewAddress();
        await _fixture.SeedAccountAsync(verified, Password);
        await _fixture.SeedAccountAsync(unverified, Password, verified: false);

        // The first case is the one that causes work.
        (string Name, Func<string> Address)[] cases = route == "register"
            ? [("new", NewAddress), ("existing", () => verified)]
            : [("unverified", () => unverified), ("unknown", NewAddress), ("verified", () => verified)];

        var hiddenWork = await MeasureHiddenWorkAsync(factory.Services, route, cases[0].Address, cases[1].Address);
        var answers = cases.ToDictionary(c => c.Name, _ => new List<double>());
        var followUps = cases.ToDictionary(c => c.Name, _ => new List<double>());

        for (var round = -2; round < Samples; round++)
        {
            foreach (var (name, address) in cases.OrderBy(_ => Random.Shared.Next()))
            {
                var email = address();
                var answer = await TimeAsync(client, route,
                    route == "register" ? new { email, password = Password } : new { email }, HttpStatusCode.Accepted);
                if (halfwayThroughTheWork)
                {
                    // A busy loop on purpose. Task.Delay and SpinWait.SpinUntil both sleep, and a
                    // sleep on Windows can outlast the work this is meant to land in the middle of.
                    var elapsed = Stopwatch.StartNew();
                    while (elapsed.Elapsed.TotalMilliseconds < hiddenWork / 2)
                    {
                        Thread.SpinWait(50);
                    }
                }

                var followUp = next == "login"
                    ? await TimeAsync(client, next, new { email, password = "not-the-password" }, HttpStatusCode.Unauthorized)
                    : await TimeAsync(client, next, new { token = "not-a-real-token" }, HttpStatusCode.BadRequest);

                // The first rounds only warm up.
                if (round >= 0)
                {
                    answers[name].Add(answer);
                    followUps[name].Add(followUp);
                }

                // Let the worker finish, so one sample cannot leak into the next.
                await Task.Delay(Random.Shared.Next(30, 45));
            }
        }

        var band = hiddenWork * BandFraction;
        _output.WriteLine($"TIMING {route}: hidden work {hiddenWork:N1} ms, band {band:N1} ms");
        var spreads = new[] { ("answer", Spread(answers)), ($"next request ({next})", Spread(followUps)) };
        foreach (var (what, spread) in spreads)
        {
            Assert.True(spread <= band,
                $"{route}, {what}: medians differ by {spread:N1} ms, above the {band:N1} ms band");
        }
    }

    private double Spread(Dictionary<string, List<double>> samples)
    {
        var medians = samples.ToDictionary(s => s.Key, s => Median(s.Value));
        var spread = medians.Values.Max() - medians.Values.Min();
        _output.WriteLine("TIMING medians " + string.Join(", ", medians.Select(m => $"{m.Key} {m.Value:N1}")) + $"; spread {spread:N1} ms");
        return spread;
    }

    private static async Task<double> MeasureHiddenWorkAsync(
        IServiceProvider services, string route, Func<string> withWork, Func<string> withoutWork)
    {
        var blind = services.GetRequiredService<IEmailBlindIndex>();
        string hash;
        using (var scope = services.CreateScope())
        {
            hash = scope.ServiceProvider.GetRequiredService<IPasswordHasher<User>>().HashPassword(new User(), Password);
        }

        async Task<double> MedianOfAsync(Func<string> address)
        {
            var samples = new List<double>();
            for (var i = -2; i < 15; i++)
            {
                var identity = blind.Create(address());
                AccountJob job = route == "register"
                    ? new RegisterAccountJob(identity.Email, identity.LookupHash, hash)
                    : new ResendVerificationJob(identity.LookupHash);
                using var scope = services.CreateScope();
                var handler = scope.ServiceProvider.GetRequiredService<IAccountJobHandler>();
                var stopwatch = Stopwatch.StartNew();
                await handler.HandleAsync(job, CancellationToken.None);
                if (i >= 0)
                {
                    samples.Add(stopwatch.Elapsed.TotalMilliseconds);
                }
            }

            return Median(samples);
        }

        return await MedianOfAsync(withWork) - await MedianOfAsync(withoutWork);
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
}
