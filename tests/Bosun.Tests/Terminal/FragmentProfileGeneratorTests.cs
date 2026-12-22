using Bosun.Configuration;
using Bosun.Terminal;
using Bosun.Tests.Terminal.Support;

namespace Bosun.Tests.Terminal;

/// <summary>Covers bs-i0q: config -> profile mapping, both commandline forms, the reconnect
/// wrapper, mode="none" hosts still getting a profile, and the GUID identity contract
/// (ADR-013: derived from the config key, not display_name).</summary>
public sealed class FragmentProfileGeneratorTests
{
    [Fact]
    public void CreateProfile_non_tmux_host_gets_the_plain_ssh_form()
    {
        var host = TerminalHostFixtures.Host("example-nas", tmux: false);

        var profile = FragmentProfileGenerator.CreateProfile(host);

        Assert.Equal(
            "ssh -i \"~/.ssh/id_ed25519\" -p 22 -- someuser@example-nas.example.internal",
            profile.CommandLine);
    }

    [Fact]
    public void CreateProfile_tmux_host_gets_the_dash_t_tmux_new_form()
    {
        var host = TerminalHostFixtures.Host("example-nas", tmux: true, tmuxSession: "main");

        var profile = FragmentProfileGenerator.CreateProfile(host);

        Assert.Equal(
            "ssh -t -i \"~/.ssh/id_ed25519\" -p 22 -- someuser@example-nas.example.internal tmux new -A -s main",
            profile.CommandLine);
    }

    [Fact]
    public void CreateProfile_connects_by_hostname_never_by_the_config_key_or_display_name()
    {
        // bs-dkm / ADR-013 Amendment 1. The key is Bosun's identity, not a network name: handing
        // it to ssh made it a DNS lookup that only succeeded if the user had hand-written a
        // matching `Host <key>` block in ~/.ssh/config. A key deliberately unrelated to the
        // hostname here, so "contains the key" cannot pass by substring accident.
        var host = TerminalHostFixtures.Host("example-nas", displayName: "My Fancy NAS") with
        {
            Hostname = "nas.internal.example.com",
        };

        var profile = FragmentProfileGenerator.CreateProfile(host);

        Assert.Contains("someuser@nas.internal.example.com", profile.CommandLine, StringComparison.Ordinal);
        Assert.DoesNotContain("example-nas", profile.CommandLine, StringComparison.Ordinal);
        Assert.DoesNotContain("My Fancy NAS", profile.CommandLine, StringComparison.Ordinal);
    }

    [Fact]
    public void CreateProfile_carries_the_port_and_identity_file_the_user_configured()
    {
        var host = TerminalHostFixtures.Host("example-nas") with
        {
            Port = 2222,
            IdentityFile = @"C:\keys\nas_ed25519",
        };

        var profile = FragmentProfileGenerator.CreateProfile(host);

        Assert.Contains("-p 2222", profile.CommandLine, StringComparison.Ordinal);
        Assert.Contains(@"-i ""C:\keys\nas_ed25519""", profile.CommandLine, StringComparison.Ordinal);
    }

    [Fact]
    public void CreateProfile_omits_dash_i_entirely_when_no_identity_file_is_set()
    {
        // A bare "-i " would make ssh consume the NEXT token as the key path -- here "-p" --
        // silently changing what it connects to. Omitting the flag is the only safe handling.
        var host = TerminalHostFixtures.Host("example-nas") with { IdentityFile = "   " };

        var invocation = FragmentProfileGenerator.BuildSshInvocation(host);

        Assert.DoesNotContain("-i", invocation, StringComparison.Ordinal);
        Assert.Equal("ssh -p 22 -- someuser@example-nas.example.internal", invocation);
    }

    [Fact]
    public void CreateProfile_uses_display_name_for_the_visible_name_field()
    {
        var host = TerminalHostFixtures.Host("example-nas", displayName: "My Fancy NAS");

        var profile = FragmentProfileGenerator.CreateProfile(host);

        Assert.Equal("My Fancy NAS", profile.Name);
    }

