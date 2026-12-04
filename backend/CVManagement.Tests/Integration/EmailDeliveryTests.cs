using CVManagement.Abstractions;
using CVManagement.Services;
using CVManagement.Tests.Doubles;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CVManagement.Tests.Integration;

/// The email seam S4 will build on: the shipped host wires the SMTP sender, and a test host can
/// swap the deterministic recorder in through the interface. Nothing here contacts an SMTP
/// server, Mailpit or DNS - the recorder test delivers to memory.
[Collection(SqlApiCollection.Name)]
public sealed class EmailDeliveryTests
{
    private readonly SqlApiFixture _fixture;

    public EmailDeliveryTests(SqlApiFixture fixture) => _fixture = fixture;

    [Fact]
    public void ShippedHost_RegistersTheSmtpService()
    {
        using var scope = _fixture.Factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IEmailService>();

        Assert.IsType<SmtpEmailService>(service);
    }

    [Fact]
    public async Task RecorderReplacement_DeliversToMemoryAndExposesTheLink()
    {
        var recorder = new RecordingEmailService();

        using var factory = _fixture.Factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IEmailService>(recorder)));

        using (var scope = factory.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<IEmailService>();
            await service.SendAsync("someone@example.invalid", "Verify your address",
                "Open https://cv.example.invalid/verify-email?t=token-value to continue.");
        }

        var sent = Assert.Single(recorder.Messages);
        Assert.Equal("someone@example.invalid", sent.Recipient);
        Assert.Equal("Verify your address", sent.Subject);
        Assert.Contains("verify-email?t=token-value", recorder.BodyContaining("verify-email"));
    }
}
