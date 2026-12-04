using Bosun.Configuration;
using Bosun.SessionMonitor;
using Bosun.Terminal;

namespace Bosun.Tests.Terminal;

/// <summary>
/// Independent test-author pass for bs-6fj, Terminal side: the exact <c>ssh</c> invocation for
/// legitimate host values (with <c>--</c> immediately before <c>user@hostname</c>, after every
/// option), the round trip through the session monitor's <see cref="SshCommandLineParser"/>, and
/// the parser's handling of <c>--</c>. Written from the specification
/// (docs/ARCHITECTURE.md, docs/CONFIG-SCHEMA.md bs-6fj rules), not from the implementer's tests.
/// </summary>
/// <remarks>
/// Pure functions only: nothing here launches ssh, wt.exe or cmd.exe, or touches a real file.
/// Every legitimate host used for a command line is first shown to pass
/// <see cref="ConfigValidator"/> (with a fake existence check), so these are command lines Bosun
/// can actually emit.
/// </remarks>
public sealed class SshInvocationHostValueIndependentTests
{
    private static readonly Func<string, bool> AlwaysExists = _ => true;

    private static HostConfig Host(
        string hostname,
        int port = 22,
        string user = "deploy-user",
        string identityFile = "~/.ssh/id_ed25519",
        bool tmux = false,
        string? tmuxSession = null) => new()
        {
            Key = "host",
            DisplayName = "Host",
            Hostname = hostname,
            Port = port,
            User = user,
            IdentityFile = identityFile,
            Mount = new MountConfig { Mode = MountMode.None },
            Session = new SessionConfig { Tmux = tmux, TmuxSession = tmuxSession },
            Probe = new ProbeConfig { IntervalSeconds = 0, DeepProbe = false },
        };

    private static void AssertLoads(HostConfig host)
    {
        var result = ConfigValidator.Validate(
            new BosunConfig { Global = new GlobalConfig(), Hosts = new Dictionary<string, HostConfig> { [host.Key] = host } },
            AlwaysExists);
        Assert.True(result.IsValid, "test setup: host should be valid: " + string.Join(" | ", result.Errors.Select(e => $"{e.Rule}: {e.Message}")));
    }

    // ===================================================================================
    // Exact command lines for legitimate values
    // ===================================================================================

    public static TheoryData<string, string> ExactInvocations => new()
    {
        { "fqdn-tilde-key", "ssh -i \"~/.ssh/id_ed25519\" -p 22 -- deploy-user@nas.example.internal" },
        { "ipv4-windows-key", "ssh -i \"C:\\Users\\someone\\.ssh\\id_ed25519\" -p 2222 -- deploy-user@192.0.2.10" },
        { "ipv6-literal", "ssh -i \"~/.ssh/id_ed25519\" -p 22 -- deploy-user@2001:db8::1" },
        { "single-label-alias", "ssh -i \"~/.ssh/id_ed25519\" -p 65535 -- root@nas" },
        { "tmux", "ssh -t -i \"~/.ssh/id_ed25519\" -p 2222 -- deploy-user@nas.example.internal tmux new -A -s work" },
        { "tmux-ipv6", "ssh -t -i \"~/.ssh/id_ed25519\" -p 1 -- deploy-user@::1 tmux new -A -s main" },
        { "key-with-space-and-parens", "ssh -i \"C:\\Users\\some one\\.ssh\\work (old)\\id_rsa\" -p 22 -- deploy-user@nas.example.internal" },
    };

