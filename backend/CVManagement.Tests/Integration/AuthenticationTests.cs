using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using CVManagement.Services;
using CVManagement.Abstractions;
using CVManagement.Data;
using CVManagement.DTOs;
using CVManagement.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace CVManagement.Tests.Integration;

/// Every security claim about authentication, asserted against the running API. The fixture
/// holds one verified account used as the standard identity; authentication is by email, and
/// every identity carries a tenant.
[Collection(SqlApiCollection.Name)]
public sealed class AuthenticationTests
{
    private readonly SqlApiFixture _fixture;

    public AuthenticationTests(SqlApiFixture fixture) => _fixture = fixture;

    [Fact]
    public void MissingSigningKey_FailsTheStartupLoudly()
    {
        // An API that boots without its signing key would serve every endpoint unauthenticated,
        // so startup must refuse instead. The exception may arrive wrapped; the message is the evidence.
        var previous = Environment.GetEnvironmentVariable("CvAuth__SigningKey");
        Environment.SetEnvironmentVariable("CvAuth__SigningKey", null);

        try
        {
            Exception? failure = null;
            try
            {
                using var factory = new ApiFactory();
                factory.CreateClient();
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            Assert.NotNull(failure);
            Assert.Contains("CvAuth", failure!.ToString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("CvAuth__SigningKey", previous);
        }
    }

    [Fact]
    public async Task Login_UnknownAddressAndWrongPassword_AnswerIdentically()
    {
        var client = _fixture.Factory.CreateClient();

        var unknown = await client.PostAsJsonAsync("/api/auth/login",
            new { email = "no-such@example.test", password = "some-password-123" });
        var wrong = await client.PostAsJsonAsync("/api/auth/login",
            new { email = SqlApiFixture.FixtureEmail, password = "not-the-real-password" });

        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);

        // The response body is the oracle. ASP.NET Core stamps every client error with a random
        // per-request traceId, which says nothing about the credential, so it is stripped before
        // the comparison: everything left must be identical for the two failure causes.
        Assert.Equal(StripTraceId(await unknown.Content.ReadAsStringAsync()),
            StripTraceId(await wrong.Content.ReadAsStringAsync()));
    }

    [Fact]
    public async Task Login_AllFourFailureCauses_AnswerTheSameBody()
    {
        // The full set: unknown address, wrong password, unverified account, deactivated account.
        // Every response body, with the random per-request traceId stripped, must be one value:
        // the wire answer cannot name the cause, so probing cannot split accounts from misses or
        // states.
        var client = _fixture.Factory.CreateClient();

        var unverifiedEmail = $"body-unverified-{Guid.NewGuid():N}@example.test";
        await _fixture.SeedAccountAsync(unverifiedEmail, "body-password-1", verified: false);

        var inactiveEmail = $"body-inactive-{Guid.NewGuid():N}@example.test";
        var inactiveId = await _fixture.SeedAccountAsync(inactiveEmail, "body-password-1");
        using (var scope = _fixture.Factory.Services.CreateScope())
        {
            Assert.True(await scope.ServiceProvider
                .GetRequiredService<IUserRepository>()
                .DeactivateWithRevocationAsync(inactiveId, DateTime.UtcNow));
        }

        var attempts = new[]
        {
            new { email = "body-nobody@example.test", password = "body-password-1" },
            new { email = SqlApiFixture.FixtureEmail, password = "not-the-real-password" },
            new { email = unverifiedEmail, password = "body-password-1" },
            new { email = inactiveEmail, password = "body-password-1" },
        };

        var bodies = new List<string>();
        foreach (var attempt in attempts)
        {
            var response = await client.PostAsJsonAsync("/api/auth/login", attempt);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            bodies.Add(StripTraceId(await response.Content.ReadAsStringAsync()));
        }

        Assert.Equal(1, bodies.Distinct().Count());
    }

    [Fact]
    public async Task TamperedTenantClaim_DoesNotSurviveVerification()
    {
        // A genuine token from a real login, its payload rewritten to claim a different tenant
        // while the original signature is kept: the API must treat it as tampered, not as a
        // tenant switch. (Cross-tenant authorization is S8's gate; signature failure is this one.)
        var login = await _fixture.Factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { email = SqlApiFixture.FixtureEmail, password = SqlApiFixture.FixturePassword });
        var genuine = (await login.Content.ReadFromJsonAsync<TokenResponse>())!.Token;

        var tenant = await FixtureTenantIdAsync();

        var parts = genuine.Split('.');
        var payload = Base64UrlDecode(parts[1]);
        Assert.Contains("tenant_id", payload);

        var tampered = string.Join('.',
            parts[0],
            Base64UrlEncode(payload.Replace(
                $"\"tenant_id\":\"{tenant}\"", $"\"tenant_id\":\"{tenant + 998}\"")),
            parts[2]);

        var attacker = _fixture.Factory.CreateClient();
        attacker.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tampered);

