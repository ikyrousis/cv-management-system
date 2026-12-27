using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Xunit;

namespace CVManagement.Tests.Integration;

/// What the timing contracts of registration, recovery and login are judged by. The strongest way to
/// learn something from behind an answer is a burst of cheap requests: it runs beside whatever work
/// the answer left and feels every bit of CPU that takes. Anonymous logouts do no work of their own,
/// so they add the least noise.
///
/// The verdict is a score, not a band in milliseconds: given one sample from each of two kinds of
/// address, how often comparing them tells which is which. Guessing scores 0.5, certainty 1. At 100
/// samples a kind, chance alone moves the score by about 0.04 (one standard deviation), so it hardly
/// ever reaches 0.65.
internal static class TimingScore
{
    public const int Samples = 100;
    private const double MaxScore = 0.65;

    /// Compares every two kinds, prints the scores and fails on one that tells them apart.
    public static void AssertIndistinguishable(
        ITestOutputHelper output, string route, params (string What, Dictionary<string, List<double>> Samples)[] measured)
    {
        var scores = measured.SelectMany(m => Scores(output, route, m.What, m.Samples)).ToArray();

        Assert.All(scores, s => Assert.True(s.Score <= MaxScore,
            $"{route}, {s.What}: one sample tells {s.Pair} apart with score {s.Score:N2}, above {MaxScore}"));
    }

    /// How much of the window was lost to slow answers: the time answers took beyond twice the
    /// typical one. One request at a time on purpose. More senders fill the CPUs themselves, and that
    /// hides the work the burst is after.
    public static async Task<double> SlowTimeInBurstAsync(HttpClient client, TimeSpan window)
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

    public static async Task<double> TimeAsync(HttpClient client, string route, object body, HttpStatusCode expected)
    {
        var stopwatch = Stopwatch.StartNew();
        var response = await client.PostAsJsonAsync($"/api/auth/{route}", body);
        stopwatch.Stop();
        Assert.Equal(expected, response.StatusCode);

        return stopwatch.Elapsed.TotalMilliseconds;
    }

    public static double Median(List<double> samples)
    {
        var sorted = samples.Order().ToArray();
        return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
    }

    private static List<(string What, string Pair, double Score)> Scores(
        ITestOutputHelper output, string route, string what, Dictionary<string, List<double>> samples)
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
                output.WriteLine($"TIMING {route}, {what}: {kinds[i]} {Median(a):N2} ms, {kinds[j]} {Median(b):N2} ms, score {scores[^1].Score:N2}");
            }
        }

        return scores;
    }
}
