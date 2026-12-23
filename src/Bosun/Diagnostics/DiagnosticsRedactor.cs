using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Bosun.Rclone;

namespace Bosun.Diagnostics;

/// <summary>
/// The one redaction pass every text in a diagnostics bundle goes through (bs-ds3, ADR-020 §6):
/// summary, JSON, version, config and log copies. <see cref="DiagnosticsBundleBuilder"/> has no way
/// to write a text entry that skips it.
/// </summary>
/// <remarks>
/// <para>
/// <b>What it removes.</b> Two layers, because neither alone is enough:
/// </para>
/// <list type="number">
/// <item><b>The live credential, by value.</b> The password is replaced wherever it appears, in its
/// raw, JSON-escaped (<c>System.Text.Json</c> writes <c>+</c> as <c>+</c>), URL-escaped and
/// <c>user:password</c> / Basic-auth base64 forms. This catches the credential in places no pattern
/// would think to look, for example a log line that happens to print it.</item>
/// <item><b>Shapes that carry secrets, whatever the value.</b> <c>--rc-user</c>/<c>--rc-pass</c> (and
/// any flag ending in <c>pass</c>, <c>password</c>, <c>secret</c>, <c>token</c> or <c>key-pem</c>) in
/// both the <c>=value</c> and the <c>value</c> spelling, <c>RCLONE_RC_USER</c>/<c>RCLONE_RC_PASS</c>
/// assignments, <c>Authorization: Basic</c> headers, <c>user:password@</c> URL userinfo, and PEM
/// private key blocks. This catches a credential from a previous Bosun instance, such as the one an
/// orphaned rcd was started with.</item>
/// </list>
/// <para>
/// <b>More shapes (bs-idzn).</b> <c>Bearer</c> tokens, the values of every <c>CF-Access-*</c> header
/// (client id and secret, the JWT assertion, the email) and the <c>CF_Authorization</c> cookie, any
/// bare JWT, the whole user-info part of a URL (<c>user@</c> as well as <c>user:password@</c>), and
/// <c>name = value</c> / <c>"name": "value"</c> pairs whose name carries <c>password</c>,
/// <c>passwd</c>, <c>passphrase</c>, <c>pwd</c>, <c>pass</c>, <c>secret</c>, <c>token</c>,
/// <c>credential</c> or an API, access, private or secret <c>key</c>. The last one also covers TOML
/// inline tables, because it is not anchored to the start of a line. A name is a whole word or the
/// end of a longer one (<c>client_secret</c>, <c>accessToken</c>); <c>passed</c>, <c>bypass</c> and
/// <c>identity_file</c> are not names of secrets and are left alone.
/// </para>
/// <para>
/// <b>Time limit.</b> Every pattern has a match timeout, and the ones that can be run without
/// backtracking are. A line a pattern cannot finish in time is removed, not passed through
/// (<see cref="TimedOutLine"/>): a diagnostics bundle that leaks a secret is worse than one with a
/// missing line.
/// </para>
/// <para>
/// <b>The user name.</b> <see cref="RcloneRcCredential.DefaultUserName"/> is "bosun": non-secret and
/// the product's own name. Replacing it everywhere would turn "bosun.json", "bosun-diagnostics" and
/// every log source into <c>***</c>. So it is removed where it is a credential (the flag, the
/// environment assignment, the <c>user:password</c> pair), and removed wholesale only when a
/// different user name is in use.
/// </para>
/// <para>
/// <b>Environment variables.</b> Never collected, so there is nothing to redact. The process
/// inspector reads image path and command line only.
/// </para>
/// </remarks>
public sealed class DiagnosticsRedactor
{
    public const string Mask = "***";

    /// <summary>What stands in for a line the patterns could not finish checking in time
    /// (<see cref="Redact(string)"/>). The line itself is never written.</summary>
    public const string TimedOutLine = "[line removed: it could not be checked for secrets in time]";

    /// <summary>What stands in for a whole <c>hosts.toml</c> the patterns could not finish checking.</summary>
    public const string TimedOutToml = "# config removed: it could not be checked for secrets in time\n";

    private const string PrivateKeyMask = "***PRIVATE KEY REDACTED***";

    /// <summary>A normal line takes microseconds; a second is generous enough that a loaded machine
    /// never drops an ordinary line, and short enough that a pathological one costs little.</summary>
    internal static readonly TimeSpan DefaultMatchTimeout = TimeSpan.FromSeconds(1);

    private static readonly Patterns Shared = new(DefaultMatchTimeout, compiled: true);

