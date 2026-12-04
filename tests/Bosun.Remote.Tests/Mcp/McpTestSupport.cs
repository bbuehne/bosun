using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bosun.Remote.Mcp;
using Bosun.Remote.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

namespace Bosun.Remote.Tests.Mcp;

/// <summary>A clock tests move by hand. Nothing in the MCP tests reads the real time.</summary>
internal sealed class FakeTimeProvider : TimeProvider
{
    private DateTimeOffset _now;

    public FakeTimeProvider(DateTimeOffset now) => _now = now;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

internal sealed class FakeKeySource : IAccessSigningKeySource
{
    private readonly Dictionary<string, SecurityKey> _keys = new();

    public bool Throw { get; set; }

    public int Lookups { get; private set; }

    public void Add(string kid, RSA rsa)
        => _keys[kid] = new RsaSecurityKey(rsa.ExportParameters(includePrivateParameters: false)) { KeyId = kid };

    public Task<SecurityKey?> FindKeyAsync(string keyId, CancellationToken cancellationToken)
    {
        Lookups++;
        if (Throw)
        {
            throw new AccessKeyFetchException("test: keys unavailable");
        }

        return Task.FromResult(_keys.GetValueOrDefault(keyId));
    }
}

/// <summary>
/// Mints Cloudflare-Access-shaped JWTs by hand (so tests can build the malformed ones a library
/// would refuse to write) and owns the local RSA keys. No network, no real Cloudflare.
/// </summary>
internal sealed class AccessTestKit : IDisposable
{
    public const string TeamDomain = "example.cloudflareaccess.com";
    public const string Audience = "aud-tag-0123456789abcdef";
    public const string TunnelHost = "bosun.example.com";
    public const string Email = "owner@example.com";
    public const string ServiceClientId = "0123456789abcdef0123456789abcdef.access";
    public const string Kid = "kid-1";

    public static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    public AccessTestKit()
    {
        Time = new FakeTimeProvider(Now);
        Keys.Add(Kid, SigningKey);
    }

    public FakeTimeProvider Time { get; }

    public FakeKeySource Keys { get; } = new();

    /// <summary>The key Access "signs with"; its public half is in <see cref="Keys"/>.</summary>
    public RSA SigningKey { get; } = RSA.Create(2048);

    /// <summary>A key nobody trusts, for forged tokens.</summary>
    public RSA AttackerKey { get; } = RSA.Create(2048);

    public static RemoteMcpServerOptions Options(string? email = Email, string? serviceClientId = ServiceClientId, int port = 0)
        => new()
        {
            Port = port,
            TunnelHostname = TunnelHost,
            AccessTeamDomain = TeamDomain,
            AccessAudience = Audience,
            AllowedEmail = email,
            AllowedServiceTokenClientId = serviceClientId,
        };

    public AccessTokenVerifier Verifier(RemoteMcpServerOptions? options = null)
        => new(options ?? Options(), Keys, Time, NullLogger());

    public static ILogger NullLogger() => Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    /// <summary>The claims of a person token, as Access would issue them at <see cref="Now"/>.</summary>
    public static JsonObject PersonClaims(string? email = Email) => new()
    {
        ["type"] = "app",
        ["aud"] = new JsonArray(Audience),
        ["iss"] = "https://" + TeamDomain,
        ["email"] = email,
        ["sub"] = "00000000-0000-0000-0000-000000000001",
        ["iat"] = Now.ToUnixTimeSeconds(),
        ["nbf"] = Now.AddMinutes(-1).ToUnixTimeSeconds(),
        ["exp"] = Now.AddHours(1).ToUnixTimeSeconds(),
    };

    /// <summary>
    /// The claims of a service-token token: common_name is the Client ID, sub is empty, and there is
    /// no email and no nbf (Cloudflare "Application token" documentation).
    /// </summary>
    public static JsonObject ServiceClaims(string clientId = ServiceClientId) => new()
    {
        ["type"] = "app",
        ["aud"] = new JsonArray(Audience),
        ["iss"] = "https://" + TeamDomain,
        ["common_name"] = clientId,
        ["sub"] = "",
        ["iat"] = Now.ToUnixTimeSeconds(),
        ["exp"] = Now.AddHours(1).ToUnixTimeSeconds(),
    };

