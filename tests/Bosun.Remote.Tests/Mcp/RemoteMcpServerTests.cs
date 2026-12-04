using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bosun.Remote.Mcp;
using Bosun.Remote.Tools;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Bosun.Remote.Tests.Mcp;

/// <summary>
/// The whole pipeline (gate, SDK endpoint, tool adapter) on TestServer with the SDK's own client.
/// No sockets, no network, no tunnel.
/// </summary>
public sealed class McpEndToEndTests : IAsyncLifetime
{
    private readonly AccessTestKit _kit = new();
    private TestMcpHost _host = null!;
    private McpClient _client = null!;

    public async Task InitializeAsync()
    {
        _host = await TestMcpHost.StartAsync(_kit);
        var http = _host.CreateClient(_kit.SignRs256(AccessTestKit.PersonClaims()));
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri($"https://{AccessTestKit.TunnelHost}/mcp") },
            http,
            ownsHttpClient: true);
        _client = await McpClient.CreateAsync(transport);
    }

    public async Task DisposeAsync()
    {
        await _client.DisposeAsync();
        await _host.DisposeAsync();
        _kit.Dispose();
    }

    [Fact]
    public void Initialize_succeeds_and_advertises_tools()
    {
        Assert.Equal("Bosun", _client.ServerInfo?.Name);
        Assert.NotNull(_client.ServerCapabilities.Tools);
    }

    [Fact]
    public async Task Tools_list_returns_the_registered_tools_with_their_schemas()
    {
        var tools = await _client.ListToolsAsync();

        Assert.Equal(["echo", "refuse", "boom"], tools.Select(t => t.Name).ToArray());
        var echo = tools.Single(t => t.Name == "echo");
        Assert.Equal("Fake tool echo", echo.Description);
        var schema = echo.JsonSchema;
        Assert.Equal("object", schema.GetProperty("type").GetString());
        Assert.Equal("string", schema.GetProperty("properties").GetProperty("message").GetProperty("type").GetString());
        Assert.Equal("message", schema.GetProperty("required")[0].GetString());
    }

    [Fact]
    public async Task Tools_call_returns_text_and_structured_content()
    {
        var result = await _client.CallToolAsync("echo", new Dictionary<string, object?> { ["message"] = "hi" });

        Assert.NotEqual(true, result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content));
        Assert.Contains("hi", text.Text);
        Assert.NotNull(result.StructuredContent);
        Assert.Equal(42, result.StructuredContent!.Value.GetProperty("answer").GetInt32());
        // The tool saw the caller's arguments as a JSON object.
        Assert.Contains("\"message\"", Assert.Single(_host.Tools[0].Calls));
    }

    [Fact]
    public async Task A_call_with_no_arguments_reaches_the_tool_as_an_empty_object()
    {
        await _client.CallToolAsync("echo");

        Assert.Equal("{}", Assert.Single(_host.Tools[0].Calls));
    }

    [Fact]
    public async Task An_expected_tool_failure_is_an_error_result_with_its_message()
    {
        var result = await _client.CallToolAsync("refuse");

        Assert.True(result.IsError);
        Assert.Equal("that path is outside the development area", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    [Fact]
    public async Task An_unknown_tool_is_an_error_result()
    {
        var result = await _client.CallToolAsync("does-not-exist");

        Assert.True(result.IsError);
        Assert.Contains("Unknown tool", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    [Fact]
    public async Task A_throwing_tool_becomes_a_generic_error_that_does_not_leak_the_exception()
    {
        var result = await _client.CallToolAsync("boom");

        Assert.True(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Equal(McpToolAdapter.GenericFailureText, text);
        Assert.DoesNotContain("secret internal detail", text);
        Assert.DoesNotContain("InvalidOperationException", text);
    }
}

/// <summary>Raw-HTTP checks of <see cref="RequestGate"/> in front of the real endpoint.</summary>
public sealed class RequestGateTests : IDisposable
{
    private const string InitializeBody =
        """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}""";

    private readonly AccessTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    private static async Task<HttpResponseMessage> PostInitializeAsync(HttpClient client, Action<HttpRequestMessage>? tweak = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(InitializeBody, Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        tweak?.Invoke(request);
        return await client.SendAsync(request);
    }

    private async Task AssertForbidden(string? token, string host = AccessTestKit.TunnelHost, Action<HttpRequestMessage>? tweak = null)
    {
        await using var host_ = await TestMcpHost.StartAsync(_kit);
        using var client = host_.CreateClient(token, host);
        using var response = await PostInitializeAsync(client, tweak);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("Forbidden", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_valid_email_token_with_the_right_host_passes_the_gate()
    {
        await using var host = await TestMcpHost.StartAsync(_kit);
        using var client = host.CreateClient(_kit.SignRs256(AccessTestKit.PersonClaims()));
        using var response = await PostInitializeAsync(client);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task A_valid_service_token_passes_the_gate()
    {
        await using var host = await TestMcpHost.StartAsync(_kit);
        using var client = host.CreateClient(_kit.SignRs256(AccessTestKit.ServiceClaims()));
        using var response = await PostInitializeAsync(client);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public Task A_request_with_an_Origin_header_is_refused_even_with_a_valid_token()
        => AssertForbidden(
            _kit.SignRs256(AccessTestKit.PersonClaims()),
            tweak: r => r.Headers.Add("Origin", "https://claude.ai"));

    [Theory]
    [InlineData("evil.example.com")]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    [InlineData("bosun.example.com:8443")]
    [InlineData("bosun.example.com.evil.example")]
    [InlineData("xbosun.example.com")]
    public Task A_host_other_than_the_tunnel_hostname_is_refused(string host)
        => AssertForbidden(_kit.SignRs256(AccessTestKit.PersonClaims()), host);

    [Fact]
    public async Task The_host_is_compared_ignoring_case()
    {
        await using var host = await TestMcpHost.StartAsync(_kit);
        using var client = host.CreateClient(_kit.SignRs256(AccessTestKit.PersonClaims()), "BOSUN.Example.COM");
        using var response = await PostInitializeAsync(client);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public Task A_request_with_no_token_is_refused()
        => AssertForbidden(token: null);

    // TestServer drops an empty header value and merges repeated ones, so these two go straight at
    // the middleware with a hand-built context.
    private async Task<(bool ReachedNext, int Status)> RunGateAsync(Action<HttpRequest> shape)
    {
        var reached = false;
        var gate = new RequestGate(
            _ => { reached = true; return Task.CompletedTask; },
            AccessTestKit.Options(),
            _kit.Verifier(),
            AccessTestKit.NullLogger());
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        context.Request.Headers.Host = AccessTestKit.TunnelHost;
        context.Request.Headers[RequestGate.TokenHeader] = _kit.SignRs256(AccessTestKit.PersonClaims());
        shape(context.Request);
        await gate.InvokeAsync(context);
        return (reached, context.Response.StatusCode);
    }

    [Fact]
    public async Task The_baseline_context_used_by_the_direct_gate_tests_is_accepted()
    {
        var (reached, status) = await RunGateAsync(_ => { });

        Assert.True(reached);
        Assert.Equal(200, status);
    }

    [Fact]
    public async Task An_empty_Origin_header_is_still_refused()
    {
        var (reached, status) = await RunGateAsync(r => r.Headers.Origin = "");

        Assert.False(reached);
        Assert.Equal(403, status);
    }

    [Fact]
    public async Task A_request_with_two_token_headers_is_refused()
    {
        var good = _kit.SignRs256(AccessTestKit.PersonClaims());

        var (reached, status) = await RunGateAsync(r => r.Headers[RequestGate.TokenHeader] = new StringValues([good, good]));

        Assert.False(reached);
        Assert.Equal(403, status);
    }

    [Fact]
    public async Task A_request_with_two_host_headers_is_refused()
    {
        var (reached, status) = await RunGateAsync(r => r.Headers.Host = new StringValues([AccessTestKit.TunnelHost, AccessTestKit.TunnelHost]));

        Assert.False(reached);
        Assert.Equal(403, status);
    }

    [Fact]
    public async Task Refused_requests_never_reach_a_tool()
    {
        await using var host = await TestMcpHost.StartAsync(_kit);
        using var client = host.CreateClient(token: null);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(
                """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"echo","arguments":{"message":"x"}}}""",
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(host.Tools[0].Calls);
    }

    [Fact]
    public async Task The_gate_covers_every_path_and_method()
    {
        await using var host = await TestMcpHost.StartAsync(_kit);
        using var client = host.CreateClient(token: null);

        foreach (var (method, path) in new[] { ("GET", "/mcp"), ("DELETE", "/mcp"), ("GET", "/"), ("POST", "/sse"), ("GET", "/anything/else") })
        {
            using var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{method} {path} answered {(int)response.StatusCode}");
        }
    }

    [Theory]
    [InlineData("wrong signing key")]
    [InlineData("unknown kid")]
    [InlineData("alg none")]
    [InlineData("HS256 with public key bytes")]
    [InlineData("wrong issuer")]
    [InlineData("wrong audience")]
    [InlineData("expired")]
    [InlineData("nbf in the future")]
    [InlineData("missing exp")]
    [InlineData("wrong email")]
    [InlineData("service token with wrong common_name")]
    [InlineData("garbage")]
    public async Task A_forged_token_is_refused(string forgery)
    {
        await using var host = await TestMcpHost.StartAsync(_kit);
        using var client = host.CreateClient(Forge(forgery));
        using var response = await PostInitializeAsync(client);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private string Forge(string forgery) => forgery switch
    {
        "wrong signing key" => _kit.SignRs256(AccessTestKit.PersonClaims(), with: _kit.AttackerKey),
        "unknown kid" => _kit.SignRs256(AccessTestKit.PersonClaims(), kid: "nope", with: _kit.AttackerKey),
        "alg none" => _kit.Unsigned(AccessTestKit.PersonClaims()),
        "HS256 with public key bytes" => _kit.Hs256WithPublicKey(AccessTestKit.PersonClaims()),
        "wrong issuer" => _kit.SignRs256(With(AccessTestKit.PersonClaims(), "iss", "https://evil.cloudflareaccess.com")),
        "wrong audience" => _kit.SignRs256(With(AccessTestKit.PersonClaims(), "aud", new JsonArray("other"))),
        "expired" => _kit.SignRs256(With(AccessTestKit.PersonClaims(), "exp", AccessTestKit.Now.AddHours(-1).ToUnixTimeSeconds())),
        "nbf in the future" => _kit.SignRs256(With(AccessTestKit.PersonClaims(), "nbf", AccessTestKit.Now.AddHours(1).ToUnixTimeSeconds())),
        "missing exp" => _kit.SignRs256(Without(AccessTestKit.PersonClaims(), "exp")),
        "wrong email" => _kit.SignRs256(AccessTestKit.PersonClaims("intruder@example.com")),
        "service token with wrong common_name" => _kit.SignRs256(AccessTestKit.ServiceClaims("deadbeef.access")),
        "garbage" => "not.a.jwt",
        _ => throw new ArgumentOutOfRangeException(nameof(forgery)),
    };

    private static JsonObject With(JsonObject o, string name, JsonNode? value)
    {
        o[name] = value;
        return o;
    }

    private static JsonObject Without(JsonObject o, string name)
    {
        o.Remove(name);
        return o;
    }

    [Fact]
    public async Task An_email_token_is_refused_when_only_a_service_token_is_configured_and_vice_versa()
    {
        await using (var host = await TestMcpHost.StartAsync(_kit, options: AccessTestKit.Options(email: null), verifier: _kit.Verifier(AccessTestKit.Options(email: null))))
        {
            using var client = host.CreateClient(_kit.SignRs256(AccessTestKit.PersonClaims()));
            using var response = await PostInitializeAsync(client);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }

        await using (var host = await TestMcpHost.StartAsync(_kit, options: AccessTestKit.Options(serviceClientId: null), verifier: _kit.Verifier(AccessTestKit.Options(serviceClientId: null))))
        {
            using var client = host.CreateClient(_kit.SignRs256(AccessTestKit.ServiceClaims()));
            using var response = await PostInitializeAsync(client);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
    }

    [Fact]
    public async Task When_the_signing_keys_cannot_be_fetched_a_valid_looking_token_is_refused()
    {
        var token = _kit.SignRs256(AccessTestKit.PersonClaims());
        _kit.Keys.Throw = true;

        await using var host = await TestMcpHost.StartAsync(_kit);
        using var client = host.CreateClient(token);
        using var response = await PostInitializeAsync(client);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Refusals_are_logged_without_the_token_and_the_response_says_nothing_about_why()
    {
        var logs = new CapturingLoggerFactory();
        var token = _kit.SignRs256(AccessTestKit.PersonClaims("intruder@example.com"));

        await using var host = await TestMcpHost.StartAsync(_kit, loggers: logs, verifier: new AccessTokenVerifier(AccessTestKit.Options(), _kit.Keys, _kit.Time, logs.CreateLogger("t")));
        using var client = host.CreateClient(token);
        using var response = await PostInitializeAsync(client);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("Forbidden", await response.Content.ReadAsStringAsync());
        Assert.False(response.Headers.Contains("WWW-Authenticate"));

        string[] messages;
        lock (logs.Messages)
        {
            messages = [.. logs.Messages];
        }

        Assert.Contains(messages, m => m.StartsWith("Warning:") && m.Contains("IdentityNotAllowed"));
        var signature = token.Split('.')[2];
        Assert.DoesNotContain(messages, m => m.Contains(signature) || m.Contains(token.Split('.')[1]));
    }
}

/// <summary>The real Kestrel listener. Opens a loopback socket on an OS-chosen port, nothing else.</summary>
public sealed class RemoteMcpServerLoopbackTests : IDisposable
{
    private readonly AccessTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    private RemoteMcpServer Create(RemoteMcpServerOptions options)
        => new(options, new ToolRegistry([]), NullLoggerFactory.Instance, _kit.Verifier());

    [Fact]
    public async Task The_server_listens_on_127_0_0_1_only()
    {
        await using var server = Create(AccessTestKit.Options(port: 0));

        await server.StartAsync();

        Assert.True(server.IsRunning);
        Assert.NotEmpty(server.BoundEndpoints);
        Assert.All(server.BoundEndpoints, e =>
        {
            Assert.Equal(IPAddress.Loopback, e.Address);
            Assert.True(e.Port > 0);
        });

        // The IPv6 loopback and the machine's other addresses are not served.
        var port = server.BoundEndpoints[0].Port;
        using var v6 = new TcpClient(AddressFamily.InterNetworkV6);
        await Assert.ThrowsAnyAsync<Exception>(() => v6.ConnectAsync(IPAddress.IPv6Loopback, port));

        // And the listener answers on 127.0.0.1 (the gate refuses this token-less request).
        using var http = new HttpClient();
        using var response = await http.GetAsync($"http://127.0.0.1:{port}/mcp");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task The_environment_cannot_add_a_listener()
    {
        const string name = "ASPNETCORE_URLS";
        var previous = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, "http://0.0.0.0:0;http://[::]:0");
        try
        {
            await using var server = Create(AccessTestKit.Options(port: 0));
            await server.StartAsync();

            Assert.All(server.BoundEndpoints, e => Assert.Equal(IPAddress.Loopback, e.Address));
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, previous);
        }
    }

    [Fact]
    public async Task Invalid_options_refuse_to_start_and_bind_nothing()
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        await using var server = Create(AccessTestKit.Options(email: null, serviceClientId: null, port: port));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => server.StartAsync());

        Assert.Contains("No allowed identity", ex.Message);
        Assert.False(server.IsRunning);
        Assert.Empty(server.BoundEndpoints);
        using var client = new TcpClient();
        await Assert.ThrowsAnyAsync<SocketException>(() => client.ConnectAsync(IPAddress.Loopback, port));
    }

    [Fact]
    public async Task Stopping_releases_the_port_and_start_cannot_run_twice()
    {
        await using var server = Create(AccessTestKit.Options(port: 0));
        await server.StartAsync();
        var port = server.BoundEndpoints[0].Port;

        await Assert.ThrowsAsync<InvalidOperationException>(() => server.StartAsync());

        await server.StopAsync();

        Assert.False(server.IsRunning);
        Assert.Empty(server.BoundEndpoints);
        using var client = new TcpClient();
        await Assert.ThrowsAnyAsync<SocketException>(() => client.ConnectAsync(IPAddress.Loopback, port));
    }

    [Fact]
    public void The_production_constructor_refuses_invalid_options()
        => Assert.Throws<InvalidOperationException>(() =>
            new RemoteMcpServer(
                AccessTestKit.Options(email: null, serviceClientId: null),
                new ToolRegistry([]),
                NullLoggerFactory.Instance,
                TimeProvider.System));
}
