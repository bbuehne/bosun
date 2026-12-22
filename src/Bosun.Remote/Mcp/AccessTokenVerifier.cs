using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Bosun.Remote.Mcp;

/// <summary>Why a Cloudflare Access token was refused. Logged by name; never sent to the caller.</summary>
public enum AccessTokenRejection
{
    None = 0,
    Malformed,
    UnsupportedAlgorithm,
    MissingKeyId,
    UnknownKey,
    KeysUnavailable,
    InvalidToken,
    IdentityNotAllowed,

    // The specific reasons a signed-looking token is refused (bs-4xw.24), so the log can say which check
    // failed. InvalidToken remains the fallback for any other validation failure.
    InvalidSignature,
    WrongIssuer,
    WrongAudience,
    Expired,
    NotYetValid,
}

/// <summary>The outcome of verifying one token.</summary>
public readonly record struct AccessTokenResult(bool IsValid, AccessTokenRejection Rejection)
{
    public static AccessTokenResult Accepted { get; } = new(true, AccessTokenRejection.None);

    public static AccessTokenResult Rejected(AccessTokenRejection reason) => new(false, reason);
}

/// <summary>Verifies the value of a <c>Cf-Access-Jwt-Assertion</c> header.</summary>
public interface IAccessTokenVerifier
{
    Task<AccessTokenResult> VerifyAsync(string token, CancellationToken cancellationToken);
}

/// <summary>
/// Defence in depth behind Cloudflare Access (ADR-024): checks, at the origin, that a request really
/// carries a token Access signed for this application and for the one identity that may use it.
///
/// Checks, all of which must pass:
/// <list type="number">
/// <item>The header names RS256 and a <c>kid</c>; the key comes from <see cref="IAccessSigningKeySource"/>
/// and a token naming any other algorithm (<c>none</c>, <c>HS256</c>, ...) is refused before a key is
/// even looked up, so a symmetric key made from the public key is never tried.</item>
/// <item>The signature verifies against that key.</item>
/// <item><c>iss</c> equals <c>https://&lt;team domain&gt;</c> exactly.</item>
/// <item><c>aud</c> contains the application's AUD tag.</item>
/// <item><c>exp</c> is present and in the future; <c>nbf</c>, when present, is not in the future; both
/// with <see cref="ClockSkew"/> of tolerance, against the injected <see cref="TimeProvider"/>.</item>
/// <item>The identity: <c>email</c> equals the allowed email (ignoring case), or the token is a
/// service token whose <c>common_name</c> equals the allowed Client ID.</item>
/// </list>
///
/// Service-token claim shape, from Cloudflare's "Application token" page
/// (https://developers.cloudflare.com/cloudflare-one/access-controls/applications/http-apps/authorization-cookie/application-token/):
/// a service-token JWT has <c>type</c>, <c>aud</c>, <c>exp</c>, <c>iss</c>, <c>common_name</c>,
/// <c>iat</c> and <c>sub</c>; <c>common_name</c> is "the Client ID of the service token
/// (CF-Access-Client-Id)", <c>sub</c> is an empty string, and there is no <c>email</c> and no
/// <c>nbf</c>. (A person token has <c>email</c>, <c>nbf</c>, <c>sub</c> and no <c>common_name</c>.)
/// Cloudflare's page also describes <c>common_name</c> as a client-certificate name in another
/// context; this code relies only on the service-token description and matches it exactly.
/// Validated against the documentation, not against a live token.
///
/// Any failure to obtain keys is a rejection (fail closed).
/// </summary>
public sealed class AccessTokenVerifier : IAccessTokenVerifier
{
    public static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(30);
    private const string RequiredAlgorithm = SecurityAlgorithms.RsaSha256;

    private readonly RemoteMcpServerOptions _options;
    private readonly IAccessSigningKeySource _keys;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly JsonWebTokenHandler _handler = new() { MapInboundClaims = false };

    public AccessTokenVerifier(RemoteMcpServerOptions options, IAccessSigningKeySource keys, TimeProvider time, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        var problems = options.Validate();
        if (problems.Count > 0)
        {
            throw new ArgumentException("Invalid options: " + string.Join(" ", problems), nameof(options));
        }

        _options = options;
        _keys = keys;
        _time = time;
        _logger = logger;
    }

    public async Task<AccessTokenResult> VerifyAsync(string token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 16 * 1024 || !_handler.CanReadToken(token))
        {
            return AccessTokenResult.Rejected(AccessTokenRejection.Malformed);
        }

