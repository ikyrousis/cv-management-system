using System.Security.Cryptography;
using System.Text;
using CVManagement.Services;
using Xunit;

namespace CVManagement.Tests.Unit;

public sealed class EmailTokenServiceTests
{
    private static readonly TimeProvider Clock = new FixedTimeProvider(new DateTimeOffset(2025, 3, 1, 0, 0, 0, TimeSpan.Zero));

    [Fact]
    public void Issue_RawIsBase64UrlOf256RandomBytes_AndDistinct()
    {
        var sut = new EmailTokenService(Clock);

        var first = sut.Issue(TimeSpan.FromMinutes(10));
        var second = sut.Issue(TimeSpan.FromMinutes(10));

        Assert.NotEqual(first.Raw, second.Raw);
        // 32 bytes base64 (44 chars, '=' padded) minus padding, '+'/'/' replaced.
        Assert.Equal(43, first.Raw.Length);
        Assert.DoesNotContain('=', first.Raw);
        Assert.DoesNotContain('+', first.Raw);
        Assert.DoesNotContain('/', first.Raw);
    }

    [Fact]
    public void Issue_HashIsPlaintextSha256OfTheRawValue()
    {
        var sut = new EmailTokenService(Clock);

        var material = sut.Issue(TimeSpan.FromMinutes(10));

        var expected = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(material.Raw)));
        Assert.Equal(expected, material.Hash);
        Assert.NotEqual(material.Raw, material.Hash);
    }

    [Fact]
    public void Issue_ExpiryComesFromThePassedLifetimeNotAnyAmbientWindow()
    {
        var sut = new EmailTokenService(Clock);

        var shortLived = sut.Issue(TimeSpan.FromMinutes(15));
        var longLived = sut.Issue(TimeSpan.FromDays(2));

        Assert.Equal(Clock.GetUtcNow().UtcDateTime, shortLived.CreatedAtUtc);
        Assert.Equal(Clock.GetUtcNow().AddMinutes(15).UtcDateTime, shortLived.ExpiresAtUtc);
        Assert.Equal(Clock.GetUtcNow().AddDays(2).UtcDateTime, longLived.ExpiresAtUtc);
    }
}
