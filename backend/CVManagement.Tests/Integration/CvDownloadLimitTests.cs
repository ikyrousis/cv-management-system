namespace CVManagement.Tests.Integration;

/// How many CV downloads may run at the same time, with the shipped limits: 4 per tenant and 20 in total.
/// A download is held open by not reading it: the CV is far larger than what the test server buffers, so
/// the API cannot finish sending it. Nothing here depends on timing.
[Collection(SqlApiCollection.Name)]
public sealed class CvDownloadLimitTests(SqlApiFixture fixture) : IAsyncLifetime
{
    private const string Password = "download-limit-password-1";
    private const int CvBytes = 1024 * 1024;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly List<HttpClient> _tenants = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var tenant in _tenants)
        {
            await tenant.PostAsJsonAsync("/api/auth/close", new { password = Password });
        }
    }

    [Fact]
    public async Task FifthDownloadOfATenant_IsRefused_UntilOneFinishes()
    {
        var (tenant, cv) = await SignUpAsync();
        var (other, othersCv) = await SignUpAsync();
        var held = await HoldAsync(tenant, cv, 4);

        await AssertRefusedAsync(tenant, cv);
        await ReadAsync(await OpenAsync(other, othersCv));
        using (var upload = TwoTenants.Cv(CvBytes))
        {
            Assert.Equal(HttpStatusCode.OK, (await tenant.PostAsync(cv, upload)).StatusCode);
        }

        await ReadAsync(held[0]);
        await ReadAsync(await OpenAsync(tenant, cv));

        foreach (var download in held.Skip(1))
        {
            await ReadAsync(download);
        }
    }

    [Fact]
    public async Task TwentyFirstDownloadOverall_IsRefused_UntilOneFinishes()
    {
        var held = new List<HttpResponseMessage>();
        for (var i = 0; i < 5; i++)
        {
            var (tenant, cv) = await SignUpAsync();
            held.AddRange(await HoldAsync(tenant, cv, 4));
        }

        // Refused five times, so a refusal that kept one of this tenant's own four places would show below.
        var (sixth, sixthsCv) = await SignUpAsync();
        for (var i = 0; i < 5; i++)
        {
            await AssertRefusedAsync(sixth, sixthsCv);
        }

        await ReadAsync(held[0]);
        await ReadAsync(await OpenAsync(sixth, sixthsCv));

        foreach (var download in held.Skip(1))
        {
            await ReadAsync(download);
        }
    }

    [Fact]
    public async Task ADownloadThatBreaksOff_FreesItsPlace()
    {
        var (tenant, cv) = await SignUpAsync();
        var held = await HoldAsync(tenant, cv, 4);
        await AssertRefusedAsync(tenant, cv);

        held[0].Dispose();

        // The server notices the break a moment after the client makes it.
        using var patience = new CancellationTokenSource(Patience);
        HttpResponseMessage next;
        while ((next = await OpenAsync(tenant, cv)).StatusCode != HttpStatusCode.OK)
        {
            await Task.Delay(25, patience.Token);
        }

        foreach (var download in held.Skip(1).Append(next))
        {
            await ReadAsync(download);
        }
    }

    private async Task<(HttpClient Tenant, string Cv)> SignUpAsync()
    {
        var email = $"download-limit-{Guid.NewGuid():N}@example.test";
        await fixture.SeedAccountAsync(email, Password);
        var client = await fixture.CreateUserClientAsync(email, Password);
        _tenants.Add(client);

        var path = $"/api/candidates/{await TwoTenants.AddCandidateAsync(new(0, 0, client))}/cv";
        using var cv = TwoTenants.Cv(CvBytes);
        (await client.PostAsync(path, cv)).EnsureSuccessStatusCode();

        return (client, path);
    }

    /// Returns at the headers, with the file still to come.
    private static Task<HttpResponseMessage> OpenAsync(HttpClient tenant, string cv)
        => tenant.GetAsync(cv, HttpCompletionOption.ResponseHeadersRead);

    private static async Task<List<HttpResponseMessage>> HoldAsync(HttpClient tenant, string cv, int count)
    {
        var held = new List<HttpResponseMessage>();
        for (var i = 0; i < count; i++)
        {
            held.Add(await OpenAsync(tenant, cv));
            Assert.Equal(HttpStatusCode.OK, held[^1].StatusCode);
        }

        return held;
    }

    private static async Task ReadAsync(HttpResponseMessage download)
    {
        using (download)
        {
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            Assert.Equal(CvBytes, (await download.Content.ReadAsByteArrayAsync().WaitAsync(Patience)).Length);
        }
    }

    private static async Task AssertRefusedAsync(HttpClient tenant, string cv)
    {
        using var response = await OpenAsync(tenant, cv);

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(5), response.Headers.RetryAfter?.Delta);
    }
}