        JsonWebToken parsed;
        try
        {
            parsed = _handler.ReadJsonWebToken(token);
        }
        catch (Exception ex) when (ex is ArgumentException or SecurityTokenException)
        {
            return AccessTokenResult.Rejected(AccessTokenRejection.Malformed);
        }

        if (!string.Equals(parsed.Alg, RequiredAlgorithm, StringComparison.Ordinal))
        {
            return AccessTokenResult.Rejected(AccessTokenRejection.UnsupportedAlgorithm);
        }

        if (string.IsNullOrEmpty(parsed.Kid))
        {
            return AccessTokenResult.Rejected(AccessTokenRejection.MissingKeyId);
        }

        SecurityKey? key;
        try
        {
            key = await _keys.FindKeyAsync(parsed.Kid, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Not logged here: this runs once per request. The key source logs each failed fetch (it can
            // start at most one a minute), and the gate logs the refusal by name, throttled.
            return AccessTokenResult.Rejected(AccessTokenRejection.KeysUnavailable);
        }

        if (key is null)
        {
            return AccessTokenResult.Rejected(AccessTokenRejection.UnknownKey);
        }

        var parameters = new TokenValidationParameters
        {
            RequireSignedTokens = true,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = key,
            TryAllIssuerSigningKeys = false,
            ValidAlgorithms = [RequiredAlgorithm],
            ValidateIssuer = true,
            ValidIssuer = _options.Issuer,
            ValidateAudience = true,
            RequireAudience = true,
            ValidAudience = _options.AccessAudience,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            ClockSkew = ClockSkew,
            LifetimeValidator = LifetimeIsValid,
        };

        var result = await _handler.ValidateTokenAsync(token, parameters).ConfigureAwait(false);
        if (!result.IsValid || result.SecurityToken is not JsonWebToken validated)
        {
            // The exception's type names which check failed; only that name is used, never its message
            // (which can quote an issuer or audience from the token).
            return AccessTokenResult.Rejected(Classify(result.Exception, parsed));
        }

        return IdentityAllowed(validated)
            ? AccessTokenResult.Accepted
            : AccessTokenResult.Rejected(AccessTokenRejection.IdentityNotAllowed);
    }

    private AccessTokenRejection Classify(Exception? failure, JsonWebToken parsed) => failure switch
    {
        SecurityTokenInvalidSignatureException or SecurityTokenSignatureKeyNotFoundException => AccessTokenRejection.InvalidSignature,
        SecurityTokenInvalidIssuerException => AccessTokenRejection.WrongIssuer,
        SecurityTokenInvalidAudienceException => AccessTokenRejection.WrongAudience,
        SecurityTokenExpiredException => AccessTokenRejection.Expired,
        SecurityTokenNotYetValidException => AccessTokenRejection.NotYetValid,
        // The custom lifetime check below reports both as one exception; the token's own times say which.
        SecurityTokenInvalidLifetimeException when parsed.ValidFrom.ToUniversalTime() > _time.GetUtcNow().UtcDateTime + ClockSkew
            => AccessTokenRejection.NotYetValid,
        SecurityTokenInvalidLifetimeException => AccessTokenRejection.Expired,
        _ => AccessTokenRejection.InvalidToken,
    };

    // TokenValidationParameters.TimeProvider is not public in IdentityModel 8.25, so the clock is
    // checked here against the injected TimeProvider. exp is mandatory; nbf is checked when present.
    private bool LifetimeIsValid(DateTime? notBefore, DateTime? expires, SecurityToken token, TokenValidationParameters parameters)
    {
        if (expires is not { } exp)
        {
            return false;
        }

        var now = _time.GetUtcNow().UtcDateTime;
        if (exp.ToUniversalTime() <= now - ClockSkew)
        {
            return false;
        }

        return notBefore is not { } nbf || nbf.ToUniversalTime() <= now + ClockSkew;
    }

    private bool IdentityAllowed(JsonWebToken token)
    {
        if (!string.IsNullOrWhiteSpace(_options.AllowedEmail)
            && token.TryGetPayloadValue<string>("email", out var email)
            && string.Equals(email, _options.AllowedEmail, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(_options.AllowedServiceTokenClientId)
            && token.TryGetPayloadValue<string>("common_name", out var commonName)
            && string.Equals(commonName, _options.AllowedServiceTokenClientId, StringComparison.Ordinal);
    }
}
