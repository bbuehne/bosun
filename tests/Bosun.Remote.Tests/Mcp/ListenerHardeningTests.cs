using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bosun.Remote.Mcp;
using Bosun.Remote.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.AspNetCore;

namespace Bosun.Remote.Tests.Mcp;

/// <summary>
/// bs-4xw.24: the signing-key fetch does not belong to one request, and every refusal says which check
/// failed without logging more than once a minute per reason. No socket, no network, no real clock.
/// </summary>
public sealed class AccessKeyFetchLifetimeTests : IDisposable
{
    private static readonly Uri CertsUri = new("https://example.cloudflareaccess.com/cdn-cgi/access/certs");

    private readonly FakeTimeProvider _time = new(AccessTestKit.Now);
    private readonly RSA _rsa = RSA.Create(2048);
    private readonly RSA _next = RSA.Create(2048);

    public void Dispose()
    {
        _rsa.Dispose();
        _next.Dispose();
    }

    /// <summary>An endpoint that answers when the test says so, and notices when the caller's token is cancelled.</summary>
    private sealed class GatedHandler : HttpMessageHandler
    {
        private readonly object _lock = new();
        private TaskCompletionSource _release = NewGate();
        private int _requests;

        public Func<HttpResponseMessage> Respond { get; set; } = () => new HttpResponseMessage(HttpStatusCode.InternalServerError);

        public int Requests
        {
            get
            {
                lock (_lock)
                {
                    return _requests;
                }
            }
        }

        /// <summary>Lets the pending request (and any later one) through.</summary>
        public void Release() => _release.TrySetResult();

        /// <summary>Makes the next request wait again.</summary>
        public void Hold() => _release = NewGate();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                _requests++;
            }

