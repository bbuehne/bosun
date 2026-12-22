using System.Net;
using System.Net.Sockets;
using System.Text;
using Bosun.Hosting;
using Bosun.Rclone;
using Microsoft.Extensions.DependencyInjection;

namespace Bosun.Tests.Rclone;

/// <summary>
/// bs-yr3c: the rc client never uses a proxy. A plain <c>HttpClient</c> takes the system proxy, and with
/// <c>HTTP_PROXY</c> set and no matching <c>NO_PROXY</c> .NET does not bypass it for 127.0.0.1: every rc
/// call would go to the proxy, and the rc Basic credential with it. These tests stand a fake rc server and
/// a fake proxy up on loopback, make the proxy the process default (what <c>HTTP_PROXY</c> becomes), and
/// check which of the two the request reaches.
/// </summary>
/// <remarks>
/// <see cref="HttpClient.DefaultProxy"/> is process-wide. It is set only for the span of one call and put
/// back in a <c>finally</c>; nothing else in this assembly's default suite creates a real
/// <see cref="HttpClient"/> against a real endpoint (the rc tests all use a fake handler), and the
/// <see cref="Collection"/> keeps these tests off each other.
/// </remarks>
[Collection(nameof(RcloneHttpClientProxyTests))]
public sealed class RcloneHttpClientProxyTests : IDisposable
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "bosun-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public async Task The_factory_client_reaches_the_rc_server_directly_and_never_the_proxy()
    {
        await using var rcServer = new LoopbackServer("HTTP/1.1 200 OK", "{}");
        await using var proxy = new LoopbackServer("HTTP/1.1 502 Bad Gateway", "proxy was used");

        using var http = RcloneHttpClientFactory.Create(rcServer.Port);
        var client = new RcloneClient(http, new RcloneRcCredential("bosun-test-user", "bosun-test-pass"));

        await WithDefaultProxyAsync(proxy.Port, () => client.UnmountAsync("Q:", CancellationToken.None));

        Assert.Equal(1, rcServer.RequestCount);
        Assert.Equal(0, proxy.RequestCount);
    }

    [Fact]
    public async Task The_client_the_host_registers_reaches_the_rc_server_directly_and_never_the_proxy()
    {
        await using var rcServer = new LoopbackServer("HTTP/1.1 200 OK", "{}");
        await using var proxy = new LoopbackServer("HTTP/1.1 502 Bad Gateway", "proxy was used");

        Directory.CreateDirectory(_directory);
        var configPath = Path.Combine(_directory, "hosts.toml");
        File.WriteAllText(configPath, $"[global]\nrclone_rc_port = {rcServer.Port}\n");

        // registerStartupOrchestrator: false -- nothing starts rcd, mounts or probes anything.
        using var host = BosunHostFactory.CreateHost(
            new BosunHostOptions { LogDirectory = Path.Combine(_directory, "logs"), ConfigPath = configPath },
            registerStartupOrchestrator: false);
        var client = host.Services.GetRequiredService<IRcloneClient>();

        await WithDefaultProxyAsync(proxy.Port, () => client.UnmountAsync("Q:", CancellationToken.None));

        Assert.Equal(1, rcServer.RequestCount);
        Assert.Equal(0, proxy.RequestCount);
    }

    [Fact]
    public void The_handler_has_the_proxy_switched_off()
    {
        using var handler = RcloneHttpClientFactory.CreateHandler();

        Assert.False(handler.UseProxy);
    }

    /// <summary>Makes <paramref name="proxyPort"/> the proxy every <c>HttpClient</c> that does not say
    /// otherwise uses, for loopback destinations too (what the environment's <c>HTTP_PROXY</c> does).</summary>
    private static async Task WithDefaultProxyAsync(int proxyPort, Func<Task> call)
    {
        var saved = HttpClient.DefaultProxy;
        HttpClient.DefaultProxy = new FixedProxy(new Uri($"http://127.0.0.1:{proxyPort}/"));
        try
        {
            await call().WaitAsync(Guard);
        }
        finally
        {
            HttpClient.DefaultProxy = saved;
        }
    }

    private sealed class FixedProxy(Uri proxy) : IWebProxy
    {
        public ICredentials? Credentials { get; set; }

        public Uri GetProxy(Uri destination) => proxy;

        public bool IsBypassed(Uri host) => false;
    }

    /// <summary>A loopback TCP server that answers every HTTP request with one fixed response and counts
    /// the requests it read. It reads the whole request (headers and body) before answering.</summary>
    private sealed class LoopbackServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly byte[] _response;
        private readonly Task _acceptLoop;
        private int _requestCount;

        public LoopbackServer(string statusLine, string body)
        {
            var bodyBytes = Encoding.UTF8.GetBytes(body);
            _response = Encoding.ASCII.GetBytes(
                $"{statusLine}\r\nContent-Type: application/json\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n")
                .Concat(bodyBytes).ToArray();
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        public int RequestCount => Volatile.Read(ref _requestCount);

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var tcp = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _ = Task.Run(() => ServeAsync(tcp));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                // Disposed.
            }
        }

        private async Task ServeAsync(TcpClient tcp)
        {
            using (tcp)
            {
                var stream = tcp.GetStream();
                var received = new List<byte>();
                var buffer = new byte[4096];
                var headerEnd = -1;
                var contentLength = 0;

                while (true)
                {
                    var read = await stream.ReadAsync(buffer, _stop.Token);
                    if (read == 0)
                    {
                        return;
                    }

                    received.AddRange(buffer.AsSpan(0, read).ToArray());
                    if (headerEnd < 0)
                    {
                        var text = Encoding.ASCII.GetString([.. received]);
                        headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                        if (headerEnd >= 0)
                        {
                            headerEnd += 4;
                            foreach (var line in text[..headerEnd].Split("\r\n"))
                            {
                                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                {
                                    contentLength = int.Parse(line["Content-Length:".Length..].Trim());
                                }
                            }
                        }
                    }

                    if (headerEnd >= 0 && received.Count >= headerEnd + contentLength)
                    {
                        break;
                    }
                }

                Interlocked.Increment(ref _requestCount);
                await stream.WriteAsync(_response, _stop.Token);
                await stream.FlushAsync(_stop.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _acceptLoop;
            _stop.Dispose();
        }
    }
}