    [Fact]
    public void CreateProfile_guid_is_derived_from_the_config_key_not_display_name()
    {
        var withOneDisplayName = TerminalHostFixtures.Host("example-nas", displayName: "Alpha");
        var withAnotherDisplayName = TerminalHostFixtures.Host("example-nas", displayName: "Beta");

        var profileA = FragmentProfileGenerator.CreateProfile(withOneDisplayName);
        var profileB = FragmentProfileGenerator.CreateProfile(withAnotherDisplayName);

        // Renaming display_name must not change the GUID (ADR-013) -- otherwise Terminal would see
        // a brand-new profile and orphan the user's customisation of the old one.
        Assert.Equal(profileA.Guid, profileB.Guid);
        Assert.Equal(TerminalGuid.DeriveProfileGuid(FragmentProfileGenerator.AppName, "example-nas"), profileA.Guid);
    }

    [Fact]
    public void CreateProfile_different_hosts_get_different_guids()
    {
        var a = FragmentProfileGenerator.CreateProfile(TerminalHostFixtures.Host("example-nas"));
        var b = FragmentProfileGenerator.CreateProfile(TerminalHostFixtures.Host("example-remote"));

        Assert.NotEqual(a.Guid, b.Guid);
    }

    [Fact]
    public void CreateProfile_sets_starting_directory_explicitly()
    {
        var profile = FragmentProfileGenerator.CreateProfile(TerminalHostFixtures.Host("example-nas"));

        Assert.False(string.IsNullOrWhiteSpace(profile.StartingDirectory));
    }

    [Fact]
    public void CreateProfile_passes_through_tab_color_and_color_scheme_by_name()
    {
        var host = TerminalHostFixtures.Host("example-nas", tabColor: "#7A1F1F", colorScheme: "Solarized Dark");

        var profile = FragmentProfileGenerator.CreateProfile(host);

        Assert.Equal("#7A1F1F", profile.TabColor);
        Assert.Equal("Solarized Dark", profile.ColorScheme);
    }

    [Theory]
    [InlineData(MountMode.None)]
    [InlineData(MountMode.OnDemand)]
    [InlineData(MountMode.Persistent)]
    public void CreateDocument_includes_a_profile_for_every_mount_mode_including_none(MountMode mode)
    {
        var host = TerminalHostFixtures.Host("example-jump", mountMode: mode);

        var document = FragmentProfileGenerator.CreateDocument([host]);

        var profile = Assert.Single(document.Profiles);
        Assert.Equal(FragmentProfileGenerator.BuildSshInvocation(host), profile.CommandLine);
    }

    [Fact]
    public void CreateDocument_produces_one_profile_per_host()
    {
        var hosts = new[]
        {
            TerminalHostFixtures.Host("host-a"),
            TerminalHostFixtures.Host("host-b"),
            TerminalHostFixtures.Host("host-c", mountMode: MountMode.None),
        };

        var document = FragmentProfileGenerator.CreateDocument(hosts);

        Assert.Equal(3, document.Profiles.Count);
    }

    // ------------------------------------------------------------------------------------------
    // Reconnect wrapper (session.reconnect = true)
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void CreateProfile_reconnect_wraps_the_ssh_invocation_in_a_retry_loop()
    {
        var host = TerminalHostFixtures.Host("example-remote", reconnect: true);

        var profile = FragmentProfileGenerator.CreateProfile(host);

        Assert.Contains(FragmentProfileGenerator.BuildSshInvocation(host), profile.CommandLine, StringComparison.Ordinal);
        Assert.Contains("cmd.exe", profile.CommandLine);
        Assert.Contains("255", profile.CommandLine); // retries on the dropped-connection exit code
    }