            await _release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return Respond();
        }

        private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private string Jwks(params (string Kid, RSA Key)[] keys) => JsonSerializer.Serialize(new
    {
        keys = keys.Select(k =>
        {
            var p = k.Key.ExportParameters(false);
            return new { kid = k.Kid, kty = "RSA", alg = "RS256", use = "sig", e = Base64UrlEncoder.Encode(p.Exponent!), n = Base64UrlEncoder.Encode(p.Modulus!) };
        }),
    });

    private static HttpResponseMessage Json(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private (CloudflareAccessKeySource Source, GatedHandler Handler) Create(bool gated = true)
    {
        var handler = new GatedHandler();
        if (!gated)
        {
            handler.Release();
        }

        var source = new CloudflareAccessKeySource(CertsUri, new HttpClient(handler), _time, AccessTestKit.NullLogger());
        return (source, handler);
    }

    [Fact]
    public async Task A_caller_that_gives_up_does_not_cancel_the_fetch_and_the_next_caller_shares_it()
    {
        var (source, handler) = Create();
        handler.Respond = () => Json(Jwks(("kid-1", _rsa)));
        using var disconnect = new CancellationTokenSource();

        var first = source.FindKeyAsync("kid-1", disconnect.Token);
        disconnect.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        var second = source.FindKeyAsync("kid-1", CancellationToken.None);
        handler.Release();

        Assert.NotNull(await second);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task A_caller_that_gives_up_does_not_burn_the_refresh_allowance_for_a_rotated_key()
    {
        var (source, handler) = Create(gated: false);
        handler.Respond = () => Json(Jwks(("kid-1", _rsa)));
        await source.FindKeyAsync("kid-1", CancellationToken.None);
        Assert.Equal(1, handler.Requests);

        // The cache is fresh and Access has rotated in kid-2. The request that notices disconnects mid-fetch.
        handler.Respond = () => Json(Jwks(("kid-1", _rsa), ("kid-2", _next)));
        handler.Hold();
        _time.Advance(CloudflareAccessKeySource.MinRefreshInterval + TimeSpan.FromSeconds(1));
        using var disconnect = new CancellationTokenSource();
        var first = source.FindKeyAsync("kid-2", disconnect.Token);
        disconnect.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        handler.Release();

        // Within the same minute: the key the abandoned fetch brought in is found, with no second fetch.
        var found = await source.FindKeyAsync("kid-2", CancellationToken.None);

        Assert.NotNull(found);
        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task Concurrent_callers_share_one_fetch()
    {
        var (source, handler) = Create();
        handler.Respond = () => Json(Jwks(("kid-1", _rsa)));

        var callers = Enumerable.Range(0, 8).Select(_ => source.FindKeyAsync("kid-1", CancellationToken.None)).ToArray();
        handler.Release();
        var keys = await Task.WhenAll(callers);

        Assert.All(keys, Assert.NotNull);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task Concurrent_callers_with_unknown_key_ids_share_one_fetch_and_are_then_rate_limited()
    {
        var (source, handler) = Create(gated: false);
        handler.Respond = () => Json(Jwks(("kid-1", _rsa)));
        await source.FindKeyAsync("kid-1", CancellationToken.None);
        _time.Advance(CloudflareAccessKeySource.MinRefreshInterval + TimeSpan.FromSeconds(1));
        handler.Hold();

        var callers = Enumerable.Range(0, 20).Select(i => source.FindKeyAsync("forged-" + i, CancellationToken.None)).ToArray();
        handler.Release();
        Assert.All(await Task.WhenAll(callers), Assert.Null);
        Assert.Null(await source.FindKeyAsync("forged-again", CancellationToken.None));

        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task A_failed_fetch_refuses_every_waiting_caller_and_is_not_retried_inside_the_limit()
    {
        var (source, handler) = Create();
        handler.Respond = () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

        var callers = Enumerable.Range(0, 5).Select(_ => source.FindKeyAsync("kid-1", CancellationToken.None)).ToArray();
        handler.Release();
        foreach (var caller in callers)
        {
            await Assert.ThrowsAsync<AccessKeyFetchException>(() => caller);
        }

        await Assert.ThrowsAsync<AccessKeyFetchException>(() => source.FindKeyAsync("kid-1", CancellationToken.None));
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task Disposing_the_source_ends_a_fetch_in_flight_and_later_lookups_throw()
    {
        var (source, handler) = Create();
        handler.Respond = () => Json(Jwks(("kid-1", _rsa)));
        var waiting = source.FindKeyAsync("kid-1", CancellationToken.None);

        source.Dispose();

        await Assert.ThrowsAsync<AccessKeyFetchException>(() => waiting);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => source.FindKeyAsync("kid-1", CancellationToken.None));
    }
}

public sealed class RefusalLoggingTests : IDisposable
{
    private readonly AccessTestKit _kit = new();
    private readonly CapturingLoggerFactory _loggers = new();

    public void Dispose() => _kit.Dispose();

    private RequestGate Gate(IAccessTokenVerifier? verifier = null)
        => new(
            _ => Task.CompletedTask,
            AccessTestKit.Options(),
            verifier ?? _kit.Verifier(),
            _loggers.CreateLogger("gate"),
            _kit.Time);

    private async Task<int> SendAsync(RequestGate gate, string? token, string host = AccessTestKit.TunnelHost)
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        context.Request.Headers.Host = host;
        if (token is not null)
        {
            context.Request.Headers[RequestGate.TokenHeader] = token;
        }

        await gate.InvokeAsync(context);
        return context.Response.StatusCode;
    }

    private string[] Warnings() => _loggers.Messages.Where(m => m.StartsWith("Warning:", StringComparison.Ordinal)).ToArray();

    [Fact]
    public async Task A_flood_of_the_same_refusal_is_one_line_then_one_line_with_the_count_each_interval()
    {
        var gate = Gate();

        for (var i = 0; i < 50; i++)
        {
            Assert.Equal(403, await SendAsync(gate, token: null));
        }

        Assert.Single(Warnings());

        _kit.Time.Advance(RequestGate.LogInterval + TimeSpan.FromSeconds(1));
        await SendAsync(gate, token: null);

        var lines = Warnings();
        Assert.Equal(2, lines.Length);
        Assert.Contains("49 more", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_different_reason_is_not_hidden_by_a_throttled_one()
    {
        var gate = Gate();
        for (var i = 0; i < 5; i++)
        {
            await SendAsync(gate, token: null);
        }

        await SendAsync(gate, token: null, host: "evil.example.com");

        Assert.Equal(2, Warnings().Length);
    }

    [Theory]
    [InlineData("iss", "https://other.cloudflareaccess.com", "WrongIssuer")]
    [InlineData("aud", "another-application", "WrongAudience")]
    public async Task A_refused_token_names_the_failed_check_and_logs_nothing_from_the_token(string claim, string value, string category)
    {
        var claims = AccessTestKit.PersonClaims("someone@example.com");
        claims[claim] = claim == "aud" ? new System.Text.Json.Nodes.JsonArray(value) : value;
        var token = _kit.SignRs256(claims);

        await SendAsync(Gate(), token);

        var line = Assert.Single(Warnings());
        Assert.Contains(category, line, StringComparison.Ordinal);
        AssertLeaksNothing(line, token, value);
    }

    [Fact]
    public async Task A_token_that_is_expired_or_badly_signed_names_that_check()
    {
        var expired = AccessTestKit.PersonClaims();
        expired["exp"] = AccessTestKit.Now.AddMinutes(-5).ToUnixTimeSeconds();
        var forged = _kit.SignRs256(AccessTestKit.PersonClaims(), with: _kit.AttackerKey);
        var gate = Gate();

        await SendAsync(gate, _kit.SignRs256(expired));
        await SendAsync(gate, forged);

        var lines = Warnings();
        Assert.Contains(lines, l => l.Contains("Expired", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("InvalidSignature", StringComparison.Ordinal));
        Assert.All(lines, l => AssertLeaksNothing(l, forged, AccessTestKit.Email, AccessTestKit.Audience));
    }

    [Fact]
    public async Task When_the_signing_keys_cannot_be_obtained_the_request_is_refused_and_logged_once_by_name()
    {
        _kit.Keys.Throw = true;
        var gate = Gate();
        var token = _kit.SignRs256(AccessTestKit.PersonClaims());

        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(403, await SendAsync(gate, token));
        }

        var line = Assert.Single(Warnings());
        Assert.Contains("KeysUnavailable", line, StringComparison.Ordinal);
        Assert.DoesNotContain(_loggers.Messages, m => m.StartsWith("Error:", StringComparison.Ordinal));
    }

    private static void AssertLeaksNothing(string line, string token, params string[] secrets)
    {
        Assert.DoesNotContain(token, line, StringComparison.Ordinal);
        Assert.DoesNotContain(token.Split('.')[1], line, StringComparison.Ordinal);
        foreach (var secret in secrets)
        {
            Assert.DoesNotContain(secret, line, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("someone@example.com", line, StringComparison.Ordinal);
    }
}

public sealed class HostSettingsTests : IDisposable
{
    private readonly AccessTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    private WebApplication Build() => RemoteMcpServer.Build(
        AccessTestKit.Options(),
        new ToolRegistry([]),
        _kit.Verifier(),
        Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
        builder => builder.WebHost.UseTestServer());

    [Fact]
    public void The_environment_is_Production_whatever_the_machine_says()
    {
        var before = (Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"), Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT"));
        try
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Development");
            Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", "Development");

            using var disposable = (IDisposable)Build();
            var app = (WebApplication)disposable;

            Assert.Equal(Environments.Production, app.Environment.EnvironmentName);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", before.Item1);
            Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", before.Item2);
        }
    }

    [Fact]
    public void The_MCP_transport_is_stateless_by_explicit_setting()
    {
        using var disposable = (IDisposable)Build();
        var app = (WebApplication)disposable;

        var transport = app.Services.GetRequiredService<IOptions<HttpServerTransportOptions>>().Value;

        Assert.Equal(HttpServerSessionMode.Stateless, transport.SessionMode);
    }
}

public sealed class TeamDomainCaseTests : IDisposable
{
    private readonly AccessTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    [Theory]
    [InlineData("Example.cloudflareaccess.com")]
    [InlineData("EXAMPLE.CLOUDFLAREACCESS.COM")]
    public void An_upper_case_team_domain_still_validates_and_names_the_lower_case_issuer_and_keys_address(string domain)
    {
        var options = AccessTestKit.Options() with { AccessTeamDomain = domain };

        Assert.Empty(options.Validate());
        Assert.Equal("https://example.cloudflareaccess.com", options.Issuer);
        Assert.Equal(new Uri("https://example.cloudflareaccess.com/cdn-cgi/access/certs"), options.CertsUri);
    }

    [Fact]
    public async Task A_token_Access_issued_is_accepted_when_the_team_domain_was_written_with_capitals()
    {
        var options = AccessTestKit.Options() with { AccessTeamDomain = "Example.CloudflareAccess.com" };
        var token = _kit.SignRs256(AccessTestKit.PersonClaims());

        var result = await _kit.Verifier(options).VerifyAsync(token, CancellationToken.None);

        Assert.True(result.IsValid, result.Rejection.ToString());
    }
}
