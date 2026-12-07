using Bosun.Configuration;

namespace Bosun.Tests.Configuration;

/// <summary>
/// bs-4xw.21 / ADR-024: the <c>[remote_sessions]</c> keys that configure the MCP listener
/// (<c>listen_port</c>, <c>tunnel_hostname</c>, <c>access_team_domain</c>, <c>access_audience</c>,
/// <c>allowed_email</c>, <c>service_token_client_id</c>): binding, validation (only while enabled, one rule
/// id per problem, equivalent to the listener's own options check), and the writer round trip.
/// Pure text and records in, nothing out: no socket, no file, no real environment.
/// </summary>
public sealed class RemoteListenerConfigTests
{
    private const string Hostname = "bosun.example.com";
    private const string TeamDomain = "yourteam.cloudflareaccess.com";

    private static readonly Func<string, bool> AlwaysExists = _ => true;

    private static RemoteSessionsConfig ValidEnabled() => new()
    {
        Enabled = true,
        DevelopmentArea = @"C:\Development",
        TunnelHostname = Hostname,
        AccessTeamDomain = TeamDomain,
        AccessAudience = "aud-tag",
        AllowedEmail = "you@example.com",
    };

    private static BosunConfig Wrap(RemoteSessionsConfig remote) => new()
    {
        Global = new GlobalConfig(),
        Hosts = new Dictionary<string, HostConfig>(),
        RemoteSessions = remote,
    };

    private static IReadOnlyList<string> Rules(RemoteSessionsConfig remote) =>
        ConfigValidator.Validate(Wrap(remote), AlwaysExists).Errors.Select(e => e.Rule).ToArray();