    private static HostConfig HostFor(string name) => name switch
    {
        "fqdn-tilde-key" => Host("nas.example.internal"),
        "ipv4-windows-key" => Host("192.0.2.10", port: 2222, identityFile: @"C:\Users\someone\.ssh\id_ed25519"),
        "ipv6-literal" => Host("2001:db8::1"),
        "single-label-alias" => Host("nas", port: 65535, user: "root"),
        "tmux" => Host("nas.example.internal", port: 2222, tmux: true, tmuxSession: "work"),
        "tmux-ipv6" => Host("::1", port: 1, tmux: true, tmuxSession: "main"),
        "key-with-space-and-parens" => Host("nas.example.internal", identityFile: @"C:\Users\some one\.ssh\work (old)\id_rsa"),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Theory]
    [MemberData(nameof(ExactInvocations))]
    public void BuildSshInvocation_LegitimateValues_ProducesTheSpecifiedCommandLine(string name, string expected)
    {
        // Spec: ssh [-t] [-i "<identity_file>"] -p <port> -- <user>@<hostname>[ tmux new -A -s <session>].
        // Bug classes: '--' missing, placed before an option (so -p or -i would be read as remote
        // words), placed after the destination, or the destination/key altered (bracketed IPv6,
        // escaped or re-quoted path).
        var host = HostFor(name);
        AssertLoads(host);

        Assert.Equal(expected, FragmentProfileGenerator.BuildSshInvocation(host));
    }

    [Fact]
    public void BuildSshInvocation_NoIdentityFile_OmitsTheOptionAndStillEndsOptionsWithDoubleDash()
    {
        // Spec's optional [-i ...]: with no key, no dangling "-i" may swallow the next token, and
        // '--' must still come straight before the destination.
        var host = Host("192.0.2.10", identityFile: "");

        Assert.Equal("ssh -p 22 -- deploy-user@192.0.2.10", FragmentProfileGenerator.BuildSshInvocation(host));
    }

    [Fact]
    public void CreateProfile_WithReconnect_EmbedsTheSameInvocation_IncludingDoubleDash()
    {
        // Bug class: '--' added to BuildSshInvocation but the reconnect path builds its own string
        // (the loop is the path where cmd.exe interprets the line, so it matters most there).
        var host = Host("nas.example.internal", port: 2222, tmux: true, tmuxSession: "work") with
        {
            Session = new SessionConfig { Tmux = true, TmuxSession = "work", Reconnect = true },
        };

        var profile = FragmentProfileGenerator.CreateProfile(host);

        Assert.Contains(
            "ssh -t -i \"~/.ssh/id_ed25519\" -p 2222 -- deploy-user@nas.example.internal tmux new -A -s work",
            profile.CommandLine,
            StringComparison.Ordinal);
    }

    // ===================================================================================
    // Round trip through the session monitor's parser
    // ===================================================================================

    public static TheoryData<string> RoundTripCases => new()
    {
        "fqdn", "fqdn-tmux", "no-key", "no-key-tmux", "ipv4", "ipv6", "ipv6-loopback-tmux",
        "ipv6-v4-mapped", "single-label", "key-with-spaces", "key-with-spaces-tmux", "port-1", "port-65535",
        "dotted-user",
    };