        Assert.Equal(HttpStatusCode.Unauthorized, (await attacker.GetAsync("/api/candidates")).StatusCode);
    }

    [Fact]
    public async Task AccessToken_CarriesTheTenantClaimUnderTheTypeThePrincipalActuallyUses()
    {
        // The executed claim-type assertion S5 demands: decode the issued token, read it back
        // through the bearer middleware's principal model, and prove the tenant lands under
        // exactly "tenant_id" - and that no email address or username travels in the token.
        var login = await _fixture.Factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { email = SqlApiFixture.FixtureEmail, password = SqlApiFixture.FixturePassword });
        var token = (await login.Content.ReadFromJsonAsync<TokenResponse>())!.Token;

        var raw = new JwtSecurityTokenHandler().ReadJwtToken(token);
        var expectedTenant = await FixtureTenantIdAsync();
        Assert.Equal(expectedTenant.ToString(), raw.Claims.Single(c => c.Type == "tenant_id").Value);
        Assert.DoesNotContain(raw.Claims, c => c.Type == JwtRegisteredClaimNames.UniqueName);
        Assert.DoesNotContain(raw.Claims, c => c.Type == "role");
        Assert.DoesNotContain(raw.Claims, c => c.Value.Contains('@'));

        // What the principal EXPOSES is what the tenant resolver reads: an authenticated write
        // proves the claim reached the principal under that same literal, unmapped.
        var authenticated = _fixture.Factory.CreateClient();
        authenticated.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var created = await authenticated.PostAsJsonAsync("/api/degrees",
            new { name = $"claim-probe-{Guid.NewGuid():N}" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
    }

    [Fact]
    public async Task TokenSignedWithADifferentKey_IsRejected()
    {
        var forged = CraftToken(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

        var client = _fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", forged);

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/candidates")).StatusCode);
    }

    [Fact]
    public async Task ExpiredAndNotYetValidTokens_AreRejected()
    {
        var expired = CraftToken(_fixture.AuthSigningKeyBytes,
            notBefore: DateTime.UtcNow.AddMinutes(-30),
            expires: DateTime.UtcNow.AddMinutes(-10));
        var future = CraftToken(_fixture.AuthSigningKeyBytes,
            notBefore: DateTime.UtcNow.AddMinutes(10),
            expires: DateTime.UtcNow.AddMinutes(30));

        foreach (var token in new[] { expired, future })
        {
            var client = _fixture.Factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/candidates")).StatusCode);
        }
    }

    [Fact]
    public async Task MalformedTokens_AreRejected()
    {
        foreach (var token in new[] { "not-a-jwt", "a.b", "....", "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0" })
        {
            var client = _fixture.Factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/candidates")).StatusCode);
        }
    }

    [Fact]
    public async Task TokensFromAnotherIssuerOrAudience_AreRejected()
    {
        var otherIssuer = CraftToken(_fixture.AuthSigningKeyBytes, issuer: "someone-else");
        var otherAudience = CraftToken(_fixture.AuthSigningKeyBytes, audience: "someone-else");

        foreach (var token in new[] { otherIssuer, otherAudience })
        {
            var client = _fixture.Factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/candidates")).StatusCode);
        }
    }

    [Fact]
    public async Task TokenWithAnUnsupportedAlgorithm_IsRejected()
    {
        // HS384/HS512 with the correct key and otherwise valid content. The fixture key is 64 bytes
        // so these tokens are constructible; the algorithm allow-list rejects them. The "none"
        // variant is the classic confusion shape: no signature at all.
        var hs384 = CraftToken(_fixture.AuthSigningKeyBytes, algorithm: SecurityAlgorithms.HmacSha384);
        var hs512 = CraftToken(_fixture.AuthSigningKeyBytes, algorithm: SecurityAlgorithms.HmacSha512Signature);
        var unsigned = UnsignedToken();

        foreach (var token in new[] { hs384, hs512, unsigned })
        {
            var client = _fixture.Factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/candidates")).StatusCode);
        }
    }

    [Fact]
    public async Task EveryProtectedEndpoint_RejectsAnonymousRequests()
    {
        var client = _fixture.Factory.CreateClient();

        var requests = new[]
        {
            client.GetAsync("/api/candidates"),
            client.GetAsync("/api/candidates/1"),
            client.GetAsync("/api/candidates/1/cv"),
            client.PostAsync("/api/candidates", null),
            client.PutAsync("/api/candidates/1", null),
            client.DeleteAsync("/api/candidates/1"),
            client.DeleteAsync("/api/candidates/1/cv"),
            client.GetAsync("/api/degrees"),
            client.PostAsync("/api/degrees", null)
        };

        foreach (var response in await Task.WhenAll(requests))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }

    [Fact]
    public async Task Login_MissingOrEmptyCredentials_AreRejectedAsBadRequest()
    {
        var client = _fixture.Factory.CreateClient();

        var noPassword = await client.PostAsJsonAsync("/api/auth/login", new { email = "known@example.test" });
        var noEmail = await client.PostAsJsonAsync("/api/auth/login", new { password = "some-password-123" });
        var empty = await client.PostAsJsonAsync("/api/auth/login", new { });

        // Malformed requests are binding failures: 400, not 401, so no authentication
        // information is implied by the distinction.
        Assert.Equal(HttpStatusCode.BadRequest, noPassword.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, noEmail.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
    }

    [Fact]
    public async Task Login_ValidCredentials_ReturnsTokenThatUnlocksProtectedEndpoints()
    {
        var anonymous = _fixture.Factory.CreateClient();
        var denied = await anonymous.GetAsync("/api/candidates");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        var authenticated = await _fixture.CreateAuthenticatedClientAsync();
        var allowed = await authenticated.GetAsync("/api/candidates");

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [Fact]
    public async Task Authentication_SetExactlyTheRefreshCookieAndNothingElse()
    {
        // The old pin read "no authentication cookies anywhere"; the cookie package replaced it
        // deliberately: one HttpOnly refresh cookie is now the transport, and this fact holds
        // the boundary - the body carries no credential, and no OTHER cookie is ever set.
        var login = await _fixture.Factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { email = SqlApiFixture.FixtureEmail, password = SqlApiFixture.FixturePassword });

        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var cookies = login.Headers.GetValues("Set-Cookie").ToList();
        var raw = Assert.Single(cookies);
        Assert.StartsWith($"{AuthCookieTestKit.CookieName}=", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("refreshToken", await login.Content.ReadAsStringAsync(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DeactivatedAccount_CannotLogIn()
    {
        // The retained repository operation is called directly: deactivation has no
        // endpoint yet and the lifecycle package will provide one.
        var email = $"shortlived-{Guid.NewGuid():N}@example.test";
        var userId = await _fixture.SeedAccountAsync(email, "short-lived-password");

        await DeactivateAsync(userId);

        var login = await _fixture.Factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { email, password = "short-lived-password" });

        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
    }

    [Fact]
    public async Task DeactivatedAccount_ItsIssuedTokenIsRefusedFromTheNextRequest()
    {
        // S2b changed this guarantee deliberately: bearer validation checks the account's
        // existence and activation next to the signature, so a token issued before deactivation
        // is refused with the same bare 401 a forged token gets. Logout remains the case where
        // a valid account's own token still lives to its expiry (RefreshTokenTests pins that).
        var email = $"tokencarrier-{Guid.NewGuid():N}@example.test";
        var userId = await _fixture.SeedAccountAsync(email, "carrier-password-1");

        var login = await _fixture.Factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { email, password = "carrier-password-1" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var token = (await login.Content.ReadFromJsonAsync<TokenResponse>())!.Token;

        await DeactivateAsync(userId);

        var bearer = _fixture.Factory.CreateClient();
        bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var read = await bearer.GetAsync("/api/candidates");
        Assert.Equal(HttpStatusCode.Unauthorized, read.StatusCode);
        Assert.Empty(await read.Content.ReadAsStringAsync());

        // Reactivating with the password admits the old token again: what the check reads is
        // the account's state, not the token's age.
        var reopen = await _fixture.Factory.CreateClient().PostAsJsonAsync("/api/auth/reactivate",
            new { email, password = "carrier-password-1" });
        Assert.Equal(HttpStatusCode.NoContent, reopen.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await bearer.GetAsync("/api/candidates")).StatusCode);
    }

    [Fact]
    public async Task Login_UnverifiedAccount_AnswersTheSameBareFourOhOne()
    {
        var email = $"unverified-{Guid.NewGuid():N}@example.test";
        await _fixture.SeedAccountAsync(email, "unverified-password", verified: false);

        var response = await _fixture.Factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { email, password = "unverified-password" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private async Task DeactivateAsync(int userId)
    {
        using var scope = _fixture.Factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<IUserRepository>();
        Assert.True(await users.DeactivateWithRevocationAsync(userId, DateTime.UtcNow));
    }

    /// A token with alg none and an empty signature: the classic algorithm-confusion shape.
    /// The fixture account's tenant id, read from its row rather than assumed: the fixture
    /// seeds the tenant with an identity column, so the number belongs to the database.
    private async Task<int> FixtureTenantIdAsync()
    {
        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT TenantId FROM Users WHERE Id = {_fixture.FixtureUserId}";
        return Convert.ToInt32(await command.ExecuteScalarAsync()
            ?? throw new InvalidOperationException("The fixture account is missing its tenant row."));
    }

    private static string UnsignedToken()
    {
        var handler = new JwtSecurityTokenHandler();
        var token = new JwtSecurityToken("{\"alg\":\"none\"}", "{\"sub\":\"1\"}");
        return handler.WriteToken(token);
    }

    /// Builds a complete, correctly formed token: the caller decides whether it is valid for this
    /// API by choosing the key, issuer, audience and validity window.
    private static string CraftToken(
        byte[] signingKey,
        string issuer = "cv-management-api",
        string audience = "cv-management-client",
        DateTime? notBefore = null,
        DateTime? expires = null,
        string algorithm = SecurityAlgorithms.HmacSha256)
    {
        var now = DateTime.UtcNow;

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, "1"),
            new("tenant_id", "1")
        };

        var token = new JwtSecurityToken(
            issuer: issuer,
            audience: audience,
            claims: claims,
            notBefore: notBefore ?? now.AddMinutes(-5),
            expires: expires ?? now.AddMinutes(55),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(signingKey), algorithm));

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static string Base64UrlDecode(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(
            padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=')));
    }

    private static string Base64UrlEncode(string value)
    {
        return Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(value))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string StripTraceId(string body)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(body);

            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                return body;
            }

            return string.Join(",",
                document.RootElement.EnumerateObject()
                    .Where(p => p.Name != "traceId")
                    .Select(p => $"{p.Name}={p.Value}"));
        }
        catch (System.Text.Json.JsonException)
        {
            return body;
        }
    }
}
