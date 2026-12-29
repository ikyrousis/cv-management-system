using System.Net;
using System.Net.Http.Json;
using CVManagement.Data;
using CVManagement.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace CVManagement.Tests.Integration;

/// The login timing contract (S5) without a clock: whatever the cause, a failed login does the same
/// expensive work, one password derivation and one query, so its duration cannot name the cause.
[Collection(SqlApiCollection.Name)]
public sealed class LoginTimingTests(SqlApiFixture fixture)
{
    private const string Password = "timing-password-1";

    [Fact]
    public async Task AllLoginFailures_CostOneDerivation()
    {
        var hasher = new CountingHasher(fixture.Factory.Services.GetRequiredService<IOptions<PasswordHasherOptions>>());

        var failures = await FailInEveryWayAsync(
            services => services.AddSingleton<IPasswordHasher<User>>(hasher), hasher.Derivations);

        // Equal work factors too: a cheaper dummy hash would give the unknown address away.
        Assert.All(failures, f => Assert.Equal(failures[0].Work, f.Work));
        Assert.All(failures, f => Assert.StartsWith("verify", Assert.Single(f.Work)));
    }

    [Fact]
    public async Task AllLoginFailures_SendTheSameSingleQuery()
    {
        var statements = new StatementRecorder();

        var failures = await FailInEveryWayAsync(
            services => services.ConfigureDbContext<ApplicationDbContext>(options => options.AddInterceptors(statements)), statements.Seen);

        Assert.All(failures, f => Assert.Equal(failures[0].Work, f.Work));
        Assert.All(failures, f => Assert.StartsWith("SELECT", Assert.Single(f.Work)));
    }

    /// Fails a login for each of the four causes and returns what each one added to the record.
    private async Task<List<(string Cause, string[] Work)>> FailInEveryWayAsync(Action<IServiceCollection> record, List<string> recorded)
    {
        await using var factory = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(record));
        var client = factory.CreateClient();
        var (known, unverified, deactivated) = (NewAddress(), NewAddress(), NewAddress());
        await fixture.SeedAccountAsync(known, Password);
        await fixture.SeedAccountAsync(unverified, Password, verified: false);
        await fixture.SeedAccountAsync(deactivated, Password, active: false);
        (string Cause, string Email, string Password)[] attempts =
        [
            ("unknown address", NewAddress(), Password), ("wrong password", known, "not-the-real-password"),
            ("unverified", unverified, Password), ("deactivated", deactivated, Password),
        ];

        var failures = new List<(string, string[])>();
        foreach (var (cause, email, password) in attempts)
        {
            recorded.Clear();
            var response = await client.PostAsJsonAsync("/api/auth/login", new { email, password });
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            failures.Add((cause, [.. recorded]));
        }

        return failures;
    }

    private static string NewAddress() => $"timing-{Guid.NewGuid():N}@example.test";

    private sealed class CountingHasher(IOptions<PasswordHasherOptions> options) : IPasswordHasher<User>
    {
        /// Marker, algorithm, iterations and salt size: everything that decides what a derivation costs.
        private const int HeaderBytes = 13;

        private readonly PasswordHasher<User> _inner = new(options);

        public List<string> Derivations { get; } = [];

        public string HashPassword(User user, string password)
        {
            Derivations.Add("hash");

            return _inner.HashPassword(user, password);
        }

        public PasswordVerificationResult VerifyHashedPassword(User user, string hashedPassword, string providedPassword)
        {
            Derivations.Add($"verify {Convert.ToHexString(Convert.FromBase64String(hashedPassword)[..HeaderBytes])}");

            return _inner.VerifyHashedPassword(user, hashedPassword, providedPassword);
        }
    }
}
