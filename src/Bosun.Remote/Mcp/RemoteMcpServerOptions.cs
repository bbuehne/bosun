using System.Net;

namespace Bosun.Remote.Mcp;

/// <summary>
/// Settings for the loopback MCP listener (ADR-024, bs-4xw.10). The record reads no file itself: the
/// <c>[remote_sessions]</c> keys fill it, through <c>RemoteSessionsConfig.ToMcpServerOptions</c> (bs-4xw.21).
/// </summary>
public sealed record RemoteMcpServerOptions
{
    /// <summary>
    /// TCP port on 127.0.0.1 that <c>cloudflared</c> connects to. 0 means "let the OS pick one",
    /// which is for tests; read the real one from <see cref="RemoteMcpServer.BoundEndpoints"/>.
    /// </summary>
    public int Port { get; init; }

    /// <summary>
    /// The public hostname of the tunnel, such as <c>bosun.example.com</c>: the only <c>Host</c>
    /// header value the listener accepts. It is a bare host name, with no scheme, port or path.
    /// </summary>
    public string TunnelHostname { get; init; } = "";

    /// <summary>
    /// The Cloudflare Zero Trust team domain, such as <c>example.cloudflareaccess.com</c>. The token
    /// issuer is <c>https://&lt;domain&gt;</c> and its signing keys are published at
    /// <c>https://&lt;domain&gt;/cdn-cgi/access/certs</c>.
    /// </summary>
    public string AccessTeamDomain { get; init; } = "";

    /// <summary>The Access application's AUD tag; the token's <c>aud</c> claim must contain it.</summary>
    public string AccessAudience { get; init; } = "";

    /// <summary>The one email address a signed-in person token may carry. Null disables that path.</summary>
    public string? AllowedEmail { get; init; }

    /// <summary>
    /// The Client ID of the one service token that may call (the <c>CF-Access-Client-Id</c> value,
    /// which Cloudflare also puts in the token's <c>common_name</c> claim). Null disables that path.
    /// </summary>
    public string? AllowedServiceTokenClientId { get; init; }

    /// <summary>
    /// The token issuer this configuration expects: <c>https://&lt;AccessTeamDomain&gt;</c>, in lower case.
    /// The issuer is compared exactly and Access writes the team domain in lower case, while a DNS name
    /// written with capitals is the same name and passes validation; without the lower-casing such a value
    /// validated and then refused every token (bs-4xw.24).
    /// </summary>
    public string Issuer => "https://" + AccessTeamDomain.ToLowerInvariant();

    /// <summary>Where the team's signing keys are published.</summary>
    public Uri CertsUri => new($"https://{AccessTeamDomain.ToLowerInvariant()}/cdn-cgi/access/certs");

    /// <summary>
    /// Checks the options. Returns one readable message per problem; an empty list means the options
    /// are usable. A server refuses to start when this list is not empty.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();

        if (Port is < 0 or > 65535)
        {
            errors.Add($"Port {Port} is not a valid TCP port (use 1 to 65535, or 0 for an OS-chosen port).");
        }

        if (!IsBareHostName(TunnelHostname, out var hostProblem))
        {
            errors.Add($"TunnelHostname {hostProblem}");
        }

        if (!IsBareHostName(AccessTeamDomain, out var domainProblem))
        {
            errors.Add($"AccessTeamDomain {domainProblem}");
        }

        if (string.IsNullOrWhiteSpace(AccessAudience))
        {
            errors.Add("AccessAudience is empty; set it to the Access application's AUD tag.");
        }

        var hasEmail = !string.IsNullOrWhiteSpace(AllowedEmail);
        var hasServiceToken = !string.IsNullOrWhiteSpace(AllowedServiceTokenClientId);
        if (!hasEmail && !hasServiceToken)
        {
            errors.Add("No allowed identity: set AllowedEmail, AllowedServiceTokenClientId, or both.");
        }

        if (AllowedEmail is not null && !hasEmail)
        {
            errors.Add("AllowedEmail is blank; leave it unset to disable email sign-in.");
        }

        if (AllowedServiceTokenClientId is not null && !hasServiceToken)
        {
            errors.Add("AllowedServiceTokenClientId is blank; leave it unset to disable service-token sign-in.");
        }

        if (hasEmail && AllowedEmail!.Trim() != AllowedEmail)
        {
            errors.Add("AllowedEmail has leading or trailing whitespace.");
        }

        if (hasServiceToken && AllowedServiceTokenClientId!.Trim() != AllowedServiceTokenClientId)
        {
            errors.Add("AllowedServiceTokenClientId has leading or trailing whitespace.");
        }

        return errors;
    }

    // Public so Bosun's config validator applies the same host-name rule as Validate() rather than a copy
    // of it (bs-4xw.21). A DNS name only: letters, digits, '-' and '.', not an IP address, no scheme, port or path.
    // IP literals and "localhost" are refused because pinning Host to a loopback name would defeat
    // the check that blocks DNS rebinding.
    public static bool IsBareHostName(string? value, out string problem)
    {
        problem = "";
        if (string.IsNullOrWhiteSpace(value))
        {
            problem = "is empty; give a host name such as example.com.";
            return false;
        }

        if (value.Contains("://", StringComparison.Ordinal) || value.Contains('/') || value.Contains(':'))
        {
            problem = $"'{value}' must be a bare host name, with no scheme, port or path.";
            return false;
        }

        if (IPAddress.TryParse(value, out _)
            || value.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || !value.Contains('.')
            || value.StartsWith('.') || value.EndsWith('.')
            || !value.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '.')
            || value.Split('.').Any(label => label.Length is 0 or > 63 || label.StartsWith('-') || label.EndsWith('-')))
        {
            problem = $"'{value}' is not a public DNS host name (letters, digits, '-' and '.'; not an IP address or localhost).";
            return false;
        }

        return true;
    }
}
