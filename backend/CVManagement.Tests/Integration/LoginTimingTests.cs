using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using CVManagement.Abstractions;
using CVManagement.DTOs;
using CVManagement.Entities;
using CVManagement.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CVManagement.Tests.Integration;

/// The login timing contract (S5): every failure costs one password derivation, so the four
/// failure causes must be indistinguishable on the clock. The band is relative, not a constant:
/// one derivation is measured in-process with the registered hasher (median of 10), and every
/// failure median must sit inside a fraction of it, with the failure medians close to each other.
/// Machine speed then moves the assertions with the measurements instead of breaking them.
/// Success is measured and printed for the record but stays outside the band: session issuance
/// adds work by design.
[Collection(SqlApiCollection.Name)]
public sealed class LoginTimingTests
{
    private const int Samples = 20;
    private const int DerivationSamples = 10;

    /// A failure median below this fraction of one derivation means the derivation was not paid.
    private const double FailureFloorFraction = 0.6;

    /// The four failure medians must sit inside this fraction of one derivation of each other:
    /// wide separation means one path skipped or added work.
    private const double SpreadCeilingFraction = 0.4;

    private readonly SqlApiFixture _fixture;
    private readonly ITestOutputHelper _output;

    public LoginTimingTests(SqlApiFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    [Fact]
    public async Task AllLoginFailures_CostOneDerivation_AndSitInOneTimeBand()
    {
        var unverifiedEmail = $"timing-unverified-{Guid.NewGuid():N}@example.test";
        var inactiveEmail = $"timing-inactive-{Guid.NewGuid():N}@example.test";

        await _fixture.SeedAccountAsync(unverifiedEmail, "timing-password-1", verified: false);
        var inactiveId = await _fixture.SeedAccountAsync(inactiveEmail, "timing-password-1");
        using (var scope = _fixture.Factory.Services.CreateScope())
        {
            Assert.True(await scope.ServiceProvider
                .GetRequiredService<IUserRepository>()
                .DeactivateWithRevocationAsync(inactiveId, DateTime.UtcNow));
        }

        // The yardstick: one derivation through the hasher the API itself registered, whose
        // parameters the dummy path replays on every miss.
        var derivationMs = MeasureOneDerivationAsync();

        var cases = new (string Name, string Email, string Password)[]
        {
            ("unknown-address", $"timing-unknown-{Guid.NewGuid():N}@example.test", "timing-password-1"),
            ("wrong-password", SqlApiFixture.FixtureEmail, "not-the-real-password"),
            ("unverified-account", unverifiedEmail, "timing-password-1"),
            ("inactive-account", inactiveEmail, "timing-password-1"),
        };

        var medians = new Dictionary<string, double>();
        foreach (var (name, email, password) in cases)
        {
            medians[name] = await MeasureAsync(name, email, password);
        }

        var success = await MeasureSuccessAsync();

        _output.WriteLine($"LOGIN-TIMING one derivation (in-process, registered hasher): " +
                          $"median {derivationMs:N1} ms");
        foreach (var (key, times) in _samples)
        {
            _output.WriteLine($"LOGIN-SAMPLES {key}: n={times.Count} min {times.Min():N1} " +
                              $"median {Median(times):N1} max {times.Max():N1}");
        }

        foreach (var (key, value) in medians)
        {
            Assert.True(value >= derivationMs * FailureFloorFraction,
                $"{key} median {value:N1} ms is below {FailureFloorFraction:P0} of one derivation " +
                $"({derivationMs:N1} ms): that path is not paying the derivation cost");
        }

        var lo = medians.Values.Min();
        var hi = medians.Values.Max();
        Assert.True(hi - lo <= derivationMs * SpreadCeilingFraction,
            $"failure medians spread {hi - lo:N1} ms, above {SpreadCeilingFraction:P0} of one " +
            $"derivation ({derivationMs:N1} ms): " +
            string.Join(", ", medians.Select(m => $"{m.Key}={m.Value:N1}")));
    }

    /// The sharper look at the same failures: one sample of each, compared. The burst right behind the
    /// answer covers work a failed login might leave running; today it leaves none.
    [Fact]
    public async Task NoLoginFailure_IsToldFromAnother_ByItsAnswerOrTheBurstBehindIt()
    {
        const string password = "timing-password-1";
        const int warmUps = 10;
        var window = TimeSpan.FromMilliseconds(40);
        string NewAddress() => $"timing-login-{Guid.NewGuid():N}@example.test";
        var (known, unverified, deactivated) = (NewAddress(), NewAddress(), NewAddress());
        await _fixture.SeedAccountAsync(known, password);
        await _fixture.SeedAccountAsync(unverified, password, verified: false);
        await _fixture.SeedAccountAsync(deactivated, password, active: false);

        (string Name, Func<string> Address, string Password)[] kinds =
        [
            ("unknown", NewAddress, password), ("wrong password", () => known, "not-the-real-password"),
            ("unverified", () => unverified, password), ("deactivated", () => deactivated, password),
        ];
        var answers = kinds.ToDictionary(k => k.Name, _ => new List<double>());
        var bursts = kinds.ToDictionary(k => k.Name, _ => new List<double>());
        var client = _fixture.Factory.CreateClient();

        for (var round = -warmUps; round < TimingScore.Samples; round++)
        {
            foreach (var (name, address, attempt) in kinds.OrderBy(_ => Random.Shared.Next()))
            {
                var answer = await TimingScore.TimeAsync(
                    client, "login", new { email = address(), password = attempt }, HttpStatusCode.Unauthorized);
                var burst = await TimingScore.SlowTimeInBurstAsync(client, window);
                if (round >= 0)
                {
                    answers[name].Add(answer);
                    bursts[name].Add(burst);
                }
            }
        }

        TimingScore.AssertIndistinguishable(_output, "login", ("answer", answers), ("logout burst", bursts));
    }

    private readonly Dictionary<string, List<double>> _samples = new();

    private static double Median(List<double> sorted) => sorted[sorted.Count / 2];

    private double MeasureOneDerivationAsync()
    {
        using var scope = _fixture.Factory.Services.CreateScope();
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<User>>();
        var dummyHash = scope.ServiceProvider.GetRequiredService<DummyPasswordHash>();

        var samples = new List<double>(DerivationSamples);
        for (var i = 0; i < DerivationSamples; i++)
        {
            var stopwatch = Stopwatch.StartNew();
            // The same call the miss path pays: the dummy record's hash at registered strength.
            hasher.VerifyHashedPassword(
                new User { Email = "yardstick@example.test", EmailLookupHash = new byte[32] },
                dummyHash.Value,
                "timing-yardstick-password");
            stopwatch.Stop();
            samples.Add(stopwatch.Elapsed.TotalMilliseconds);
        }

        samples.Sort();
        _samples["single-derivation(in-process)"] = samples;
        return Median(samples);
    }

    private async Task<double> MeasureAsync(string name, string email, string password)
    {
        var client = _fixture.Factory.CreateClient();
        var samples = new List<double>(Samples);

        for (var i = 0; i < Samples; i++)
        {
            var stopwatch = Stopwatch.StartNew();
            var response = await client.PostAsJsonAsync("/api/auth/login", new { email, password });
            stopwatch.Stop();

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            samples.Add(stopwatch.Elapsed.TotalMilliseconds);
        }

        samples.Sort();
        _samples[name] = samples;
        return Median(samples);
    }

    private async Task<double> MeasureSuccessAsync()
    {
        var client = _fixture.Factory.CreateClient();
        var samples = new List<double>(Samples);

        for (var i = 0; i < Samples; i++)
        {
            var stopwatch = Stopwatch.StartNew();
            var response = await client.PostAsJsonAsync("/api/auth/login",
                new { email = SqlApiFixture.FixtureEmail, password = SqlApiFixture.FixturePassword });
            stopwatch.Stop();

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            samples.Add(stopwatch.Elapsed.TotalMilliseconds);
        }

        samples.Sort();
        _samples["success(with session issuance)"] = samples;
        return Median(samples);
    }
}
