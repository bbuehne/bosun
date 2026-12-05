using System.Text;
using Bosun.Configuration;
using Bosun.Remote.Mcp;

namespace Bosun.Tests.Configuration.Independent;

/// <summary>
/// Independent test-author pass for bs-4xw.21: the listener keys in <c>[remote_sessions]</c>
/// (<c>listen_port</c>, <c>tunnel_hostname</c>, <c>access_team_domain</c>, <c>access_audience</c>,
/// <c>allowed_email</c>, <c>service_token_client_id</c>). Written from docs/CONFIG-SCHEMA.md "Remote
/// sessions", its validation list, "Unknown tables and keys", and the ADR-024 bs-4xw.21 addendum.
/// </summary>
/// <remarks>
/// Pure parse / validate / write: no file system, no environment, no network. The identity-file
/// check is always a fake. Every multi-line literal is normalised to LF before parsing.
/// </remarks>
public sealed class RemoteListenerConfigIndependentTests
{
    private const string Email = "sentinel-mailbox-7f3a@example.com";
    private const string ClientId = "0123abcd.access";

    // Keys in the order CONFIG-SCHEMA.md lists them. Values are TOML literals.
    private static Dictionary<string, string> ValidKeys(bool enabled = true) => new()
    {
        ["enabled"] = enabled ? "true" : "false",
        ["development_area"] = "'D:\\dev'",
        ["listen_port"] = "47900",
        ["tunnel_hostname"] = "'bosun.example.com'",
        ["access_team_domain"] = "'yourteam.cloudflareaccess.com'",
        ["access_audience"] = "'aud-tag-0123'",
        ["allowed_email"] = $"'{Email}'",
        ["service_token_client_id"] = $"'{ClientId}'",
    };

    /// <summary>A <c>[remote_sessions]</c> table: the valid keys, with <paramref name="edit"/>
    /// applied (set a value to null to leave the key out).</summary>
    private static string Table(Action<Dictionary<string, string?>>? edit = null, bool enabled = true)
    {
        var keys = ValidKeys(enabled).ToDictionary(kv => kv.Key, kv => (string?)kv.Value);
        edit?.Invoke(keys);
        var sb = new StringBuilder("[remote_sessions]\n");
        foreach (var (key, value) in keys)
        {
            if (value is not null)
            {
                sb.Append(key).Append(" = ").Append(value).Append('\n');
            }
        }

        return sb.ToString();
    }