    // Words that make a name a secret's name, as a whole word or the end of one (client_secret,
    // accessToken). "pass" alone is a word only when it stands alone or after a separator, so
    // "passed", "bypass" and "compass" are not secrets. Used by the generic name/value pattern below.
    private const string SecretName =
        @"(?:[A-Za-z0-9_.\-]*(?:password|passwd|passphrase|secret[_\-]?key|secret|token|api[_\-]?key|access[_\-]?key|private[_\-]?key|credential|pwd)(?:[_.\-][A-Za-z0-9_.\-]*|[0-9]*)" +
        @"|(?:[A-Za-z0-9]+[_.\-])*pass(?:[_.\-][A-Za-z0-9_.\-]*|[0-9]*))";

    // A value after a name: a quoted string (also as JSON-escaped inside another string), a bracketed
    // list, or one run of characters up to the next space, comma, semicolon, quote or closing bracket.
    private const string Value =
        @"\\""[^""\\]*\\""|""(?:[^""\\]|\\.)*""|'[^']*'|\[[^\]]*\]|[^\s,;""'}\])]+";

    private readonly Patterns _patterns;
    private readonly string[] _literals;

    /// <param name="credential">The live rc credential, or <see langword="null"/> when there is none
    /// (only the pattern layer then applies).</param>
    public DiagnosticsRedactor(RcloneRcCredential? credential)
        : this(credential, Shared)
    {
    }

    /// <summary>For tests that need a different match timeout.</summary>
    internal DiagnosticsRedactor(RcloneRcCredential? credential, TimeSpan matchTimeout)
        : this(credential, new Patterns(matchTimeout, compiled: false))
    {
    }

    private DiagnosticsRedactor(RcloneRcCredential? credential, Patterns patterns)
    {
        _patterns = patterns;
        var literals = new List<string>();
        if (credential is not null)
        {
            var user = credential.UserName;
            var password = credential.Password;

            // Longest first, so "user:password" goes before "password" alone leaves "user:***".
            literals.Add($"{user}:{password}");
            literals.Add(credential.ToBasicAuthHeaderValue());
            literals.Add(password);
            literals.Add(JsonEncodedText.Encode(password).ToString());
            literals.Add(Uri.EscapeDataString(password));

            if (!string.Equals(user, RcloneRcCredential.DefaultUserName, StringComparison.OrdinalIgnoreCase))
            {
                literals.Add(user);
            }
        }

        _literals = literals
            .Where(l => l.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(l => l.Length)
            .ToArray();
    }

    /// <summary>Redacts a whole text, preserving its line endings.</summary>
    public string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var result = new StringBuilder(text.Length);
        var inPem = false;
        var start = 0;
        while (start < text.Length)
        {
            var newline = text.IndexOf('\n', start);
            var end = newline < 0 ? text.Length : newline + 1;

            // Split the terminator off ("\n" or "\r\n") so patterns never see it.
            var contentEnd = newline < 0 ? end : newline;
            if (newline > start && text[newline - 1] == '\r')
            {
                contentEnd = newline - 1;
            }

            var line = text[start..contentEnd];
            var terminator = text[contentEnd..end];

            var redacted = RedactLine(line, ref inPem);
            if (redacted is not null)
            {
                result.Append(redacted).Append(terminator);
            }

            start = end;
        }

        return result.ToString();
    }

    /// <summary>Redacts a text stream line by line, so a multi-day log is never held in memory.
    /// Line endings are written as <see cref="TextWriter.NewLine"/>.</summary>
    public void Redact(TextReader reader, TextWriter writer)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(writer);

