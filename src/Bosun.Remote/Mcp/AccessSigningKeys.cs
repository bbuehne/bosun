using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

namespace Bosun.Remote.Mcp;

/// <summary>
/// Supplies the public keys that Cloudflare Access signs its tokens with. An interface so tests use
/// local RSA keys and never the network.
/// </summary>
public interface IAccessSigningKeySource
{
    /// <summary>
    /// Finds the key with this <c>kid</c>. Returns null when the key set was read and holds no such key.
    /// Throws when the key set cannot be obtained at all: the caller must then reject the request
    /// (fail closed), never fall back to accepting it.
    /// </summary>
    Task<SecurityKey?> FindKeyAsync(string keyId, CancellationToken cancellationToken);
}

/// <summary>The signing keys could not be fetched or parsed.</summary>
public sealed class AccessKeyFetchException : Exception
{
    public AccessKeyFetchException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

/// <summary>
/// Fetches the team's JWKS from <c>https://&lt;team&gt;.cloudflareaccess.com/cdn-cgi/access/certs</c>,
/// caches it, and refreshes when a token names a key it does not hold.
///
/// Policy:
/// <list type="bullet">
/// <item>Only RSA keys of at least 2048 bits are kept; anything else in the document is ignored.</item>
/// <item>The cache lives for <see cref="CacheLifetime"/>. After that the keys are fetched again, and
/// if that fails the lookup throws: a revoked key must not stay trusted because Cloudflare was
/// unreachable.</item>
/// <item>A <c>kid</c> that is not in the cache triggers at most one fetch per
/// <see cref="MinRefreshInterval"/>, so a stream of forged tokens cannot make Bosun hammer
/// Cloudflare. A failed fetch is also not retried inside that interval.</item>
/// <item>A fetch belongs to the source, not to the request that happened to start it (bs-4xw.24). It
/// runs on its own, bounded by <see cref="FetchTimeout"/> and by disposal only; requests that need keys
/// while it runs wait for that same fetch instead of starting another. A caller that gives up (the client
/// disconnected) stops waiting and nothing else: the fetch finishes, the cache and the rate limit are
/// updated exactly as if it had stayed.</item>
/// </list>
/// The URL is always HTTPS and built from the validated team domain; nothing from a request reaches it.
/// </summary>
public sealed class CloudflareAccessKeySource : IAccessSigningKeySource, IDisposable
{
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromHours(1);
    public static readonly TimeSpan MinRefreshInterval = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(10);
    private const int MaxResponseBytes = 256 * 1024;
    private const int MinRsaKeyBits = 2048;

    private readonly Uri _certsUri;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly object _sync = new();
    private readonly CancellationTokenSource _disposed = new();

    // All of the below is guarded by _sync. Nothing awaits while holding it.
    private Dictionary<string, SecurityKey> _keys = new(StringComparer.Ordinal);
    private DateTimeOffset? _fetchedAt;
    private DateTimeOffset? _lastAttemptAt;
    private bool _lastAttemptFailed;
    private Task<AccessKeyFetchException?>? _inFlight;
    private bool _isDisposed;

    public CloudflareAccessKeySource(Uri certsUri, HttpClient http, TimeProvider time, ILogger logger, bool ownsHttpClient = false)
    {
        ArgumentNullException.ThrowIfNull(certsUri);
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        if (certsUri.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("The key set must be fetched over HTTPS.", nameof(certsUri));
        }

        _certsUri = certsUri;
        _http = http;
        _time = time;
        _logger = logger;
        _ownsHttp = ownsHttpClient;
    }

    public async Task<SecurityKey?> FindKeyAsync(string keyId, CancellationToken cancellationToken)
    {
        Task<AccessKeyFetchException?> fetch;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);

            var now = _time.GetUtcNow();
            var cacheFresh = _fetchedAt is { } fetched && now - fetched < CacheLifetime;
            var recentAttempt = _lastAttemptAt is { } attempt && now - attempt < MinRefreshInterval;

            if (cacheFresh && _keys.TryGetValue(keyId, out var cached))
            {
                return cached;
            }

            if (_inFlight is { } running)
            {
                fetch = running;
            }
            else if (cacheFresh && recentAttempt)
            {
                return null;
            }
            else if (!cacheFresh && recentAttempt && _lastAttemptFailed)
            {
                throw new AccessKeyFetchException("The Access signing keys could not be fetched a moment ago; not retrying yet.");
            }
            else
            {
                _lastAttemptAt = now;
                // The task needs _sync to finish, so it cannot clear _inFlight before it is assigned here.
                fetch = _inFlight = Task.Run(() => FetchAsync(now));
            }
        }