    private static HostConfig RoundTripHost(string name) => name switch
    {
        "fqdn" => Host("nas.example.internal"),
        "fqdn-tmux" => Host("nas.example.internal", port: 2222, tmux: true, tmuxSession: "work"),
        "no-key" => Host("nas.example.internal", port: 2222, identityFile: ""),
        "no-key-tmux" => Host("nas.example.internal", port: 2222, identityFile: "", tmux: true, tmuxSession: "work"),
        "ipv4" => Host("192.0.2.10", port: 2200),
        "ipv6" => Host("2001:db8::1", port: 2222),
        "ipv6-loopback-tmux" => Host("::1", tmux: true, tmuxSession: "main"),
        "ipv6-v4-mapped" => Host("::ffff:192.0.2.1", port: 8022),
        "single-label" => Host("nas"),
        "key-with-spaces" => Host("nas.example.internal", identityFile: @"C:\Users\some one\.ssh\id ed25519"),
        "key-with-spaces-tmux" => Host("nas.example.internal", identityFile: @"C:\Users\some one\.ssh\id ed25519", tmux: true, tmuxSession: "dev-1"),
        "port-1" => Host("nas.example.internal", port: 1),
        "port-65535" => Host("nas.example.internal", port: 65535),
        "dotted-user" => Host("nas.example.internal", user: "first.last"),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Theory]
    [MemberData(nameof(RoundTripCases))]
    public void Parser_ReadsBackBuildSshInvocation_SameHostUserAndPort(string name)
    {
        // Acceptance criterion 4. Bug classes: the parser takes '--' as the target; it splits an
        // IPv6 literal at a ':' as if it were host:port; it loses the target when -i is absent or
        // when the key path contains spaces; it picks up "tmux" or "-s" as the target or as an
        // option; it ignores -p after the change.
        var host = RoundTripHost(name);
        if (host.IdentityFile.Length > 0)
        {
            AssertLoads(host);
        }

        var line = FragmentProfileGenerator.BuildSshInvocation(host);
        var target = SshCommandLineParser.TryParse(line);

        Assert.NotNull(target);
        Assert.Equal(host.Hostname, target.Host);
        Assert.Equal(host.User, target.User);
        Assert.Equal(host.Port, target.Port);
    }

    // ===================================================================================
    // The parser and '--'
    // ===================================================================================

    [Fact]
    public void Parser_DoubleDash_MakesADashLeadingTokenTheTarget()
    {
        // Spec: '--' makes the following token the target even if it begins with '-'. Bug class: the
        // token is skipped as a boolean flag, so the parser reports no target (or the remote command).
        var target = SshCommandLineParser.TryParse("ssh -p 2222 -- -oddhost");

        Assert.NotNull(target);
        Assert.Equal("-oddhost", target.Host);
        Assert.Null(target.User);
        Assert.Equal(2222, target.Port);
    }

    [Fact]
    public void Parser_DoubleDash_DashLeadingUserAtHost_SplitsUserAndHost()
    {
        var target = SshCommandLineParser.TryParse("ssh -i \"~/.ssh/id_ed25519\" -p 22 -- -lead@nas.example.internal tmux new -A -s main");

        Assert.NotNull(target);
        Assert.Equal("nas.example.internal", target.Host);
        Assert.Equal("-lead", target.User);
        Assert.Equal(22, target.Port);
    }

    [Fact]
    public void Parser_DoubleDash_ValueTakingFlagSpellingAfterIt_IsTheTargetNotAFlag()
    {
        // "-p" is a value-taking flag before '--'; after '--' it is just the target. Bug class: the
        // parser consumes "-p" and its "value" as an option and reports the wrong target/port.
        var target = SshCommandLineParser.TryParse("ssh -- -p 2222");

        Assert.NotNull(target);
        Assert.Equal("-p", target.Host);
        Assert.Null(target.Port);
    }

    [Fact]
    public void Parser_DoubleDash_OptionsAfterTheTarget_AreTheRemoteCommand()
    {
        // OpenSSH stops option parsing for good once it has seen '--': a "-p 2222" after the
        // destination is part of the remote command, not a port. Bug class: the parser keeps
        // scanning after the target and reports port 2222 for a session that is really on 22.
        var target = SshCommandLineParser.TryParse("ssh -- deploy-user@nas.example.internal -p 2222");

        Assert.NotNull(target);
        Assert.Equal("nas.example.internal", target.Host);
        Assert.Equal("deploy-user", target.User);
        Assert.Null(target.Port);
    }

    [Fact]
    public void Parser_DoubleDashIsNeverItselfTheTarget()
    {
        // Bug class: '--' treated as a non-flag token (it starts with '-' but is not a flag ssh
        // knows) and returned as the host.
        var target = SshCommandLineParser.TryParse("ssh -t -p 22 -- deploy-user@192.0.2.10 tmux new -A -s main");

        Assert.NotNull(target);
        Assert.Equal("192.0.2.10", target.Host);
        Assert.NotEqual("--", target.Host);
    }
}