    public string SignRs256(JsonObject claims, string? kid = Kid, RSA? with = null)
    {
        var header = new JsonObject { ["alg"] = "RS256", ["typ"] = "JWT" };
        if (kid is not null)
        {
            header["kid"] = kid;
        }

        var signingInput = Encode(header) + "." + Encode(claims);
        var signature = (with ?? SigningKey).SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return signingInput + "." + Base64UrlEncoder.Encode(signature);
    }

    public string Unsigned(JsonObject claims)
    {
        var header = new JsonObject { ["alg"] = "none", ["typ"] = "JWT", ["kid"] = Kid };
        return Encode(header) + "." + Encode(claims) + ".";
    }

    /// <summary>The classic confusion attack: HS256 where the "secret" is the public key's bytes.</summary>
    public string Hs256WithPublicKey(JsonObject claims)
    {
        var header = new JsonObject { ["alg"] = "HS256", ["typ"] = "JWT", ["kid"] = Kid };
        var signingInput = Encode(header) + "." + Encode(claims);
        var secret = SigningKey.ExportSubjectPublicKeyInfo();
        var mac = HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes(signingInput));
        return signingInput + "." + Base64UrlEncoder.Encode(mac);
    }

    private static string Encode(JsonObject json) => Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(json.ToJsonString()));

    public void Dispose()
    {
        SigningKey.Dispose();
        AttackerKey.Dispose();
    }
}

/// <summary>A tool that records its calls; configurable result.</summary>
internal sealed class FakeTool : IRemoteTool
{
    private readonly Func<JsonElement, ToolResult> _run;

    public FakeTool(string name, Func<JsonElement, ToolResult> run, string? schemaJson = null)
    {
        Name = name;
        _run = run;
        InputSchema = JsonDocument.Parse(schemaJson ?? """{"type":"object","properties":{}}""").RootElement.Clone();
    }

    public string Name { get; }

    public string Description => "Fake tool " + Name;

    public JsonElement InputSchema { get; }

    public List<string> Calls { get; } = [];

    public Task<ToolResult> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        Calls.Add(arguments.GetRawText());
        return Task.FromResult(_run(arguments));
    }
}

internal sealed class CapturingLoggerFactory : ILoggerFactory
{
    public List<string> Messages { get; } = [];

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(CapturingLoggerFactory owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (owner.Messages)
            {
                owner.Messages.Add($"{logLevel}: {formatter(state, exception)}" + (exception is null ? "" : " | " + exception));
            }
        }
    }
}

/// <summary>
/// The real pipeline (<see cref="RemoteMcpServer.Build"/>: gate, SDK endpoint, tool adapter) hosted on
/// TestServer instead of Kestrel, so nothing opens a socket.
/// </summary>
internal sealed class TestMcpHost : IAsyncDisposable
{
    private readonly WebApplication _app;

    private TestMcpHost(WebApplication app, FakeTool[] tools)
    {
        _app = app;
        Tools = tools;
    }

    public FakeTool[] Tools { get; }

    public static async Task<TestMcpHost> StartAsync(
        AccessTestKit kit, IEnumerable<FakeTool>? tools = null, ILoggerFactory? loggers = null, IAccessTokenVerifier? verifier = null, RemoteMcpServerOptions? options = null)
    {
        var toolArray = (tools ?? DefaultTools()).ToArray();
        var registry = new ToolRegistry(toolArray);
        var app = RemoteMcpServer.Build(
            options ?? AccessTestKit.Options(),
            registry,
            verifier ?? kit.Verifier(),
            loggers ?? Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            builder => builder.WebHost.UseTestServer());
        await app.StartAsync();
        return new TestMcpHost(app, toolArray);
    }

    public static FakeTool[] DefaultTools() =>
    [
        new FakeTool(
            "echo",
            args => ToolResult.Success("echoed " + args.GetRawText(), new JsonObject { ["answer"] = 42 }),
            """{"type":"object","properties":{"message":{"type":"string"}},"required":["message"]}"""),
        new FakeTool("refuse", _ => ToolResult.Error("that path is outside the development area")),
        new FakeTool("boom", _ => throw new InvalidOperationException("secret internal detail C:\\Users\\someone\\x")),
    ];

    /// <summary>An HttpClient into the test server that presents the tunnel hostname as Host.</summary>
    public HttpClient CreateClient(string? token = null, string host = AccessTestKit.TunnelHost)
    {
        var client = _app.GetTestClient();
        client.BaseAddress = new Uri($"https://{host}/");
        if (token is not null)
        {
            client.DefaultRequestHeaders.Add(RequestGate.TokenHeader, token);
        }

        return client;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