        var inPem = false;
        while (reader.ReadLine() is { } line)
        {
            var redacted = RedactLine(line, ref inPem);
            if (redacted is not null)
            {
                writer.WriteLine(redacted);
            }
        }
    }

    /// <summary>
    /// Redacts <c>hosts.toml</c> content. Host names, user names and identity-file paths stay: this
    /// is a personal tool and they are needed to diagnose it. Any assignment whose key looks secret
    /// (pass, password, secret, token, key_material) has its whole value, including a multi-line
    /// one, replaced with <c>***</c>. The general pass then runs over the result, which also masks
    /// secret-looking pairs inside an inline table (<c>auth = { user = "a", password = "b" }</c>).
    /// If a pattern cannot finish in time the whole text is replaced by <see cref="TimedOutToml"/>.
    /// </summary>
    public string RedactToml(string toml)
    {
        ArgumentNullException.ThrowIfNull(toml);

        try
        {
            return RedactTomlCore(toml);
        }
        catch (RegexMatchTimeoutException)
        {
            return TimedOutToml;
        }
    }

    private string RedactTomlCore(string toml)
    {
        var output = new StringBuilder(toml.Length);
        using var reader = new StringReader(toml);
        string? skipUntilDelimiter = null;
        var skipBracketDepth = 0;

        while (reader.ReadLine() is { } line)
        {
            if (skipUntilDelimiter is not null)
            {
                // Inside a multi-line secret value: drop lines until it closes.
                if (line.Contains(skipUntilDelimiter, StringComparison.Ordinal))
                {
                    skipUntilDelimiter = null;
                }

                continue;
            }

            if (skipBracketDepth > 0)
            {
                skipBracketDepth += BracketDelta(line);
                continue;
            }

            var match = _patterns.SecretTomlAssignment.Match(line);
            if (!match.Success)
            {
                output.AppendLine(line);
                continue;
            }

            var value = match.Groups["val"].Value.TrimStart();
            var delimiter = value.StartsWith("\"\"\"", StringComparison.Ordinal) ? "\"\"\""
                : value.StartsWith("'''", StringComparison.Ordinal) ? "'''"
                : null;

            if (delimiter is not null && value.IndexOf(delimiter, delimiter.Length, StringComparison.Ordinal) < 0)
            {
                skipUntilDelimiter = delimiter;
            }
            else if ((value.StartsWith('[') || value.StartsWith('{')) && BracketDelta(value) > 0)
            {
                skipBracketDepth = BracketDelta(value);
            }

            output.Append(match.Groups["lead"].Value)
                .Append(match.Groups["key"].Value)
                .Append(" = \"")
                .Append(Mask)
                .AppendLine("\"");
        }

        return Redact(output.ToString());
    }

    private static int BracketDelta(string text)
    {
        var delta = 0;
        foreach (var c in text)
        {
            if (c is '[' or '{')
            {
                delta++;
            }
            else if (c is ']' or '}')
            {
                delta--;
            }
        }

        return delta;
    }

    /// <summary>Returns the redacted line, <see cref="TimedOutLine"/> when a pattern ran out of time,
    /// or <see langword="null"/> for a line to drop (the inside of a PEM private key block).</summary>
    private string? RedactLine(string line, ref bool inPem)
    {
        if (inPem)
        {
            if (line.Contains("-----END ", StringComparison.Ordinal))
            {
                inPem = false;
            }

            return null;
        }

        var startsPrivateKey = line.Contains("-----BEGIN ", StringComparison.Ordinal)
            && line.Contains("PRIVATE KEY-----", StringComparison.Ordinal);
        try
        {
            return RedactLineCore(line, startsPrivateKey, ref inPem);
        }
        catch (RegexMatchTimeoutException)
        {
            // Fail closed. If the line opened a key block, the lines after it are the key: drop them too.
            if (startsPrivateKey && !line.Contains("-----END ", StringComparison.Ordinal))
            {
                inPem = true;
            }

            return TimedOutLine;
        }
    }

    private string? RedactLineCore(string line, bool startsPrivateKey, ref bool inPem)
    {
        if (startsPrivateKey)
        {
            if (_patterns.InlinePrivateKey.IsMatch(line))
            {
                line = _patterns.InlinePrivateKey.Replace(line, PrivateKeyMask);
            }
            else
            {
                // BEGIN with no END on this line: the key body follows on later lines.
                inPem = true;
                return PrivateKeyMask;
            }
        }

        // Literal values first: "user:password" must be replaced whole before the password alone.
        foreach (var literal in _literals)
        {
            line = line.Replace(literal, Mask, StringComparison.Ordinal);
        }

        line = _patterns.FlagValue.Replace(line, m => $"{m.Groups["flag"].Value}{m.Groups["sep"].Value}{Mask}");
        line = _patterns.EnvAssignment.Replace(line, m => $"{m.Groups["key"].Value}{m.Groups["sep"].Value}{Mask}");
        line = _patterns.BasicAuthHeader.Replace(line, m => $"{m.Groups["key"].Value}{Mask}");
        line = _patterns.Bearer.Replace(line, BearerReplacement);
        line = _patterns.CloudflareAccess.Replace(line, m => $"{m.Groups["key"].Value}{m.Groups["sep"].Value}{Mask}");
        line = _patterns.Jwt.Replace(line, Mask);
        line = _patterns.UrlUserInfo.Replace(line, m => $"{m.Groups["scheme"].Value}{Mask}@");
        line = _patterns.NamedSecret.Replace(line, NamedSecretReplacement);
        return line;
    }

    // "Bearer" followed by a short, purely alphabetic word is English ("Bearer authentication"),
    // not a token. Anything with a digit or punctuation in it, or any long run of letters, is one.
    private static string BearerReplacement(Match match)
    {
        var token = match.Groups["token"].Value.TrimEnd('=');
        var plainWord = token.Length < 16 && token.All(char.IsAsciiLetter);
        return plainWord ? match.Value : $"{match.Groups["lead"].Value}{Mask}";
    }

    // Keeps the name, the separator and the kind of quote, so JSON stays JSON and TOML stays TOML.
    private static string NamedSecretReplacement(Match match)
    {
        var value = match.Groups["val"].Value;
        var masked = value.StartsWith("\\\"", StringComparison.Ordinal) ? "\\\"" + Mask + "\\\""
            : value.StartsWith('"') ? "\"" + Mask + "\""
            : value.StartsWith('\'') ? "'" + Mask + "'"
            : value.StartsWith('[') ? "\"" + Mask + "\""
            : Mask;
        return $"{match.Groups["key"].Value}{match.Groups["sep"].Value}{masked}";
    }

    /// <summary>The compiled patterns, built once with the production timeout and again, interpreted,
    /// for a test that wants a different one. All but one run with
    /// <see cref="RegexOptions.NonBacktracking"/>, which cannot backtrack catastrophically at all; the
    /// private-key one needs a lazy match and relies on the timeout.</summary>
    private sealed class Patterns
    {
        public Patterns(TimeSpan timeout, bool compiled)
        {
            var backtracking = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
                | (compiled ? RegexOptions.Compiled : RegexOptions.None);
            var linear = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;

            // --rc-pass=x, --rc-pass x, --rc-pass "x y", --sftp-key-file-pass=x. A value that itself
            // starts with "--" is the next flag, not a value, so it is not matched (the last
            // alternative is a "-" followed by something other than "-").
            FlagValue = new Regex(
                @"(?<flag>--(?:rc-(?:user|pass|htpasswd)|[a-z0-9-]*(?:pass|password|secret|token|key-pem)))(?<sep>\s*=\s*|\s+)(?<val>""[^""]*""|'[^']*'|[^\s""'-][^\s""']*|-[^\s""'-][^\s""']*)",
                linear, timeout);

            // RCLONE_RC_USER=x, set RCLONE_RC_PASS=x, "RCLONE_RC_PASS": "x".
            EnvAssignment = new Regex(
                @"(?<key>RCLONE_RC_(?:USER|PASS)\w*)(?<sep>[""']?\s*[=:]\s*)(?<val>""[^""]*""|'[^']*'|[^\s,;""']+)",
                linear, timeout);

            BasicAuthHeader = new Regex(
                @"(?<key>Authorization[""']?\s*[:=]\s*[""']?Basic\s+)[A-Za-z0-9+/=_\-]+",
                linear, timeout);

            Bearer = new Regex(
                @"\b(?<lead>Bearer\s+)(?<token>[A-Za-z0-9._~+/\-]+=*)",
                linear, timeout);

            // Every CF-Access-* header (Client-Id, Client-Secret, Jwt-Assertion, Authenticated-User-Email,
            // ...), spelled with hyphens or underscores, and the cookie that carries the same JWT.
            CloudflareAccess = new Regex(
                @"(?<key>\bCF[-_]Access[-_][A-Za-z0-9_\-]*|\bCF_Authorization)(?<sep>[""']?\s*[:=]\s*)(?<val>""[^""]*""|'[^']*'|[^\s,;""']+)",
                linear, timeout);

            // Header.payload.signature, each base64url; the first two parts of a JWT start with "eyJ" ("{" and a quote).
            Jwt = new Regex(
                @"\beyJ[A-Za-z0-9_\-]{4,}\.[A-Za-z0-9_\-]{4,}\.[A-Za-z0-9_\-]*",
                linear, timeout);

            // The user-info of a URL ends at the last "@" before the path, query or fragment, so a
            // password containing "@" is covered, and "user@" with no password is too (it may be a token).
            UrlUserInfo = new Regex(
                @"(?<scheme>[a-z][a-z0-9+.\-]*://)[^/?#\s]*@",
                linear, timeout);

            InlinePrivateKey = new Regex(
                @"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----.*?-----END [A-Z0-9 ]*PRIVATE KEY-----",
                backtracking | RegexOptions.Singleline, timeout);

            // password=x, "client_secret": "x", token: x, and the pairs inside a TOML inline table.
            NamedSecret = new Regex(
                $@"(?<key>\b{SecretName})(?<sep>(?:\\?[""'])?\s*[:=]\s*)(?<val>{Value})",
                linear, timeout);

            // A TOML assignment whose key names a secret. The leading "#" lets a commented-out secret go
            // too: a comment is still text a person would paste into an issue.
            SecretTomlAssignment = new Regex(
                @"^(?<lead>\s*#?\s*)(?<key>[A-Za-z0-9_.\-""']*(?:pass|password|secret|token|credential|key_material)[A-Za-z0-9_.\-""']*)\s*=\s*(?<val>.*)$",
                linear, timeout);
        }

        public Regex FlagValue { get; }

        public Regex EnvAssignment { get; }

        public Regex BasicAuthHeader { get; }

        public Regex Bearer { get; }

        public Regex CloudflareAccess { get; }

        public Regex Jwt { get; }

        public Regex UrlUserInfo { get; }

        public Regex InlinePrivateKey { get; }

        public Regex NamedSecret { get; }

        public Regex SecretTomlAssignment { get; }
    }
}
