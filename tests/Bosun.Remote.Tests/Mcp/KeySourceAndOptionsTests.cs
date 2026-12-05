using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bosun.Remote.Mcp;
using Microsoft.IdentityModel.Tokens;

namespace Bosun.Remote.Tests.Mcp;

public sealed class RemoteMcpServerOptionsTests
{
    [Fact]
    public void Good_options_have_no_problems()
        => Assert.Empty(AccessTestKit.Options().Validate());

    [Fact]
    public void Issuer_and_keys_address_come_from_the_team_domain()
    {
        var options = AccessTestKit.Options();
        Assert.Equal("https://example.cloudflareaccess.com", options.Issuer);
        Assert.Equal(new Uri("https://example.cloudflareaccess.com/cdn-cgi/access/certs"), options.CertsUri);
    }

    [Fact]
    public void No_identity_is_a_problem()
        => Assert.Contains(AccessTestKit.Options(email: null, serviceClientId: null).Validate(), p => p.Contains("No allowed identity"));

    [Fact]
    public void A_blank_identity_is_a_problem_not_a_wildcard()
    {
        Assert.NotEmpty(AccessTestKit.Options(email: "  ", serviceClientId: null).Validate());
        Assert.NotEmpty(AccessTestKit.Options(email: null, serviceClientId: "").Validate());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(65536)]
    public void A_bad_port_is_a_problem(int port)
        => Assert.Contains(AccessTestKit.Options(port: port).Validate(), p => p.Contains("Port"));

    [Theory]
    [InlineData("")]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("[::1]")]
    [InlineData("bosun.example.com:443")]
    [InlineData("https://bosun.example.com")]
    [InlineData("bosun.example.com/path")]
    [InlineData("nodots")]
    [InlineData(".example.com")]
    [InlineData("bosun..example.com")]
    [InlineData("-bosun.example.com")]
    public void A_tunnel_hostname_that_is_not_a_bare_public_dns_name_is_a_problem(string host)
        => Assert.Contains((AccessTestKit.Options() with { TunnelHostname = host }).Validate(), p => p.StartsWith("TunnelHostname"));

    [Theory]
    [InlineData("")]
    [InlineData("https://example.cloudflareaccess.com")]
    [InlineData("example.cloudflareaccess.com/cdn-cgi")]
    public void A_bad_team_domain_is_a_problem(string domain)
        => Assert.Contains((AccessTestKit.Options() with { AccessTeamDomain = domain }).Validate(), p => p.StartsWith("AccessTeamDomain"));

    [Fact]
    public void A_missing_audience_is_a_problem()
        => Assert.Contains((AccessTestKit.Options() with { AccessAudience = "" }).Validate(), p => p.StartsWith("AccessAudience"));
}

public sealed class CloudflareAccessKeySourceTests : IDisposable
{
    private static readonly Uri CertsUri = new("https://example.cloudflareaccess.com/cdn-cgi/access/certs");

    private readonly FakeTimeProvider _time = new(AccessTestKit.Now);
    private readonly RSA _rsa = RSA.Create(2048);