    [Fact]
    public void CreateProfile_reconnect_wrapper_pauses_between_attempts_stops_on_missing_ssh_and_gives_up()
    {
        // bs-ew1 / bs-ghrz. The behaviour itself (pauses, give-up, 9009, reset) is exercised against a real
        // cmd.exe in ReconnectLoopRealCmdTests and by hand (docs/CONFIG-SCHEMA.md); this test pins the
        // generated string's shape so none of those pieces can be dropped unnoticed.
        var host = TerminalHostFixtures.Host("example-remote", reconnect: true);

        var profile = FragmentProfileGenerator.CreateProfile(host);

        // A growing pause, made with ping: timeout.exe fails at once when stdin is not a console.
        Assert.Contains("ping -n !pn! 127.0.0.1", profile.CommandLine);
        Assert.Contains("set w=" + FragmentProfileGenerator.ReconnectFirstPauseSeconds, profile.CommandLine);
        Assert.Contains("set /a w*=2", profile.CommandLine);
        Assert.DoesNotContain("timeout", profile.CommandLine);

        // Unbounded loop counter, bounded by the failure count instead.
        Assert.Contains("(1,0,2)", profile.CommandLine);
        Assert.Contains($"if !f! geq {FragmentProfileGenerator.MaxReconnectAttempts}", profile.CommandLine);
        Assert.Contains($"giving up after {FragmentProfileGenerator.MaxReconnectAttempts} failed attempts", profile.CommandLine);
        Assert.Contains("last exit code", profile.CommandLine);

        // A connection that lasted resets the count and the pause.
        Assert.Contains($"if !d! geq {FragmentProfileGenerator.ReconnectStableSeconds} (set f=0& set w={FragmentProfileGenerator.ReconnectFirstPauseSeconds})", profile.CommandLine);

        // 9009 (ssh not found) stops at once, and 255 is compared for equality: "if errorlevel 255"
        // is ">= 255" and would retry 9009.
        Assert.Contains("if !rc!==9009", profile.CommandLine);
        Assert.Contains("exit /b 9009", profile.CommandLine);
        Assert.Contains("if !rc! neq 255 (exit /b !rc!)", profile.CommandLine);
        Assert.DoesNotContain("errorlevel 255", profile.CommandLine);

        // Delayed expansion is required for !errorlevel! to reflect the real, current value in a
        // single-line `cmd /c "..."` invocation (see the remarks for why %errorlevel% is stale there),
        // and /q keeps cmd from echoing the loop body into the tab.
        Assert.Contains("/v:on", profile.CommandLine);
        Assert.Contains("/q", profile.CommandLine);
    }

    [Fact]
    public void CreateProfile_reconnect_false_does_not_wrap_at_all()
    {
        var host = TerminalHostFixtures.Host("example-remote", reconnect: false);

        var profile = FragmentProfileGenerator.CreateProfile(host);

        Assert.Equal("ssh -i \"~/.ssh/id_ed25519\" -p 22 -- someuser@example-remote.example.internal", profile.CommandLine);
    }

    [Fact]
    public void BuildSshInvocation_is_identical_whether_or_not_reconnect_wraps_it()
    {
        // The wrapper is a shell loop AROUND the ssh invocation -- it must never change what
        // ssh.exe itself is launched with (see the E7/E8 contract test below).
        var withReconnect = TerminalHostFixtures.Host("example-remote", tmux: true, tmuxSession: "main", reconnect: true);
        var withoutReconnect = TerminalHostFixtures.Host("example-remote", tmux: true, tmuxSession: "main", reconnect: false);

        Assert.Equal(FragmentProfileGenerator.BuildSshInvocation(withReconnect), FragmentProfileGenerator.BuildSshInvocation(withoutReconnect));
    }

    [Fact]
    public void TmuxSession_falls_back_when_tmux_true_but_session_name_missing()
    {
        // ConfigValidator does not currently enforce that tmux=true implies a non-null
        // tmux_session (a discovered-work gap, reported separately) -- the generator must not
        // throw or produce a malformed commandline over it.
        var host = TerminalHostFixtures.Host("example-nas", tmux: true, tmuxSession: null);

        var invocation = FragmentProfileGenerator.BuildSshInvocation(host);

        Assert.Equal(
            "ssh -t -i \"~/.ssh/id_ed25519\" -p 22 -- someuser@example-nas.example.internal tmux new -A -s main",
            invocation);
    }

