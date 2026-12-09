using CVManagement.Entities;
using CVManagement.Validation;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CVManagement.Tests.Integration;

/// The work factor claim, proven through the real host's service provider rather than a
/// hand-built options object: whatever DI hands out for IPasswordHasher<User> must stamp
/// headers with AuthLimits.Pbkdf2Iterations. If the Configure call in Program.cs is dropped,
/// the framework default leaks in and this fact fails.
[Collection(SqlApiCollection.Name)]
public sealed class PasswordHasherRegistrationTests
{
    private readonly SqlApiFixture _fixture;

    public PasswordHasherRegistrationTests(SqlApiFixture fixture) => _fixture = fixture;

    [Fact]
    public void HostRegisteredHasher_StampsTheConfiguredWorkFactor()
    {
        using var scope = _fixture.Factory.Services.CreateScope();
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<User>>();

        var stored = hasher.HashPassword(
            new User { Id = 1, Username = "di-probe", Role = AuthLimits.UserRole },
            "di-probe-password");

        // Identity writes the v2 header integers big-endian: marker, prf id, iterations, salt size.
        using var stream = new MemoryStream(Convert.FromBase64String(stored));
        using var reader = new BinaryReader(stream);
        Assert.Equal(0x01, reader.ReadByte());
        Assert.Equal(2, ReadBigEndianInt32(reader));
        Assert.Equal(AuthLimits.Pbkdf2Iterations, ReadBigEndianInt32(reader));
    }

    private static int ReadBigEndianInt32(BinaryReader reader)
    {
        var bytes = reader.ReadBytes(4);
        if (BitConverter.IsLittleEndian)
        {
            Array.Reverse(bytes);
        }

        return BitConverter.ToInt32(bytes);
    }
}