    /// <summary>A TOML basic string holding exactly <paramref name="value"/>.</summary>
    private static string Str(string value)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in value)
        {
            sb.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ when char.IsControl(c) => $"\\u{(int)c:X4}",
                _ => c.ToString(),
            });
        }

        return sb.Append('"').ToString();
    }

    private static IReadOnlyList<ConfigValidationError> Errors(string toml) =>
        ConfigValidator.Validate(ConfigParser.Parse(toml.ReplaceLineEndings("\n"), "test"), _ => true).Errors;

    private static IReadOnlyList<ConfigValidationError> Errors(RemoteSessionsConfig remote) =>
        ConfigValidator.Validate(
            new BosunConfig { Global = new GlobalConfig(), Hosts = new Dictionary<string, HostConfig>(), RemoteSessions = remote },
            _ => true).Errors;

    private static string[] Rules(IEnumerable<ConfigValidationError> errors) => errors.Select(e => e.Rule).ToArray();

    private static string Describe(IEnumerable<ConfigValidationError> errors) =>
        string.Join("; ", errors.Select(e => $"{e.Rule}: {e.Message}"));

    /// <summary>A complete, valid, enabled table built in code.</summary>
    private static RemoteSessionsConfig ValidRemote() => new()
    {
        Enabled = true,
        DevelopmentArea = @"D:\dev",
        ListenPort = 47900,
        TunnelHostname = "bosun.example.com",
        AccessTeamDomain = "yourteam.cloudflareaccess.com",
        AccessAudience = "aud-tag-0123",
        AllowedEmail = Email,
        ServiceTokenClientId = ClientId,
    };

    private static BosunConfig WithRemote(RemoteSessionsConfig remote) => new()
    {
        Global = new GlobalConfig(),
        Hosts = new Dictionary<string, HostConfig>(),
        RemoteSessions = remote,
    };

    // =====================================================================================
    // Baseline: the documented full table is valid
    // =====================================================================================

    [Fact]
    public void Enabled_FullValidTable_HasNoErrors_AndBindsEveryKeyAsWritten()
    {
        // Guards every negative test below: if the baseline itself fails, they prove nothing.
        // Bug class: a key bound to the wrong property (email into the client id), or a value
        // trimmed / case-changed on the way in ("read as written: no trimming, no case change").
        var config = ConfigParser.Parse(Table(e => e["tunnel_hostname"] = "'Bosun.Example.COM'"), "test");

        Assert.Empty(ConfigValidator.Validate(config, _ => true).Errors);
        var r = config.RemoteSessions;
        Assert.True(r.Enabled);
        Assert.Equal(47900, r.ListenPort);
        Assert.Equal("Bosun.Example.COM", r.TunnelHostname);
        Assert.Equal("yourteam.cloudflareaccess.com", r.AccessTeamDomain);
        Assert.Equal("aud-tag-0123", r.AccessAudience);
        Assert.Equal(Email, r.AllowedEmail);
        Assert.Equal(ClientId, r.ServiceTokenClientId);
    }

    [Fact]
    public void ListenPort_Absent_DefaultsTo47821_WhetherTheTableIsAbsentOrPresent()
    {
        // Bug class: a missing default (0), which the options object would accept as "OS picks a
        // port" -- the listener would bind somewhere cloudflared is not pointed at.
        Assert.Equal(47821, ConfigParser.Parse("", "test").RemoteSessions.ListenPort);
        Assert.Equal(47821, ConfigParser.Parse(Table(e => e["listen_port"] = null), "test").RemoteSessions.ListenPort);
        Assert.Empty(Errors(Table(e => e["listen_port"] = null)));
    }

    // =====================================================================================
    // enabled = false: nothing in the table is checked
    // =====================================================================================

    [Theory]
    [InlineData("listen_port", "0")]
    [InlineData("listen_port", "-1")]
    [InlineData("listen_port", "65536")]
    [InlineData("tunnel_hostname", "'https://bosun.example.com/mcp'")]
    [InlineData("tunnel_hostname", "''")]
    [InlineData("tunnel_hostname", "'   '")]
    [InlineData("tunnel_hostname", "'localhost'")]
    [InlineData("access_team_domain", "'https://yourteam.cloudflareaccess.com'")]
    [InlineData("access_team_domain", "''")]
    [InlineData("access_audience", "''")]
    [InlineData("access_audience", "'  '")]
    [InlineData("allowed_email", "' padded@example.com '")]
    [InlineData("service_token_client_id", "'\tpadded.access'")]
    public void Disabled_AnyInvalidListenerValue_IsNotChecked(string key, string tomlValue)
    {
        // "When enabled = false: nothing in the table is checked" (maintainer decision; CONFIG-SCHEMA
        // validation list). Bug class: a rule that runs regardless of enabled, so a half-finished or
        // stale setup in a switched-off table refuses the whole config -- no mounts, no profiles.
        var errors = Errors(Table(e => e[key] = tomlValue, enabled: false));

        Assert.True(errors.Count == 0, Describe(errors));
    }

    [Fact]
    public void Disabled_EveryListenerValueInvalidAtOnce_AndNoIdentity_IsNotChecked()
    {
        // Same rule, all at once, with neither identity set (the identity rule must also be gated).
        var errors = Errors(Table(e =>
        {
            e["development_area"] = null;
            e["listen_port"] = "0";
            e["tunnel_hostname"] = "'bosun.example.com:443'";
            e["access_team_domain"] = "'   '";
            e["access_audience"] = null;
            e["allowed_email"] = "''";
            e["service_token_client_id"] = null;
        }, enabled: false));

        Assert.True(errors.Count == 0, Describe(errors));
    }

    [Fact]
    public void Disabled_HugeListenPort_DoesNotFailTheLoad()
    {
        // A port so large it is not a 32-bit integer is still "nothing checked" while disabled,
        // but a parse-time rejection is a defensible reading of "listen_port is an integer". This
        // test only pins that the load does not crash with an unhandled non-config exception.
        var text = Table(e => e["listen_port"] = "99999999999", enabled: false);

        var ex = Record.Exception(() => Errors(text));

        Assert.True(ex is null or ConfigParseException, $"Unexpected exception type: {ex}");
    }

    // =====================================================================================
    // enabled = true: required keys
    // =====================================================================================

    [Theory]
    [InlineData("tunnel_hostname", "remote-sessions-tunnel-hostname-required")]
    [InlineData("access_team_domain", "remote-sessions-access-team-domain-required")]
    [InlineData("access_audience", "remote-sessions-access-audience-required")]
    public void Enabled_RequiredKeyAbsent_IsItsRequiredRule(string key, string rule)
    {
        // Bug class: a missing required key passing, or being reported under a different rule
        // (the documented ids are what the log and host editor show).
        var errors = Errors(Table(e => e[key] = null));

        Assert.Contains(rule, Rules(errors));
    }

    public static TheoryData<string, string, string> BlankRequiredValues()
    {
        var data = new TheoryData<string, string, string>();
        var keys = new[]
        {
            ("tunnel_hostname", "remote-sessions-tunnel-hostname-required"),
            ("access_team_domain", "remote-sessions-access-team-domain-required"),
            ("access_audience", "remote-sessions-access-audience-required"),
        };
        foreach (var (key, rule) in keys)
        {
            foreach (var blank in new[] { "", " ", "\t", "  \t  ", "\n" })
            {
                data.Add(key, blank, rule);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(BlankRequiredValues))]
    public void Enabled_RequiredKeyBlank_IsItsRequiredRule(string key, string blank, string rule)
    {
        // "missing or blank" is the same rule. Bug class: an `== ""` / `is null` check that lets a
        // whitespace-only value through (and then the options object, or Cloudflare, rejects it).
        var errors = Errors(Table(e => e[key] = Str(blank)));

        Assert.Contains(rule, Rules(errors));
    }

    // =====================================================================================
    // enabled = true: identity
    // =====================================================================================

    [Theory]
    [InlineData(null, null)]
    [InlineData("''", null)]
    [InlineData(null, "''")]
    [InlineData("''", "''")]
    [InlineData("'   '", "'\t'")]
    [InlineData("\"\\n\"", null)]
    public void Enabled_NeitherIdentityUsable_IsIdentityRequired(string? email, string? clientId)
    {
        // "A blank value counts as not set", and "neither set" is an error. Bug class: a
        // presence check (`!= null`) that counts an empty or blank string as an identity, leaving a
        // listener that admits nobody -- or, worse, one whose blank comparison admits anybody
        // whose token lacks the claim.
        var errors = Errors(Table(e =>
        {
            e["allowed_email"] = email;
            e["service_token_client_id"] = clientId;
        }));

        Assert.Contains("remote-sessions-identity-required", Rules(errors));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Enabled_EitherIdentityAloneIsEnough(bool withEmail, bool withClientId)
    {
        // Bug class: an AND where the spec says OR ("either one alone is enough").
        var errors = Errors(Table(e =>
        {
            e["allowed_email"] = withEmail ? $"'{Email}'" : null;
            e["service_token_client_id"] = withClientId ? $"'{ClientId}'" : null;
        }));

        Assert.True(errors.Count == 0, Describe(errors));
    }

    [Theory]
    [InlineData("allowed_email")]
    [InlineData("service_token_client_id")]
    public void Enabled_OneIdentityBlank_OtherSet_IsValid_AndTheBlankOneIsNotPassedToTheListener(string blankKey)
    {
        // "A blank value counts as not set." The contract is that a config that validates builds
        // options the listener accepts. Bug class: the blank string is copied into the options
        // unchanged; RemoteMcpServerOptions.Validate() refuses a blank (not null) identity, so the
        // config loads and the listener then fails at runtime.
        var config = ConfigParser.Parse(Table(e => e[blankKey] = "'   '"), "test");

        var errors = ConfigValidator.Validate(config, _ => true).Errors;
        var optionErrors = config.RemoteSessions.ToMcpServerOptions().Validate();

        Assert.True(errors.Count == 0, Describe(errors));
        Assert.True(optionErrors.Count == 0, string.Join(" | ", optionErrors));
    }

    [Theory]
    [InlineData(" " + Email)]
    [InlineData(Email + " ")]
    [InlineData(Email + "\t")]
    [InlineData("\n" + Email)]
    [InlineData(Email + "\r\n")]
    public void Enabled_PaddedEmail_IsRejected_NotTrimmed(string padded)
    {
        // "a value with leading or trailing whitespace is an error rather than silently trimmed".
        // Bug class: silent trimming (the file then says something other than what is enforced),
        // or acceptance (the listener compares against a padded value no token ever carries).
        var config = ConfigParser.Parse(Table(e => e["allowed_email"] = Str(padded)), "test");

        var errors = ConfigValidator.Validate(config, _ => true).Errors;

        Assert.Contains("remote-sessions-allowed-email-invalid", Rules(errors));
        Assert.Equal(padded, config.RemoteSessions.AllowedEmail);
    }

    [Theory]
    [InlineData(" " + ClientId)]
    [InlineData(ClientId + " ")]
    [InlineData(ClientId + "\n")]
    public void Enabled_PaddedClientId_IsRejected(string padded)
    {
        var errors = Errors(Table(e => e["service_token_client_id"] = Str(padded)));

        Assert.Contains("remote-sessions-service-token-client-id-invalid", Rules(errors));
    }

    [Fact]
    public void Enabled_PaddedEmail_IsRejected_EvenWhenAValidClientIdIsAlsoSet()
    {
        // Bug class: the padding check runs only on the identity that "counts", so a valid client id
        // excuses a broken email that the listener would still enforce.
        var errors = Errors(Table(e => e["allowed_email"] = Str(Email + " ")));

        Assert.Contains("remote-sessions-allowed-email-invalid", Rules(errors));
    }

    [Fact]
    public void ErrorMessages_NeverEchoTheEmailAddress()
    {
        // Source: the orchestrator's brief for bs-4xw.21 ("error messages that echo the email
        // value"), not CONFIG-SCHEMA.md. Validation messages go to the rolling log and the tray's
        // health detail; the address is personal data. Bug class: a message built as
        // $"'{AllowedEmail}' has whitespace".
        var mailboxPart = Email.Split('@')[0];
        var errors = Errors(Table(e =>
        {
            e["allowed_email"] = Str(" " + Email + " ");
            e["listen_port"] = "0";
            e["tunnel_hostname"] = "'https://bosun.example.com'";
            e["access_audience"] = null;
        }));

        Assert.NotEmpty(errors);
        Assert.All(errors, error => Assert.DoesNotContain(mailboxPart, error.Message, StringComparison.OrdinalIgnoreCase));
    }

    // =====================================================================================
    // enabled = true: listen_port
    // =====================================================================================

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    [InlineData(100000)]
    [InlineData(int.MaxValue)]
    [InlineData(int.MinValue)]
    public void Enabled_ListenPortOutOfRange_IsRejected(int port)
    {
        // "port outside 1..65535 -> error". 0 is the important one: RemoteMcpServerOptions accepts 0
        // as "OS picks a port" (for tests), so a validator that only delegated the port to
        // Validate() would let the listener bind a random port cloudflared cannot find.
        var errors = Errors(Table(e => e["listen_port"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        Assert.Contains("remote-sessions-listen-port-invalid", Rules(errors));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(65535)]
    [InlineData(47821)]
    public void Enabled_ListenPortBoundaries_AreValid(int port)
    {
        // Bug class: off-by-one (`> 0 && < 65535`, or `>= 1024`).
        var errors = Errors(Table(e => e["listen_port"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        Assert.True(errors.Count == 0, Describe(errors));
    }

    [Theory]
    [InlineData("4295015117")]           // 2^32 + 47821: wraps to 47821 if truncated to 32 bits
    [InlineData("4294967297")]           // 2^32 + 1: wraps to 1
    [InlineData("-4294967295")]          // wraps to 1
    [InlineData("9223372036854775807")]  // long.MaxValue: wraps to -1
    public void Enabled_ListenPortBeyond32Bits_IsNeverAcceptedAsAValidPort(string toml)
    {
        // TOML integers are 64-bit. Bug class: an unchecked long -> int conversion, so a typo with
        // extra digits silently becomes a different, in-range port. Either a parse error or a
        // validation error is acceptable; a clean load is not.
        var text = Table(e => e["listen_port"] = toml);

        AssertRejected(text);
    }

    [Theory]
    [InlineData("47821.0")]
    [InlineData("4.7821e4")]
    [InlineData("\"47821\"")]
    [InlineData("'47821'")]
    [InlineData("true")]
    [InlineData("[47821]")]
    [InlineData("inf")]
    [InlineData("nan")]
    public void Enabled_ListenPortNotAnInteger_IsNeverAccepted(string toml)
    {
        // CONFIG-SCHEMA types listen_port as an integer. Bug class: a lenient binder that coerces a
        // string or float, or that silently ignores a wrong-typed value and falls back to the default
        // 47821 -- the user's setting would be dropped with no error. Either a parse error or a
        // validation error is acceptable.
        var text = Table(e => e["listen_port"] = toml);

        AssertRejected(text);
    }

    [Theory]
    [InlineData("0xBACD")]
    [InlineData("47_821")]
    [InlineData("+47821")]
    [InlineData("0o135315")]
    public void Enabled_ListenPortInOtherTomlIntegerSpellings_Binds47821(string toml)
    {
        // These are the same TOML integer. Bug class: a text-level reader of the port.
        var config = ConfigParser.Parse(Table(e => e["listen_port"] = toml), "test");

        Assert.Equal(47821, config.RemoteSessions.ListenPort);
        Assert.Empty(ConfigValidator.Validate(config, _ => true).Errors);
    }

    private static void AssertRejected(string text)
    {
        BosunConfig config;
        try
        {
            config = ConfigParser.Parse(text.ReplaceLineEndings("\n"), "test");
        }
        catch (ConfigParseException)
        {
            return;
        }

        var errors = ConfigValidator.Validate(config, _ => true).Errors;
        Assert.True(
            errors.Count > 0,
            $"Loaded cleanly with ListenPort = {config.RemoteSessions.ListenPort}; it should have been a parse or validation error.");
    }

    // =====================================================================================
    // enabled = true: host names
    // =====================================================================================

    public static TheoryData<string> NotBareHostNames() => new()
    {
        "https://bosun.example.com",
        "http://bosun.example.com",
        "bosun.example.com:443",
        "bosun.example.com/",
        "bosun.example.com/mcp",
        "//bosun.example.com",
        "bosun.example.com.",           // trailing dot (a legal FQDN, but not what Host carries)
        ".bosun.example.com",
        "bosun..example.com",
        "bosun",                        // single label
        "localhost",
        "LOCALHOST",
        "127.0.0.1",
        "10.0.0.5",
        "::1",
        "[::1]",
        "2001:db8::1",
        "bosun_x.example.com",          // underscore
        "-bosun.example.com",
        "bosun-.example.com",
        "bösun.example.com",            // non-ASCII
        "bosun.ex\u0430mple.com",       // Cyrillic 'a' lookalike
        " bosun.example.com",           // read as written: never trimmed
        "bosun.example.com ",
        "bosun.example.com\n",
        "bosun example.com",
        "user@bosun.example.com",
        "bosun.example.com?x=1",
        "bosun.example.com#frag",
        "*.example.com",
        new string('a', 64) + ".example.com", // label longer than 63
    };

    [Theory]
    [MemberData(nameof(NotBareHostNames))]
    public void Enabled_TunnelHostnameNotABareDnsName_IsInvalidRule(string value)
    {
        // "A bare DNS name: no scheme, port or path, not an IP address, not localhost." Pinning Host
        // to a loopback name or IP would defeat the DNS-rebinding check. Bug class: a looser rule at
        // config time than the listener applies (config loads, listener refuses at runtime), or a
        // config that trims what the listener will compare literally.
        var errors = Errors(Table(e => e["tunnel_hostname"] = Str(value)));

        Assert.Contains("remote-sessions-tunnel-hostname-invalid", Rules(errors));
    }

    [Theory]
    [MemberData(nameof(NotBareHostNames))]
    public void Enabled_AccessTeamDomainNotABareDnsName_IsInvalidRule(string value)
    {
        // Same rule for the team domain; the most likely real mistake is pasting the URL
        // ("https://yourteam.cloudflareaccess.com") from the Zero Trust dashboard.
        var errors = Errors(Table(e => e["access_team_domain"] = Str(value)));

        Assert.Contains("remote-sessions-access-team-domain-invalid", Rules(errors));
    }

    [Theory]
    [InlineData("bosun.example.com")]
    [InlineData("a.b")]
    [InlineData("Bosun.Example.COM")]
    [InlineData("xn--bsun-0ra.example.com")] // punycode
    [InlineData("123.example.com")]
    [InlineData("my-tunnel.sub.example.co.uk")]
    public void Enabled_BareDnsNames_AreAcceptedForBothHostKeys(string value)
    {
        // Bug class: an over-strict rule (lowercase only, no digits, no hyphen) that refuses a real
        // tunnel host name.
        var errors = Errors(Table(e =>
        {
            e["tunnel_hostname"] = Str(value);
            e["access_team_domain"] = Str(value);
        }));

        Assert.True(errors.Count == 0, Describe(errors));
    }

    [Theory]
    [MemberData(nameof(NotBareHostNames))]
    [InlineData("bosun.example.com")]
    [InlineData("Bosun.Example.COM")]
    [InlineData("xn--bsun-0ra.example.com")]
    [InlineData("a.b")]
    public void HostNameRule_AgreesWithTheListenersOwnRule(string value)
    {
        // ADR-024 bs-4xw.21 addendum: "The validator reuses the options object's own host-name rule".
        // Bug class: a copied rule that drifts from RemoteMcpServerOptions.IsBareHostName in either
        // direction.
        var configSaysInvalid = Rules(Errors(Table(e => e["tunnel_hostname"] = Str(value))))
            .Any(r => r.StartsWith("remote-sessions-tunnel-hostname-", StringComparison.Ordinal));

        Assert.Equal(!RemoteMcpServerOptions.IsBareHostName(value, out _), configSaysInvalid);
    }

    // =====================================================================================
    // The contract: a config that validates always builds options the listener accepts
    // =====================================================================================

    public static IEnumerable<object[]> ContractCorpus()
    {
        var hosts = new[] { "bosun.example.com", "", " ", "https://x.example.com", "x.example.com.", "localhost", "a.b", " a.example.com", "x_y.example.com" };
        var audiences = new[] { "aud", "", " ", "\t", " aud ", "a\"b\\c" };
        var identities = new string?[] { null, "", " ", Email, " " + Email, Email + "\n", "x" };
        var ports = new[] { 0, 1, 47821, 65535, 65536, -1 };

        foreach (var h in hosts)
        {
            yield return [ValidRemote() with { TunnelHostname = h }];
            yield return [ValidRemote() with { AccessTeamDomain = h }];
        }

        yield return [ValidRemote() with { TunnelHostname = null }];
        yield return [ValidRemote() with { AccessTeamDomain = null }];
        yield return [ValidRemote() with { AccessAudience = null }];

        foreach (var a in audiences)
        {
            yield return [ValidRemote() with { AccessAudience = a }];
        }

        foreach (var e in identities)
        {
            foreach (var c in identities)
            {
                yield return [ValidRemote() with { AllowedEmail = e, ServiceTokenClientId = c }];
            }
        }

        foreach (var p in ports)
        {
            yield return [ValidRemote() with { ListenPort = p }];
        }
    }

    [Theory]
    [MemberData(nameof(ContractCorpus))]
    public void ValidConfig_AlwaysBuildsOptionsTheListenerAccepts(RemoteSessionsConfig remote)
    {
        // CONFIG-SCHEMA: "a config that validates always yields options the listener accepts."
        // Bug class: any gap between the config rules and RemoteMcpServerOptions.Validate() that
        // lets a file load and then leaves the listener refusing to start.
        var errors = Errors(remote);
        if (errors.Count > 0)
        {
            return; // rejected configs are covered by the rule-specific tests
        }

        var optionErrors = remote.ToMcpServerOptions().Validate();
        Assert.True(optionErrors.Count == 0, string.Join(" | ", optionErrors));
    }

    [Fact]
    public void Options_CarryEveryValueAsWritten()
    {
        // Bug class: the builder swaps the two identity fields, trims, lowercases, or drops the
        // port, so the listener enforces something other than the file.
        var options = (ValidRemote() with { TunnelHostname = "Bosun.Example.COM", ListenPort = 51234 }).ToMcpServerOptions();

        Assert.Equal(51234, options.Port);
        Assert.Equal("Bosun.Example.COM", options.TunnelHostname);
        Assert.Equal("yourteam.cloudflareaccess.com", options.AccessTeamDomain);
        Assert.Equal("aud-tag-0123", options.AccessAudience);
        Assert.Equal(Email, options.AllowedEmail);
        Assert.Equal(ClientId, options.AllowedServiceTokenClientId);
    }

    [Fact]
    public void Enabled_EverythingWrong_ReportsEveryRule_NotJustTheFirst()
    {
        // "returning every rule violation found". Bug class: an early return after the first
        // [remote_sessions] error, so the user fixes one key per restart.
        var errors = Errors(Table(e =>
        {
            e["development_area"] = null;
            e["listen_port"] = "0";
            e["tunnel_hostname"] = null;
            e["access_team_domain"] = "''";
            e["access_audience"] = "' '";
            e["allowed_email"] = null;
            e["service_token_client_id"] = null;
        }));

        var rules = Rules(errors);
        Assert.Contains("remote-sessions-development-area-required", rules);
        Assert.Contains("remote-sessions-listen-port-invalid", rules);
        Assert.Contains("remote-sessions-tunnel-hostname-required", rules);
        Assert.Contains("remote-sessions-access-team-domain-required", rules);
        Assert.Contains("remote-sessions-access-audience-required", rules);
        Assert.Contains("remote-sessions-identity-required", rules);
    }

    // =====================================================================================
    // TOML spellings bind identically
    // =====================================================================================

    [Fact]
    public void EquivalentTomlSpellings_OfTheListenerKeys_BindIdentically()
    {
        // Bug class: binding that depends on the header form rather than the TOML data model.
        var expected = ConfigParser.Parse(Table(), "test").RemoteSessions;

        var inline = "remote_sessions = { enabled = true, development_area = 'D:\\dev', listen_port = 47900, " +
                     "tunnel_hostname = 'bosun.example.com', access_team_domain = 'yourteam.cloudflareaccess.com', " +
                     $"access_audience = 'aud-tag-0123', allowed_email = '{Email}', service_token_client_id = '{ClientId}' }}\n";
        var dotted = string.Join('\n', ValidKeys().Select(kv => $"remote_sessions.{kv.Key} = {kv.Value}")) + "\n";
        var basic = """
            [remote_sessions]
            enabled = true
            development_area = "D:\\dev"
            listen_port = 47900
            tunnel_hostname = "bosun.example.com"
            access_team_domain = "yourteam.cloudflareaccess.com"
            access_audience = "aud-tag-0123"
            allowed_email = "sentinel-mailbox-7f3a@example.com"
            service_token_client_id = "0123abcd.access"
            """.ReplaceLineEndings("\n") + "\n";
        var multiLineLiteral = """
            [remote_sessions]
            enabled = true
            development_area = '''D:\dev'''
            listen_port = 47900
            tunnel_hostname = '''bosun.example.com'''
            access_team_domain = '''yourteam.cloudflareaccess.com'''
            access_audience = '''aud-tag-0123'''
            allowed_email = '''sentinel-mailbox-7f3a@example.com'''
            service_token_client_id = '''0123abcd.access'''
            """.ReplaceLineEndings("\n") + "\n";

        Assert.Equal(expected, ConfigParser.Parse(inline, "inline").RemoteSessions);
        Assert.Equal(expected, ConfigParser.Parse(dotted, "dotted").RemoteSessions);
        Assert.Equal(expected, ConfigParser.Parse(basic, "basic").RemoteSessions);
        Assert.Equal(expected, ConfigParser.Parse(multiLineLiteral, "multi-line literal").RemoteSessions);
    }

    [Fact]
    public void MultiLineBasicString_WithLineEndingBackslash_IsTheSameValue()
    {
        // TOML's line-ending backslash trims the newline and leading whitespace of the next line.
        // Bug class: a binder that sees raw text and so keeps the newline, which the padding rule
        // would then (correctly) reject -- a valid file refused.
        var text = Table(e => e["allowed_email"] = "\"\"\"sentinel-mailbox-7f3a@\\\n    example.com\"\"\"");

        var config = ConfigParser.Parse(text, "test");

        Assert.Equal(Email, config.RemoteSessions.AllowedEmail);
        Assert.Empty(ConfigValidator.Validate(config, _ => true).Errors);
    }

    // =====================================================================================
    // Unknown keys
    // =====================================================================================

    [Fact]
    public void EveryDocumentedKey_IsKnown()
    {
        // CONFIG-SCHEMA "Unknown tables and keys": an unknown key raises config.unknown-keys and
        // BLOCKS host-editor saves. Bug class: a new key bound by the parser but missing from the
        // known-key list, so merely configuring the listener locks the host editor.
        var unknown = UnknownConfigKeyFinder.Find(Table(), "test");

        Assert.Empty(unknown);
    }

    [Theory]
    [InlineData("listen_prot")]
    [InlineData("Listen_Port")]
    [InlineData("allowed_emails")]
    [InlineData("tunnel_host")]
    [InlineData("access_aud")]
    [InlineData("service_token_client_secret")]
    public void NearMissKey_IsReportedUnknown_AtItsDottedPath(string key)
    {
        // Bug class: [remote_sessions] treated as an open table, so a misspelt key is silently
        // ignored (and, for an identity key, the user thinks they configured an identity).
        var unknown = UnknownConfigKeyFinder.Find(Table() + key + " = 'x'\n", "test");

        Assert.Contains(unknown, u => u.Path == "remote_sessions." + key);
    }

    // =====================================================================================
    // Write-back through HostConfigTomlWriter
    // =====================================================================================

    public static TheoryData<RemoteSessionsConfig> RoundTripCases() => new()
    {
        ValidRemote(),
        ValidRemote() with { Enabled = false },
        ValidRemote() with { ListenPort = 47821 },
        ValidRemote() with { AllowedEmail = null },
        ValidRemote() with { ServiceTokenClientId = null },
        ValidRemote() with { AllowedEmail = "", ServiceTokenClientId = ClientId },
        ValidRemote() with { AllowedEmail = Email, ServiceTokenClientId = "   " },
        ValidRemote() with { TunnelHostname = "Bosun.Example.COM" },
        ValidRemote() with { AccessAudience = "aud \"quoted\" \\ back\\slash # not-a-comment 'single'" },
        ValidRemote() with { AllowedEmail = "o'brien+tag@example.com" },
        ValidRemote() with { AccessAudience = "auds-\u00E9\u9805\u76EE" },
        // Disabled tables may carry anything; all of it must survive.
        new RemoteSessionsConfig
        {
            Enabled = false,
            DevelopmentArea = null,
            ListenPort = 0,
            TunnelHostname = "https://bosun.example.com:443/mcp",
            AccessTeamDomain = "",
            AccessAudience = "   ",
            AllowedEmail = " padded@example.com\t",
            ServiceTokenClientId = "line\nbreak",
        },
        new RemoteSessionsConfig { Enabled = false, ListenPort = -5 },
        new RemoteSessionsConfig { Enabled = false, ListenPort = 70000 },
        new RemoteSessionsConfig { Enabled = false, ListenPort = 65535 },
        new RemoteSessionsConfig(),
    };

    [Theory]
    [MemberData(nameof(RoundTripCases))]
    public void WriteThenParse_ReproducesTheTableExactly(RemoteSessionsConfig remote)
    {
        // ADR-019: Bosun is the sole writer, so any loss here happens the first time the user saves a
        // host. Bug class: a key the writer forgets, a value it escapes so TOML cannot re-read it, a
        // blank written as absent (or absent as blank), an out-of-range port clamped or dropped, or
        // keys skipped because enabled = false ("All of them are written while enabled = false").
        var text = HostConfigTomlWriter.Write(WithRemote(remote));

        var reparsed = ConfigParser.Parse(text, "round-trip").RemoteSessions;

        Assert.Equal(remote, reparsed);
    }

    [Theory]
    [MemberData(nameof(RoundTripCases))]
    public void Write_IsAFixedPoint_AcrossRepeatedSaves(RemoteSessionsConfig remote)
    {
        // Each host edit is a full rewrite. Bug class: drift that compounds per save (double
        // escaping, a default re-materialised on the second pass).
        var first = HostConfigTomlWriter.Write(WithRemote(remote));
        var second = HostConfigTomlWriter.Write(ConfigParser.Parse(first, "first"));
        var third = HostConfigTomlWriter.Write(ConfigParser.Parse(second, "second"));

        Assert.Equal(first, second);
        Assert.Equal(second, third);
    }

    [Theory]
    [MemberData(nameof(RoundTripCases))]
    public void Write_ProducesNoUnknownKeys(RemoteSessionsConfig remote)
    {
        // Bug class: the writer emits the remote keys under the wrong header (after a host subtable,
        // so they bind into the host), or spells a key differently from the parser. Either makes
        // the file Bosun itself wrote block the next host-editor save.
        var text = HostConfigTomlWriter.Write(WithRemote(remote));

        Assert.Empty(UnknownConfigKeyFinder.Find(text, "written"));
    }

    [Fact]
    public void ListenPort_Default_IsOmittedOnWrite_NonDefaultIsWritten()
    {
        // CONFIG-SCHEMA "Round trip": listen_port "is written back only when it is not 47821".
        var defaultText = HostConfigTomlWriter.Write(WithRemote(ValidRemote() with { ListenPort = 47821 }));
        var customText = HostConfigTomlWriter.Write(WithRemote(ValidRemote() with { ListenPort = 51234 }));
        var disabledCustomText = HostConfigTomlWriter.Write(WithRemote(ValidRemote() with { Enabled = false, ListenPort = 51234 }));

        Assert.DoesNotContain("listen_port", defaultText, StringComparison.Ordinal);
        Assert.Contains("listen_port", customText, StringComparison.Ordinal);
        Assert.Contains("51234", customText, StringComparison.Ordinal);
        Assert.Contains("51234", disabledCustomText, StringComparison.Ordinal);
    }

    [Fact]
    public void AbsentStrings_AreLeftOut_BlankStrings_AreKept()
    {
        // "The string keys are written back when set, exactly as written, and left out when absent
        // (a blank string stays a blank string)."
        var absent = HostConfigTomlWriter.Write(WithRemote(new RemoteSessionsConfig { Enabled = false }));
        var blank = HostConfigTomlWriter.Write(WithRemote(new RemoteSessionsConfig { Enabled = false, AllowedEmail = "", ServiceTokenClientId = "" }));

        foreach (var key in new[] { "tunnel_hostname", "access_team_domain", "access_audience", "allowed_email", "service_token_client_id" })
        {
            Assert.DoesNotContain(key, absent, StringComparison.Ordinal);
        }

        var reparsed = ConfigParser.Parse(blank, "blank").RemoteSessions;
        Assert.Equal("", reparsed.AllowedEmail);
        Assert.Equal("", reparsed.ServiceTokenClientId);
    }

    /// <summary>Non-default [global] and [claude_sessions] plus two hosts, each with subtables, so a
    /// writer that places [remote_sessions] keys under the wrong header has something to corrupt.</summary>
    private const string RichBody = """
        [global]
        rclone_rc_port          = 5599
        failures_before_unmount = 4
        backoff_seconds         = [3, 9, 27]

        [claude_sessions]
        enabled = true

        [hosts.nas]
        display_name  = "NAS"
        hostname      = "nas.example.internal"
        port          = 2222
        user          = "someuser"
        identity_file = "~/.ssh/id_ed25519"

          [hosts.nas.mount]
          mode           = "persistent"
          drive          = "N:"
          remote_path    = "/volume1/share"
          vfs_cache_mode = "full"

          [hosts.nas.session]
          tmux         = true
          tmux_session = "work"

          [hosts.nas.probe]
          interval_seconds = 60
          deep_probe       = true

        [hosts.jump]
        display_name  = "Jump"
        hostname      = "jump.example.com"
        port          = 22
        user          = "someuser"
        identity_file = "~/.ssh/id_ed25519"

          [hosts.jump.mount]
          mode = "none"

          [hosts.jump.probe]
          interval_seconds = 0
          deep_probe       = false
        """;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HostEditRewrite_LeavesTheRemoteTableEqual_AndTheRestUntouched(bool tableFirst)
    {
        // The listener restarts only when the [remote_sessions] table changes, and "a host edit that
        // leaves the table alone does nothing to it". A host edit reloads the file Bosun just wrote,
        // so the table parsed from that file must EQUAL the table before the edit. Bug class: any
        // field that changes meaning on rewrite (explicit 47821 dropped and re-read as something else,
        // blank email dropped to null) restarts the listener -- or silently re-configures it -- on
        // every unrelated host save. Also checks the remote keys do not leak into a host.
        var remote = Table(e =>
        {
            e["listen_port"] = "47821"; // explicit default: written back as absent
            e["service_token_client_id"] = "''";
        });
        var body = RichBody.ReplaceLineEndings("\n");
        var original = ConfigParser.Parse(tableFirst ? remote + "\n" + body + "\n" : body + "\n\n" + remote, "original");
        var edited = original with
        {
            Hosts = new Dictionary<string, HostConfig>(original.Hosts)
            {
                ["jump"] = original.Hosts["jump"] with { DisplayName = "Jump edited" },
            },
        };

        var written = HostConfigTomlWriter.Write(edited);
        var reloaded = ConfigParser.Parse(written, "reloaded");

        Assert.Equal(original.RemoteSessions, reloaded.RemoteSessions);
        Assert.Empty(UnknownConfigKeyFinder.Find(written, "written"));
        Assert.Equal("Jump edited", reloaded.Hosts["jump"].DisplayName);
        Assert.Equal(original.Hosts["nas"].Mount, reloaded.Hosts["nas"].Mount);
        Assert.Equal(original.Hosts["nas"].Session, reloaded.Hosts["nas"].Session);
        Assert.Equal(original.Hosts["nas"].Probe, reloaded.Hosts["nas"].Probe);
        Assert.Equal(original.Global.BackoffSeconds, reloaded.Global.BackoffSeconds);
        Assert.Equal(original.Global.RcloneRcPort, reloaded.Global.RcloneRcPort);
        Assert.True(reloaded.ClaudeSessions.Enabled);
        Assert.Empty(ConfigValidator.Validate(reloaded, _ => true).Errors);
    }
}