    // Multi-line literals carry CRLF on a CRLF checkout; TOML text built from them is normalised so a
    // test never depends on the checkout's line endings.
    private static string Lf(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    // -- binding ----------------------------------------------------------------------------------

    [Fact]
    public void Parse_NoListenerKeys_GivesTheDefaultPortAndNoStrings()
    {
        var remote = ConfigParser.Parse("[remote_sessions]\nenabled = false\n").RemoteSessions;

        Assert.Equal(47821, remote.ListenPort);
        Assert.Equal(RemoteSessionsConfig.DefaultListenPort, remote.ListenPort);
        Assert.Null(remote.TunnelHostname);
        Assert.Null(remote.AccessTeamDomain);
        Assert.Null(remote.AccessAudience);
        Assert.Null(remote.AllowedEmail);
        Assert.Null(remote.ServiceTokenClientId);
    }

    [Fact]
    public void Parse_EveryListenerKey_BindsAsWritten()
    {
        var toml = Lf("""
            [remote_sessions]
            enabled                 = true
            development_area        = 'C:\Development'
            listen_port             = 50123
            tunnel_hostname         = "bosun.example.com"
            access_team_domain      = "yourteam.cloudflareaccess.com"
            access_audience         = "aud-tag"
            allowed_email           = "you@example.com"
            service_token_client_id = "client-id.access"
            """);

        var remote = ConfigParser.Parse(toml).RemoteSessions;

        Assert.Equal(50123, remote.ListenPort);
        Assert.Equal(Hostname, remote.TunnelHostname);
        Assert.Equal(TeamDomain, remote.AccessTeamDomain);
        Assert.Equal("aud-tag", remote.AccessAudience);
        Assert.Equal("you@example.com", remote.AllowedEmail);
        Assert.Equal("client-id.access", remote.ServiceTokenClientId);
    }

    [Theory]
    [InlineData("listen_port = \"47821\"")]
    [InlineData("listen_port = 47821.5")]
    [InlineData("tunnel_hostname = 5")]
    [InlineData("allowed_email = true")]
    public void Parse_WrongTypeForAListenerKey_IsAParseError(string line)
    {
        Assert.Throws<ConfigParseException>(() => ConfigParser.Parse($"[remote_sessions]\n{line}\n"));
    }

    // -- validation: only while enabled -----------------------------------------------------------

    [Fact]
    public void Validate_EnabledWithEverythingSet_IsValid()
    {
        Assert.Empty(Rules(ValidEnabled()));
    }

    [Fact]
    public void Validate_EnabledWithBothIdentities_IsValid()
    {
        Assert.Empty(Rules(ValidEnabled() with { ServiceTokenClientId = "client-id.access" }));
    }

    [Fact]
    public void Validate_EnabledWithServiceTokenOnly_IsValid()
    {
        Assert.Empty(Rules(ValidEnabled() with { AllowedEmail = null, ServiceTokenClientId = "client-id.access" }));
    }

    [Fact]
    public void Validate_Disabled_ChecksNoListenerKey_EvenWithGarbage()
    {
        var garbage = new RemoteSessionsConfig
        {
            Enabled = false,
            ListenPort = 0,
            TunnelHostname = "http://nope/",
            AccessTeamDomain = "127.0.0.1",
            AccessAudience = "",
            AllowedEmail = "  ",
            ServiceTokenClientId = " padded ",
        };

        Assert.Empty(Rules(garbage));
        Assert.Empty(Rules(new RemoteSessionsConfig { Enabled = false }));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    [InlineData(int.MaxValue)]
    public void Validate_EnabledWithPortOutOfRange_IsRejected(int port)
    {
        Assert.Equal(
            ["remote-sessions-listen-port-invalid"],
            Rules(ValidEnabled() with { ListenPort = port }));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(47821)]
    [InlineData(65535)]
    public void Validate_EnabledWithPortInRange_IsValid(int port)
    {
        Assert.Empty(Rules(ValidEnabled() with { ListenPort = port }));
    }

    // bs-4xw.22: rcd starts first and holds global.rclone_rc_port.
    [Fact]
    public void Validate_EnabledWithListenPortEqualToRcloneRcPort_IsRejected()
    {
        var config = Wrap(ValidEnabled() with { ListenPort = 6000 }) with { Global = new GlobalConfig { RcloneRcPort = 6000 } };

        var errors = ConfigValidator.Validate(config, AlwaysExists).Errors;

        var error = Assert.Single(errors);
        Assert.Equal("remote-sessions-listen-port-clashes-rclone", error.Rule);
        Assert.Contains("remote_sessions.listen_port 6000", error.Message, StringComparison.Ordinal);
        Assert.Contains("global.rclone_rc_port", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_EnabledWithListenPortSetToTheDefaultRcloneRcPort_IsRejected()
    {
        Assert.Equal(
            ["remote-sessions-listen-port-clashes-rclone"],
            Rules(ValidEnabled() with { ListenPort = GlobalConfig.DefaultRcloneRcPort }));
    }

    [Fact]
    public void Validate_DisabledWithListenPortEqualToRcloneRcPort_IsNotChecked()
    {
        Assert.Empty(Rules(new RemoteSessionsConfig { Enabled = false, ListenPort = GlobalConfig.DefaultRcloneRcPort }));
    }

    [Fact]
    public void Validate_EnabledWithListenPortNextToRcloneRcPort_IsValid()
    {
        Assert.Empty(Rules(ValidEnabled() with { ListenPort = GlobalConfig.DefaultRcloneRcPort + 1 }));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_EnabledWithBlankTunnelHostname_IsRequired(string? value)
    {
        Assert.Equal(
            ["remote-sessions-tunnel-hostname-required"],
            Rules(ValidEnabled() with { TunnelHostname = value }));
    }

    [Theory]
    [InlineData("https://bosun.example.com")]
    [InlineData("bosun.example.com:443")]
    [InlineData("bosun.example.com/mcp")]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("nodots")]
    [InlineData(" bosun.example.com")]
    [InlineData("bosun.example.com.")]
    [InlineData("bosun_x.example.com")]
    public void Validate_EnabledWithMalformedTunnelHostname_IsRejected(string value)
    {
        Assert.Equal(
            ["remote-sessions-tunnel-hostname-invalid"],
            Rules(ValidEnabled() with { TunnelHostname = value }));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("\t")]
    public void Validate_EnabledWithBlankTeamDomain_IsRequired(string? value)
    {
        Assert.Equal(
            ["remote-sessions-access-team-domain-required"],
            Rules(ValidEnabled() with { AccessTeamDomain = value }));
    }

    [Theory]
    [InlineData("https://yourteam.cloudflareaccess.com")]
    [InlineData("yourteam.cloudflareaccess.com/cdn-cgi")]
    [InlineData("10.0.0.1")]
    public void Validate_EnabledWithMalformedTeamDomain_IsRejected(string value)
    {
        Assert.Equal(
            ["remote-sessions-access-team-domain-invalid"],
            Rules(ValidEnabled() with { AccessTeamDomain = value }));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void Validate_EnabledWithBlankAudience_IsRequired(string? value)
    {
        Assert.Equal(
            ["remote-sessions-access-audience-required"],
            Rules(ValidEnabled() with { AccessAudience = value }));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("  ", null)]
    [InlineData(null, "\t")]
    public void Validate_EnabledWithNeitherIdentity_IsRejected(string? email, string? clientId)
    {
        Assert.Equal(
            ["remote-sessions-identity-required"],
            Rules(ValidEnabled() with { AllowedEmail = email, ServiceTokenClientId = clientId }));
    }

    [Fact]
    public void Validate_EnabledWithABlankEmailButAServiceToken_IsValid_BlankCountsAsNotSet()
    {
        Assert.Empty(Rules(ValidEnabled() with { AllowedEmail = "", ServiceTokenClientId = "client-id.access" }));
    }

    [Theory]
    [InlineData(" you@example.com")]
    [InlineData("you@example.com ")]
    public void Validate_EnabledWithPaddedEmail_IsRejected(string email)
    {
        Assert.Equal(
            ["remote-sessions-allowed-email-invalid"],
            Rules(ValidEnabled() with { AllowedEmail = email }));
    }

    [Theory]
    [InlineData(" client-id.access")]
    [InlineData("client-id.access\t")]
    public void Validate_EnabledWithPaddedServiceTokenClientId_IsRejected(string clientId)
    {
        Assert.Equal(
            ["remote-sessions-service-token-client-id-invalid"],
            Rules(ValidEnabled() with { ServiceTokenClientId = clientId }));
    }

    [Fact]
    public void Validate_EnabledWithEverythingMissing_ReportsEachProblem_NotJustTheFirst()
    {
        var rules = Rules(new RemoteSessionsConfig { Enabled = true });

        Assert.Equal(
            [
                "remote-sessions-development-area-required",
                "remote-sessions-tunnel-hostname-required",
                "remote-sessions-access-team-domain-required",
                "remote-sessions-access-audience-required",
                "remote-sessions-identity-required",
            ],
            rules);
    }

    [Fact]
    public void Validate_ErrorMessagesNameTheConfigKey_AndNeverEchoTheEmail()
    {
        var result = ConfigValidator.Validate(
            Wrap(ValidEnabled() with { AllowedEmail = " secret@example.com ", ListenPort = 0, TunnelHostname = "" }),
            AlwaysExists);

        Assert.Contains(result.Errors, e => e.Message.Contains("remote_sessions.listen_port", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Message.Contains("remote_sessions.tunnel_hostname", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Message.Contains("remote_sessions.allowed_email", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Errors, e => e.Message.Contains("secret@example.com", StringComparison.Ordinal));
    }

    // -- the validator and the listener's own options check agree ---------------------------------

    public static TheoryData<int, string?, string?, string?, string?, string?> OptionCombinations()
    {
        var ports = new[] { 0, 1, 47821, 65535, 65536 };
        var hosts = new string?[] { null, "", Hostname, "https://x.example.com", "127.0.0.1", "a.b" };
        var audiences = new string?[] { null, "", "aud" };
        var emails = new string?[] { null, "", "you@example.com", " you@example.com" };
        var clients = new string?[] { null, "", "cid.access", "cid.access " };
        var data = new TheoryData<int, string?, string?, string?, string?, string?>();
        foreach (var port in ports)
        {
            foreach (var host in hosts)
            {
                foreach (var audience in audiences)
                {
                    foreach (var email in emails)
                    {
                        foreach (var client in clients)
                        {
                            data.Add(port, host, TeamDomain, audience, email, client);
                        }
                    }
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(OptionCombinations))]
    public void AConfigThatValidates_AlwaysBuildsOptionsTheListenerAccepts(
        int port, string? host, string? team, string? audience, string? email, string? clientId)
    {
        // Bug class: the config rules drift from RemoteMcpServerOptions.Validate(), leaving a config
        // Bosun accepts but the server refuses to start on.
        var remote = new RemoteSessionsConfig
        {
            Enabled = true,
            DevelopmentArea = @"C:\Development",
            ListenPort = port,
            TunnelHostname = host,
            AccessTeamDomain = team,
            AccessAudience = audience,
            AllowedEmail = email,
            ServiceTokenClientId = clientId,
        };

        var configValid = !Rules(remote).Any();
        var optionProblems = remote.ToMcpServerOptions().Validate();
        // The options accept port 0 (an OS-chosen port, for tests); Bosun's config does not.
        var optionsValid = optionProblems.Count == 0 && port != 0;

        Assert.Equal(optionsValid, configValid);
        if (configValid)
        {
            Assert.Empty(optionProblems);
        }
    }

    [Fact]
    public void ToMcpServerOptions_PassesTheValuesThrough_AndTurnsBlankIdentitiesIntoNull()
    {
        var options = (ValidEnabled() with { ListenPort = 50123, AllowedEmail = " ", ServiceTokenClientId = "cid.access" })
            .ToMcpServerOptions();

        Assert.Equal(50123, options.Port);
        Assert.Equal(Hostname, options.TunnelHostname);
        Assert.Equal(TeamDomain, options.AccessTeamDomain);
        Assert.Equal("aud-tag", options.AccessAudience);
        Assert.Null(options.AllowedEmail);
        Assert.Equal("cid.access", options.AllowedServiceTokenClientId);
    }

    // -- the writer round trip --------------------------------------------------------------------

    private static RemoteSessionsConfig RoundTrip(RemoteSessionsConfig remote)
    {
        var text = HostConfigTomlWriter.Write(Wrap(remote));
        return ConfigParser.Parse(text, "round-trip").RemoteSessions;
    }

    [Fact]
    public void Write_EveryKeySet_RoundTripsLiterally()
    {
        var original = ValidEnabled() with { ListenPort = 50123, ServiceTokenClientId = "client-id.access" };

        Assert.Equal(original, RoundTrip(original));
    }

    [Fact]
    public void Write_AbsentKeys_StayAbsent_AndTheDefaultPortIsNotWritten()
    {
        var text = HostConfigTomlWriter.Write(Wrap(new RemoteSessionsConfig { Enabled = false }));

        Assert.DoesNotContain("listen_port", text, StringComparison.Ordinal);
        Assert.DoesNotContain("tunnel_hostname", text, StringComparison.Ordinal);
        Assert.DoesNotContain("access_team_domain", text, StringComparison.Ordinal);
        Assert.DoesNotContain("access_audience", text, StringComparison.Ordinal);
        Assert.DoesNotContain("allowed_email", text, StringComparison.Ordinal);
        Assert.DoesNotContain("service_token_client_id", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Write_NonDefaultPort_IsWritten_AndAnExplicitDefaultPortParsesButIsNotWrittenBack()
    {
        var nonDefault = HostConfigTomlWriter.Write(Wrap(new RemoteSessionsConfig { ListenPort = 50123 }));
        Assert.Contains("listen_port = 50123", nonDefault, StringComparison.Ordinal);

        var explicitDefault = ConfigParser.Parse("[remote_sessions]\nlisten_port = 47821\n");
        Assert.Equal(47821, explicitDefault.RemoteSessions.ListenPort);
        var rewritten = HostConfigTomlWriter.Write(explicitDefault);
        Assert.DoesNotContain("listen_port", rewritten, StringComparison.Ordinal);
        Assert.Equal(explicitDefault.RemoteSessions, ConfigParser.Parse(rewritten).RemoteSessions);
    }

    [Fact]
    public void Write_BlankStringsAndDisabledTable_KeepWhatTheUserWrote()
    {
        // A blank value is a value, not an absent key: it round-trips as a blank string. Values are also
        // kept while the feature is switched off.
        var original = new RemoteSessionsConfig
        {
            Enabled = false,
            TunnelHostname = "",
            AccessTeamDomain = TeamDomain,
            AllowedEmail = " ",
        };

        var reparsed = RoundTrip(original);

        Assert.Equal(original, reparsed);
        Assert.Equal("", reparsed.TunnelHostname);
        Assert.Null(reparsed.AccessAudience);
    }

    [Fact]
    public void Write_ValuesNeedingEscapes_RoundTrip()
    {
        var original = ValidEnabled() with { AccessAudience = "a\"b\\c", AllowedEmail = "o'brien@example.com" };

        Assert.Equal(original, RoundTrip(original));
    }

    [Fact]
    public void Write_IsAFixedPoint()
    {
        var first = HostConfigTomlWriter.Write(Wrap(ValidEnabled() with { ListenPort = 50123, ServiceTokenClientId = "cid" }));
        var second = HostConfigTomlWriter.Write(ConfigParser.Parse(first, "first"));

        Assert.Equal(first, second);
    }

    [Fact]
    public void TheCommittedExample_WhenItsRemoteTableIsUncommented_ValidatesAsAnEnabledConfig()
    {
        // The example file is the documentation people copy from: the commented table must be a valid
        // one once uncommented and switched on. It holds fictional values only (invariant I9).
        var path = Path.Combine(RepoRoot(), "config", "hosts.example.toml");
        var lines = File.ReadAllLines(path)
            .SkipWhile(l => l.Trim() != "# [remote_sessions]")
            .TakeWhile(l => l.StartsWith('#'))
            .Select(l => l.TrimStart('#', ' '))
            .Where(l => l.StartsWith('[') || l.Contains('='))
            .Select(l => l.Contains(" # ", StringComparison.Ordinal) ? l[..l.IndexOf(" # ", StringComparison.Ordinal)] : l)
            .ToList();
        Assert.StartsWith("[remote_sessions]", lines[0], StringComparison.Ordinal);

        var toml = string.Join("\n", lines).Replace("enabled                 = false", "enabled = true", StringComparison.Ordinal);
        var config = ConfigParser.Parse(toml, "example");

        Assert.True(config.RemoteSessions.Enabled);
        Assert.Empty(ConfigValidator.Validate(config, AlwaysExists).Errors);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "docs", "CONFIG-SCHEMA.md")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Could not find the repository root.");
    }
}