    // ------------------------------------------------------------------------------------------
    // bs-6fj: hostile host values must not reach the command line
    // ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BuildSshInvocation_puts_the_end_of_options_marker_after_every_option_and_right_before_the_destination(bool tmux)
    {
        var host = TerminalHostFixtures.Host("example-nas", tmux: tmux, tmuxSession: "main");

        var invocation = FragmentProfileGenerator.BuildSshInvocation(host);

        var marker = invocation.IndexOf(" -- ", StringComparison.Ordinal);
        Assert.True(marker >= 0, invocation);
        Assert.Equal(marker, invocation.LastIndexOf(" -- ", StringComparison.Ordinal)); // exactly one
        Assert.True(marker > invocation.IndexOf("-p 22", StringComparison.Ordinal), invocation);
        Assert.True(marker > invocation.IndexOf("-i \"", StringComparison.Ordinal), invocation);
        Assert.StartsWith(
            $"{host.User}@{host.Hostname}",
            invocation[(marker + " -- ".Length)..],
            StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSshInvocation_keeps_the_end_of_options_marker_even_with_no_identity_file()
    {
        var host = TerminalHostFixtures.Host("example-nas") with { IdentityFile = "" };

        Assert.Equal(
            "ssh -p 22 -- someuser@example-nas.example.internal",
            FragmentProfileGenerator.BuildSshInvocation(host));
    }

    [Fact]
    public void A_user_that_looks_like_an_option_is_read_by_the_parser_as_the_destination_not_as_an_option()
    {
        // Defence in depth only: ConfigValidator rejects this user (invalid-user). If it ever got
        // past validation, "--" still makes the token the destination rather than an ssh option.
        var host = TerminalHostFixtures.Host("example-nas") with { User = "-oProxyCommand=calc" };

        var target = Bosun.SessionMonitor.SshCommandLineParser.TryParse(FragmentProfileGenerator.BuildSshInvocation(host));

        Assert.NotNull(target);
        Assert.Equal(host.Hostname, target.Host);
        Assert.Equal("-oProxyCommand=calc", target.User);
    }

    // Each row: which field carries the hostile value, and the value. Every one must be stopped by
    // validation, so the generator -- which interpolates verbatim -- is never handed it.
    public static TheoryData<string, string> HostileValues => new()
    {
        { "hostname", "-oProxyCommand=calc" },
        { "hostname", "a&calc" },
        { "hostname", "x|y" },
        { "hostname", "a\"b" },
        { "hostname", "%PATH%" },
        { "hostname", "a!b" },
        { "hostname", "a b" },
        { "hostname", "a)b" },
        { "hostname", "a\nb" },
        { "user", "-oProxyCommand=calc" },
        { "user", "a&calc" },
        { "user", "x|y" },
        { "user", "a\"b" },
        { "user", "%USERNAME%" },
        { "user", "a!b" },
        { "user", "a b" },
        { "user", "a)b" },
        { "user", "a\nb" },
        { "tmux_session", "-x" },
        { "tmux_session", "main&calc" },
        { "tmux_session", "main|y" },
        { "tmux_session", "a\"b" },
        { "tmux_session", "%PATH%" },
        { "tmux_session", "a!b" },
        { "tmux_session", "two words" },
        { "tmux_session", "a)b" },
        { "tmux_session", "a\nb" },
        { "identity_file", "~/.ssh/a\"b" },
        { "identity_file", "~/.ssh/%PATH%" },
        { "identity_file", "~/.ssh/a!b" },
        { "identity_file", "~/.ssh/a\nb" },
        { "identity_file", "~/.ssh/a\tb" },
    };

    [Theory]
    [MemberData(nameof(HostileValues))]
    public void A_host_carrying_a_hostile_value_never_passes_validation_so_it_never_reaches_the_generator(string field, string value)
    {
        var host = TerminalHostFixtures.Host("example-nas", tmux: true, tmuxSession: "main", reconnect: true);
        host = field switch
        {
            "hostname" => host with { Hostname = value },
            "user" => host with { User = value },
            "tmux_session" => host with { Session = host.Session with { TmuxSession = value } },
            "identity_file" => host with { IdentityFile = value },
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };

        // An always-true existence check: the rejection must come from the character rule, not
        // from the file happening not to exist.
        var result = ConfigValidator.Validate(TerminalHostFixtures.Build(host), _ => true);

        Assert.False(result.IsValid);
        var error = Assert.Single(result.Errors);
        Assert.Equal(
            field switch
            {
                "hostname" => "invalid-hostname",
                "user" => "invalid-user",
                "tmux_session" => "invalid-tmux-session",
                _ => "invalid-identity-file-characters",
            },
            error.Rule);
    }

    [Fact]
    public void A_host_with_legitimate_values_passes_validation_and_yields_a_command_line_without_shell_metacharacters_from_values()
    {
        var host = TerminalHostFixtures.Host("example-nas", tmux: true, tmuxSession: "work.1_a-b", reconnect: false) with
        {
            Hostname = "nas",
            User = "svc_backup.1",
            Port = 2222,
        };

        Assert.True(ConfigValidator.Validate(TerminalHostFixtures.Build(host), _ => true).IsValid);

        Assert.Equal(
            "ssh -t -i \"~/.ssh/id_ed25519\" -p 2222 -- svc_backup.1@nas tmux new -A -s work.1_a-b",
            FragmentProfileGenerator.CreateProfile(host).CommandLine);
    }
}