        // Only this caller's wait is cancellable; the fetch itself is not.
        if (await fetch.WaitAsync(cancellationToken).ConfigureAwait(false) is { } failure)
        {
            throw new AccessKeyFetchException(failure.Message, failure);
        }

        lock (_sync)
        {
            return _keys.GetValueOrDefault(keyId);
        }
    }

    /// <summary>One fetch of the key set. Never throws: the failure, if any, is the result, so a fetch
    /// nobody is waiting for any more cannot leave an unobserved exception behind.</summary>
    private async Task<AccessKeyFetchException?> FetchAsync(DateTimeOffset startedAt)
    {
        Dictionary<string, SecurityKey>? keys = null;
        AccessKeyFetchException? failure = null;
        try
        {
            using var timeout = new CancellationTokenSource(FetchTimeout, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposed.Token, timeout.Token);

            using var request = new HttpRequestMessage(HttpMethod.Get, _certsUri);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new AccessKeyFetchException($"The Access key endpoint answered {(int)response.StatusCode}.");
            }

            var body = await ReadBoundedAsync(response, linked.Token).ConfigureAwait(false);
            keys = Parse(body);
            if (keys.Count == 0)
            {
                throw new AccessKeyFetchException("The Access key endpoint returned no usable RSA keys.");
            }
        }
        catch (AccessKeyFetchException ex)
        {
            failure = ex;
        }
        catch (OperationCanceledException ex)
        {
            failure = new AccessKeyFetchException(
                _disposed.IsCancellationRequested
                    ? "The Access signing keys were not fetched because the listener is stopping."
                    : $"The Access key endpoint did not answer within {FetchTimeout.TotalSeconds:0} seconds.",
                ex);
        }
        catch (Exception ex)
        {
            failure = new AccessKeyFetchException("The Access signing keys could not be fetched.", ex);
        }

        lock (_sync)
        {
            if (keys is not null)
            {
                _keys = keys;
                _fetchedAt = startedAt;
                _lastAttemptFailed = false;
            }
            else
            {
                _lastAttemptFailed = true;
            }

            _inFlight = null;
        }

        // At most one per MinRefreshInterval, because that is how often a fetch can start. The exception's
        // own message and type only: the response body and the URL's query are never logged.
        if (keys is not null)
        {
            _logger.LogInformation("Loaded {Count} Access signing key(s).", keys.Count);
        }
        else
        {
            _logger.LogWarning(
                "Could not fetch the Access signing keys: {Reason} ({Cause}). Requests that need them are refused until a fetch succeeds.",
                failure!.Message,
                failure.InnerException?.GetType().Name ?? "none");
        }

        return failure;
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
            {
                throw new AccessKeyFetchException("The Access key endpoint's answer is larger than expected.");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    internal static Dictionary<string, SecurityKey> Parse(ReadOnlySpan<byte> json)
    {
        var keys = new Dictionary<string, SecurityKey>(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(json.ToArray());
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("keys", out var array)
                || array.ValueKind != JsonValueKind.Array)
            {
                throw new AccessKeyFetchException("The Access key endpoint's answer has no 'keys' array.");
            }

            foreach (var jwk in array.EnumerateArray())
            {
                if (jwk.ValueKind != JsonValueKind.Object
                    || GetString(jwk, "kty") != "RSA"
                    || GetString(jwk, "kid") is not { Length: > 0 } kid
                    || GetString(jwk, "n") is not { } n
                    || GetString(jwk, "e") is not { } e)
                {
                    continue;
                }

                var parameters = new RSAParameters
                {
                    Modulus = Base64UrlEncoder.DecodeBytes(n),
                    Exponent = Base64UrlEncoder.DecodeBytes(e),
                };
                var key = new RsaSecurityKey(parameters) { KeyId = kid };
                if (key.KeySize >= MinRsaKeyBits)
                {
                    keys[kid] = key;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException or CryptographicException or ArgumentException)
        {
            throw new AccessKeyFetchException("The Access key endpoint's answer could not be parsed.", ex);
        }

        return keys;
    }

    private static string? GetString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public void Dispose()
    {
        lock (_sync)
        {
            if (_isDisposed)
            {
                return;
            }

            _isDisposed = true;
        }

        _disposed.Cancel();
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}
