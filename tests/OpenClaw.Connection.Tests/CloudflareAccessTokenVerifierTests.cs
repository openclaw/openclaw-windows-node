using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace OpenClaw.Connection.Tests;

public sealed class CloudflareAccessTokenVerifierTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly Uri Origin = new("https://gateway.example/");
    private readonly RSA _key = RSA.Create(2048);

    [Fact]
    public void SignedDiscoveryAndAppTokenBindSessionToOriginApplicationAndUser()
    {
        var application = Discover();
        var token = Sign(AppClaims());
        var (session, subject) = CloudflareAccessTokenVerifier.VerifySession(application, token, Now);
        Assert.Equal("user-123", subject);
        Assert.Equal(token, session.GetRequestToken("wss://gateway.example", Now));
        Assert.Equal(Now.AddHours(1), session.ExpiresAt);
        var changed = AppClaims();
        changed["sub"] = "different-user";
        var (other, _) = CloudflareAccessTokenVerifier.VerifySession(application, Sign(changed), Now);
        Assert.NotEqual(session.PrincipalBinding, other.PrincipalBinding);
        Assert.DoesNotContain("user-123", session.PrincipalBinding);
    }

    [Theory]
    [InlineData("iss", "https://other.cloudflareaccess.com")]
    [InlineData("aud", "other-app")]
    [InlineData("type", "org")]
    [InlineData("sub", "")]
    [InlineData("exp", 1796040000L)]
    [InlineData("nbf", 1796047200L)]
    public void RejectsSignedButInapplicableOrExpiredAppTokens(string field, object value)
    {
        var claims = AppClaims();
        claims[field] = value;
        Assert.Throws<InvalidDataException>(() =>
            CloudflareAccessTokenVerifier.VerifySession(Discover(), Sign(claims), Now));
    }

    [Fact]
    public void RejectsTokenSignedByAnotherKeyEvenWhenClaimsMatch()
    {
        using var attacker = RSA.Create(2048);
        var token = Sign(AppClaims(), attacker);
        Assert.Throws<InvalidDataException>(() =>
            CloudflareAccessTokenVerifier.VerifySession(Discover(), token, Now));
    }

    [Theory]
    [InlineData("type", "app")]
    [InlineData("hostname", "other.example")]
    [InlineData("auth_domain", "team.cloudflareaccess.com.attacker.example")]
    [InlineData("auth_domain", "team.cloudflareaccess.com/path")]
    [InlineData("iat", 1L)]
    public void RejectsMetadataForAnotherHostOrUntrustedDomain(string field, object value)
    {
        var claims = MetadataClaims();
        claims[field] = value;
        Assert.Throws<InvalidDataException>(() =>
            CloudflareAccessTokenVerifier.VerifyApplication(Origin, Sign(claims), Keys(), Now));
    }

    [Fact]
    public async Task DiscoveryFetchesOnlyValidatedCloudflareKeyAuthority()
    {
        var metadata = MetadataClaims();
        metadata["auth_domain"] = "attacker.example";
        var requests = new List<Uri>();
        using var client = new HttpClient(new DiscoveryHandler(request =>
        {
            requests.Add(request.RequestUri!);
            Assert.Equal(HttpMethod.Head, request.Method);
            Assert.Equal("true", Assert.Single(request.Headers.GetValues("Cf-Access-Metadata-Request")));
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden);
            response.Headers.Add("Cf-Access-Metadata", Sign(metadata));
            return response;
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            CloudflareAccessTokenVerifier.DiscoverAsync(client, Origin, CancellationToken.None));
        Assert.Equal(Origin, Assert.Single(requests));
    }

    private CloudflareAccessApplication Discover() =>
        CloudflareAccessTokenVerifier.VerifyApplication(Origin, Sign(MetadataClaims()), Keys(), Now);

    private static Dictionary<string, object> MetadataClaims() => new()
    {
        ["auth_domain"] = "team.cloudflareaccess.com",
        ["aud"] = "app-audience",
        ["type"] = "match",
        ["hostname"] = "gateway.example",
        ["iat"] = Now.ToUnixTimeSeconds(),
    };

    private static Dictionary<string, object> AppClaims() => new()
    {
        ["iss"] = "https://team.cloudflareaccess.com",
        ["aud"] = new[] { "other-audience", "app-audience" },
        ["type"] = "app",
        ["sub"] = "user-123",
        ["iat"] = Now.AddMinutes(-1).ToUnixTimeSeconds(),
        ["exp"] = Now.AddHours(1).ToUnixTimeSeconds(),
    };

    private string Keys()
    {
        var key = _key.ExportParameters(false);
        return JsonSerializer.Serialize(new
        {
            keys = new[] { new { kid = "key-1", kty = "RSA", alg = "RS256", use = "sig",
                n = Base64Url(key.Modulus!), e = Base64Url(key.Exponent!) } },
        });
    }

    private string Sign(Dictionary<string, object> claims, RSA? signer = null)
    {
        var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { kid = "key-1", alg = "RS256" }));
        var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(claims));
        var content = header + "." + payload;
        return content + "." + Base64Url((signer ?? _key).SignData(
            Encoding.ASCII.GetBytes(content), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    private static string Base64Url(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public void Dispose() => _key.Dispose();

    private sealed class DiscoveryHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
