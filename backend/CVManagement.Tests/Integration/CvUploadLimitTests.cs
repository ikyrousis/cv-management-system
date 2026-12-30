using System.Net;
using System.Net.Http.Headers;
using Xunit;

namespace CVManagement.Tests.Integration;

/// How many CV uploads may run at the same time, with the shipped limits: 2 per tenant and 10 in total.
/// Each upload is held open in the middle of its file, so nothing here depends on timing.
[Collection(SqlApiCollection.Name)]
public sealed class CvUploadLimitTests(SqlApiFixture fixture) : IAsyncLifetime
{
    private const string Password = "upload-limit-password-1";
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
    public async Task ThirdUploadOfATenant_IsRefused_UntilOneFinishes()
    {
        var (tenant, id) = await SignUpAsync();
        var (other, othersId) = await SignUpAsync();
        var first = await HoldAsync(tenant, id);
        var second = await HoldAsync(tenant, id);

        await AssertRefusedAsync(tenant, id);
        Assert.Equal(HttpStatusCode.OK, await UploadAsync(other, othersId));
        Assert.Equal(HttpStatusCode.OK, (await tenant.GetAsync($"/api/candidates/{id}")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, await first.FinishAsync());
        Assert.Equal(HttpStatusCode.OK, await UploadAsync(tenant, id));
        Assert.Equal(HttpStatusCode.OK, await second.FinishAsync());
    }

    [Fact]
    public async Task EleventhUploadOverall_IsRefused_UntilOneFinishes()
    {
        var held = new List<HeldUpload>();
        for (var i = 0; i < 5; i++)
        {
            var (tenant, id) = await SignUpAsync();
            held.Add(await HoldAsync(tenant, id));
            held.Add(await HoldAsync(tenant, id));
        }

        // Refused three times, so a refusal that kept one of this tenant's own two places would show below.
        var (sixth, sixthsId) = await SignUpAsync();
        for (var i = 0; i < 3; i++)
        {
            await AssertRefusedAsync(sixth, sixthsId);
        }

        Assert.Equal(HttpStatusCode.OK, await held[0].FinishAsync());
        Assert.Equal(HttpStatusCode.OK, await UploadAsync(sixth, sixthsId));

        foreach (var upload in held.Skip(1))
        {
            Assert.Equal(HttpStatusCode.OK, await upload.FinishAsync());
        }
    }

    [Fact]
    public async Task AnUploadThatBreaksOff_FreesItsPlace()
    {
        var (tenant, id) = await SignUpAsync();
        var broken = await HoldAsync(tenant, id);
        var other = await HoldAsync(tenant, id);
        await AssertRefusedAsync(tenant, id);

        broken.BreakOff();

        // The server notices the break a moment after the client makes it.
        using var patience = new CancellationTokenSource(Patience);
        while (await UploadAsync(tenant, id) != HttpStatusCode.OK)
        {
            await Task.Delay(25, patience.Token);
        }

        Assert.Equal(HttpStatusCode.OK, await other.FinishAsync());
    }

    private async Task<(HttpClient Tenant, int CandidateId)> SignUpAsync()
    {
        var email = $"upload-limit-{Guid.NewGuid():N}@example.test";
        await fixture.SeedAccountAsync(email, Password);
        var client = await fixture.CreateUserClientAsync(email, Password, new() { AllowAutoRedirect = false });
        _tenants.Add(client);

        var created = await client.PostAsJsonAsync("/api/candidates", TwoTenants.CandidateBody());

        return (client, (await created.Content.ReadFromJsonAsync<CVManagement.DTOs.CandidateDto>())!.Id);
    }

    private static async Task<HttpStatusCode> UploadAsync(HttpClient tenant, int id)
    {
        using var cv = TwoTenants.Cv();
        using var response = await tenant.PostAsync($"/api/candidates/{id}/cv", cv);

        return response.StatusCode;
    }

    private static async Task AssertRefusedAsync(HttpClient tenant, int id)
    {
        using var cv = TwoTenants.Cv();
        using var response = await tenant.PostAsync($"/api/candidates/{id}/cv", cv);

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(5), response.Headers.RetryAfter?.Delta);
    }

    /// Returns once the API is reading the file, so the upload has its place.
    private static async Task<HeldUpload> HoldAsync(HttpClient tenant, int id)
    {
        var upload = new HeldUpload(tenant, $"/api/candidates/{id}/cv");
        await upload.BeingRead.WaitAsync(Patience);

        return upload;
    }

    private sealed class HeldUpload
    {
        private readonly TaskCompletionSource _beingRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _rest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _connection = new();
        private readonly Task<HttpResponseMessage> _response;

        public HeldUpload(HttpClient tenant, string path)
        {
            var file = new HeldFile(this) { Headers = { ContentType = new MediaTypeHeaderValue("application/pdf") } };
            _response = tenant.PostAsync(path, new MultipartFormDataContent { { file, "file", "cv.pdf" } }, _connection.Token);
        }

        public Task BeingRead => _beingRead.Task;

        public async Task<HttpStatusCode> FinishAsync()
        {
            _rest.SetResult();
            using var response = await _response.WaitAsync(Patience);

            return response.StatusCode;
        }

        public void BreakOff() => _connection.Cancel();

        private sealed class HeldFile(HeldUpload upload) : HttpContent
        {
            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            {
                // Far more than the test server buffers, so this only completes when the API reads it.
                await stream.WriteAsync(new byte[1024 * 1024]);
                upload._beingRead.TrySetResult();
                await upload._rest.Task.WaitAsync(upload._connection.Token);
            }

            protected override bool TryComputeLength(out long length)
            {
                length = 0;
                return false;
            }
        }
    }
}