    public void Dispose() => _rsa.Dispose();

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);

        public List<Uri?> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri);
            return Task.FromResult(Respond(request));
        }
    }

    private string Jwks(params (string Kid, RSA Key)[] keys)
    {
        var entries = keys.Select(k =>
        {
            var p = k.Key.ExportParameters(false);
            return new
            {
                kid = k.Kid,
                kty = "RSA",
                alg = "RS256",
                use = "sig",
                e = Base64UrlEncoder.Encode(p.Exponent!),
                n = Base64UrlEncoder.Encode(p.Modulus!),
            };
        });
        return JsonSerializer.Serialize(new { keys = entries, public_cert = new { kid = "x", cert = "-----BEGIN CERTIFICATE-----" } });
    }

    private static HttpResponseMessage Json(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private (CloudflareAccessKeySource Source, ScriptedHandler Handler) Create()
    {
        var handler = new ScriptedHandler();
        var source = new CloudflareAccessKeySource(CertsUri, new HttpClient(handler), _time, AccessTestKit.NullLogger());
        return (source, handler);
    }

    [Fact]
    public async Task It_fetches_the_teams_certs_url_and_returns_the_key()
    {
        var (source, handler) = Create();
        handler.Respond = _ => Json(Jwks(("kid-1", _rsa)));

        var key = await source.FindKeyAsync("kid-1", CancellationToken.None);

        Assert.NotNull(key);
        Assert.Equal("kid-1", key.KeyId);
        Assert.Equal(CertsUri, Assert.Single(handler.Requests));
    }

    [Fact]
    public async Task A_known_key_is_served_from_the_cache()
    {
        var (source, handler) = Create();
        handler.Respond = _ => Json(Jwks(("kid-1", _rsa)));

        await source.FindKeyAsync("kid-1", CancellationToken.None);
        await source.FindKeyAsync("kid-1", CancellationToken.None);

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task An_unknown_kid_causes_one_refresh_and_then_is_rate_limited()
    {
        var (source, handler) = Create();
        handler.Respond = _ => Json(Jwks(("kid-1", _rsa)));
        await source.FindKeyAsync("kid-1", CancellationToken.None);

        _time.Advance(CloudflareAccessKeySource.MinRefreshInterval + TimeSpan.FromSeconds(1));
        Assert.Null(await source.FindKeyAsync("rotated", CancellationToken.None));
        Assert.Equal(2, handler.Requests.Count);

        // A flood of tokens naming unknown keys does not become a flood of fetches.
        for (var i = 0; i < 20; i++)
        {
            Assert.Null(await source.FindKeyAsync("rotated-" + i, CancellationToken.None));
        }

        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task A_rotated_in_key_is_found_after_a_refresh()
    {
        var (source, handler) = Create();
        handler.Respond = _ => Json(Jwks(("kid-1", _rsa)));
        await source.FindKeyAsync("kid-1", CancellationToken.None);

        using var next = RSA.Create(2048);
        handler.Respond = _ => Json(Jwks(("kid-1", _rsa), ("kid-2", next)));
        _time.Advance(CloudflareAccessKeySource.MinRefreshInterval + TimeSpan.FromSeconds(1));

        Assert.NotNull(await source.FindKeyAsync("kid-2", CancellationToken.None));
    }

    [Fact]
    public async Task The_cache_expires_and_a_removed_key_stops_being_trusted()
    {
        var (source, handler) = Create();
        handler.Respond = _ => Json(Jwks(("kid-1", _rsa)));
        await source.FindKeyAsync("kid-1", CancellationToken.None);

        using var next = RSA.Create(2048);
        handler.Respond = _ => Json(Jwks(("kid-2", next)));
        _time.Advance(CloudflareAccessKeySource.CacheLifetime + TimeSpan.FromSeconds(1));

        Assert.Null(await source.FindKeyAsync("kid-1", CancellationToken.None));
        Assert.NotNull(await source.FindKeyAsync("kid-2", CancellationToken.None));
    }

    [Fact]
    public async Task A_failed_fetch_throws_so_the_caller_fails_closed()
    {
        var (source, handler) = Create();
        handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

        await Assert.ThrowsAsync<AccessKeyFetchException>(() => source.FindKeyAsync("kid-1", CancellationToken.None));
    }

    [Fact]
    public async Task A_failed_fetch_is_not_retried_inside_the_rate_limit_and_still_throws()
    {
        var (source, handler) = Create();
        handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

        await Assert.ThrowsAsync<AccessKeyFetchException>(() => source.FindKeyAsync("kid-1", CancellationToken.None));
        await Assert.ThrowsAsync<AccessKeyFetchException>(() => source.FindKeyAsync("kid-1", CancellationToken.None));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task A_stale_cache_with_an_unreachable_endpoint_throws_instead_of_trusting_old_keys()
    {
        var (source, handler) = Create();
        handler.Respond = _ => Json(Jwks(("kid-1", _rsa)));
        await source.FindKeyAsync("kid-1", CancellationToken.None);

        handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.BadGateway);
        _time.Advance(CloudflareAccessKeySource.CacheLifetime + TimeSpan.FromSeconds(1));

        await Assert.ThrowsAsync<AccessKeyFetchException>(() => source.FindKeyAsync("kid-1", CancellationToken.None));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"keys":[]}""")]
    [InlineData("""{"keys":[{"kty":"oct","kid":"k","k":"AAAA"}]}""")]
    public async Task An_unusable_key_document_throws(string body)
    {
        var (source, handler) = Create();
        handler.Respond = _ => Json(body);

        await Assert.ThrowsAsync<AccessKeyFetchException>(() => source.FindKeyAsync("k", CancellationToken.None));
    }

    [Fact]
    public async Task An_rsa_key_under_2048_bits_is_ignored()
    {
        var (source, handler) = Create();
        using var small = RSA.Create(1024);
        handler.Respond = _ => Json(Jwks(("small", small), ("kid-1", _rsa)));

        Assert.Null(await source.FindKeyAsync("small", CancellationToken.None));
        Assert.NotNull(await source.FindKeyAsync("kid-1", CancellationToken.None));
    }

    [Fact]
    public async Task An_oversized_answer_is_refused()
    {
        var (source, handler) = Create();
        handler.Respond = _ => Json(new string(' ', 300 * 1024) + Jwks(("kid-1", _rsa)));

        await Assert.ThrowsAsync<AccessKeyFetchException>(() => source.FindKeyAsync("kid-1", CancellationToken.None));
    }

    [Fact]
    public void A_plain_http_key_address_is_refused()
        => Assert.Throws<ArgumentException>(() =>
            new CloudflareAccessKeySource(new Uri("http://example.cloudflareaccess.com/cdn-cgi/access/certs"), new HttpClient(), _time, AccessTestKit.NullLogger()));
}
