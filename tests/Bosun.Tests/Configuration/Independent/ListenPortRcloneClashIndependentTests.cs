using Bosun.Configuration;
using Bosun.Tests.Configuration.Fakes;

namespace Bosun.Tests.Configuration.Independent;

/// <summary>
/// Independent test-author pass for bs-4xw.22: with <c>[remote_sessions] enabled = true</c>, a
/// <c>listen_port</c> equal to <c>global.rclone_rc_port</c> is a config error (rule
/// <c>remote-sessions-listen-port-clashes-rclone</c>), because rclone's control server starts first
/// and holds that port. Written from docs/CONFIG-SCHEMA.md: the "Global" defaults, the "Remote
/// sessions" key table, and the "Reject the whole config, keep the previous one" validation list.
/// </summary>
/// <remarks>
/// Everything goes through TOML text and <see cref="ConfigParser"/>, so the defaults under test
/// (<c>rclone_rc_port</c> 5572, <c>listen_port</c> 47821) are the parser's real defaults, not values
/// set in code. The store tests use <see cref="FakeConfigFileReader"/>,
/// <see cref="FakeConfigFileWatcher"/> and <see cref="FakeTimeProvider"/>. No file system, no
/// network, no port is bound, and the identity-file check is always a fake.
/// </remarks>
public sealed class ListenPortRcloneClashIndependentTests
{
    private const string ClashRule = "remote-sessions-listen-port-clashes-rclone";
    private const string ListenPortInvalidRule = "remote-sessions-listen-port-invalid";
    private const string RclonePortInvalidRule = "invalid-rclone-rc-port";

    private static readonly Func<string, bool> AlwaysExists = _ => true;

    /// <summary>
    /// A config holding an optional <c>[global]</c> table with only <c>rclone_rc_port</c> and a
    /// complete <c>[remote_sessions]</c> table. A null port leaves that key out, so the parser's
    /// default applies.
    /// </summary>
    private static string Toml(int? rcloneRcPort, int? listenPort, bool enabled = true, string? tunnelHostname = "'bosun.example.com'")
    {
        var text = "";
        if (rcloneRcPort is not null)
        {
            text += $"[global]\nrclone_rc_port = {rcloneRcPort}\n\n";
        }

        text += "[remote_sessions]\n";
        text += $"enabled = {(enabled ? "true" : "false")}\n";
        text += "development_area = 'D:\\dev'\n";
        if (listenPort is not null)
        {
            text += $"listen_port = {listenPort}\n";
        }

        if (tunnelHostname is not null)
        {
            text += $"tunnel_hostname = {tunnelHostname}\n";
        }

        text += "access_team_domain = 'yourteam.cloudflareaccess.com'\n";
        text += "access_audience = 'aud-tag-0123'\n";
        text += "allowed_email = 'sentinel-mailbox-7f3a@example.com'\n";
        return text;
    }

    private static IReadOnlyList<ConfigValidationError> Errors(string toml) =>
        ConfigValidator.Validate(ConfigParser.Parse(toml.ReplaceLineEndings("\n"), "test"), AlwaysExists).Errors;

    private static string[] Rules(IEnumerable<ConfigValidationError> errors) => errors.Select(e => e.Rule).ToArray();

    private static string Describe(IEnumerable<ConfigValidationError> errors) =>
        string.Join("; ", errors.Select(e => $"{e.Rule}: {e.Message}"));

    // =====================================================================================
    // Baseline
    // =====================================================================================

    [Fact]
    public void Baseline_BothPortsLeftAtTheirDefaults_IsValid()
    {
        // Guards every negative test below: if the shared table is itself invalid, a "rejected"
        // result proves nothing. Also catches a rule that fires on any enabled config (for example
        // one comparing listen_port to a constant that happens to equal its own default).
        var config = ConfigParser.Parse(Toml(rcloneRcPort: null, listenPort: null), "test");

        Assert.Equal(5572, config.Global.RcloneRcPort);
        Assert.Equal(47821, config.RemoteSessions.ListenPort);
        var errors = ConfigValidator.Validate(config, AlwaysExists).Errors;
        Assert.True(errors.Count == 0, Describe(errors));
    }

    // =====================================================================================
    // Enabled: equal ports are rejected
    // =====================================================================================

    [Theory]
    [InlineData(6000)]
    [InlineData(1)]       // lowest valid port: both in range, so the clash still applies
    [InlineData(65535)]   // highest valid port
    public void Enabled_ListenPortEqualToExplicitRcloneRcPort_IsRejectedWithTheClashRuleOnly(int port)
    {
        // Bug class: the rule missing, or an off-by-one range guard that skips the clash at the
        // edges of 1-65535. Exactly one error: an in-range port must not also be reported as
        // remote-sessions-listen-port-invalid.
        var errors = Errors(Toml(rcloneRcPort: port, listenPort: port));

        Assert.True(errors.Count == 1 && errors[0].Rule == ClashRule, Describe(errors));
    }

    [Fact]
    public void Enabled_RcloneRcPortLeftAtDefault_ListenPortSetTo5572_IsRejected()
    {
        // The common real case: the user never touched [global] and picked 5572 for the listener.
        // Bug class: the rule compares against an explicitly written rclone_rc_port only, or reads
        // the raw TOML instead of the bound GlobalConfig, and misses the default.
        var config = ConfigParser.Parse(Toml(rcloneRcPort: null, listenPort: 5572), "test");
        Assert.Equal(5572, config.Global.RcloneRcPort);

        var errors = ConfigValidator.Validate(config, AlwaysExists).Errors;

        Assert.Equal([ClashRule], Rules(errors));
    }

    [Fact]
    public void Enabled_ListenPortLeftAtDefault_RcloneRcPortSetTo47821_IsRejected()
    {
        // The mirror case: the clash comes from [global], and listen_port is not written at all.
        // Bug class: the rule compares listen_port to the constant 5572 instead of the configured
        // rclone_rc_port, or skips the check when listen_port was defaulted.
        var config = ConfigParser.Parse(Toml(rcloneRcPort: 47821, listenPort: null), "test");
        Assert.Equal(47821, config.RemoteSessions.ListenPort);

        var errors = ConfigValidator.Validate(config, AlwaysExists).Errors;

        Assert.Equal([ClashRule], Rules(errors));
    }

    [Fact]
    public void Enabled_ClashMessage_NamesBothKeys()
    {
        // The spec's convention is that a config error names the key the user must change. Here
        // either key fixes it, so the message must name both. Bug class: a message naming only
        // listen_port, sending the user to the wrong table when [global] is the one they edited.
        var errors = Errors(Toml(rcloneRcPort: 6123, listenPort: 6123));

        var error = Assert.Single(errors, e => e.Rule == ClashRule);
        Assert.Contains("remote_sessions.listen_port", error.Message, StringComparison.Ordinal);
        Assert.Contains("global.rclone_rc_port", error.Message, StringComparison.Ordinal);
    }

    // =====================================================================================
    // Enabled: different ports are accepted
    // =====================================================================================

    [Theory]
    [InlineData(null, 5573)]     // rclone at its default, listener one above it
    [InlineData(5573, 5572)]     // rclone moved off 5572: the listener may now use 5572
    [InlineData(47822, null)]    // listener at its default, rclone one above it
    [InlineData(5572, 47821)]    // both written explicitly at their documented defaults
    public void Enabled_DifferentPorts_AreValid(int? rcloneRcPort, int? listenPort)
    {
        // Bug class: a proximity or range comparison instead of equality, or a rule hard-wired to
        // "listen_port must not be 5572" (the second case catches that: rclone is no longer there).
        var errors = Errors(Toml(rcloneRcPort, listenPort));

        Assert.True(errors.Count == 0, Describe(errors));
    }

    // =====================================================================================
    // Disabled: nothing in [remote_sessions] is checked
    // =====================================================================================

    [Theory]
    [InlineData(6000, 6000)]
    [InlineData(null, 5572)]
    [InlineData(47821, null)]
    public void Disabled_ClashingPorts_AreNotChecked(int? rcloneRcPort, int? listenPort)
    {
        // "Nothing in [remote_sessions] is checked while enabled is false." Nothing binds while
        // disabled, so there is no clash to report. Bug class: the clash check placed outside the
        // enabled gate (for example next to the [global] checks, since it reads a [global] key),
        // which would refuse a whole config -- no mounts, no profiles -- over a switched-off feature.
        var errors = Errors(Toml(rcloneRcPort, listenPort, enabled: false));

        Assert.True(errors.Count == 0, Describe(errors));
    }

    // =====================================================================================
    // Every violation is reported
    // =====================================================================================

    [Fact]
    public void Enabled_Clash_IsReportedAlongsideOtherRemoteAndGlobalViolations()
    {
        // The validator reports every violation, never just the first. Bug class: the clash check
        // returns early or sits behind another rule's early return, or another rule's failure
        // short-circuits it -- the user fixes one error, reloads, and only then meets the next.
        var toml = Toml(rcloneRcPort: 6000, listenPort: 6000, tunnelHostname: null)
            .Replace("[global]\n", "[global]\nprobe_timeout_seconds = 0\n", StringComparison.Ordinal);

        var rules = Rules(Errors(toml));

        Assert.Contains(ClashRule, rules);
        Assert.Contains("remote-sessions-tunnel-hostname-required", rules);
        Assert.Equal(3, rules.Length);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(70000)]
    public void Enabled_BothPortsOutOfRangeAndEqual_ReportsOnlyTheTwoRangeErrors(int port)
    {
        // Each out-of-range port has its own rule, and both must be reported. Bug class: the clash
        // logic replaces or swallows the range errors (for example "ports equal -> report the
        // clash and stop"), leaving the user with a message about a clash that is not their real
        // problem. CONFIG-SCHEMA.md: the clash is "not reported when listen_port is already out of
        // range", so it must not appear here either.
        var errors = Errors(Toml(rcloneRcPort: port, listenPort: port));
        var rules = Rules(errors);

        Assert.Equal(
            new[] { RclonePortInvalidRule, ListenPortInvalidRule }.Order(StringComparer.Ordinal),
            rules.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(ClashRule, rules);
    }

    // =====================================================================================
    // Through the store: initial load and reload
    // =====================================================================================

    private const string HostBody = """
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

    [Fact]
    public void InitialLoad_WithClash_IsFatal_AndTheErrorNamesBothKeys()
    {
        // At startup there is no previous config to keep, so the error stops the load
        // (InvalidConfigException), and the store must not take ownership of the watcher.
        // Bug class: the store's load path validating less than ConfigValidator.Validate does,
        // which would start Bosun with a listener that can only fail at runtime.
        var reader = new FakeConfigFileReader { Content = (Toml(rcloneRcPort: null, listenPort: 5572) + "\n" + HostBody).ReplaceLineEndings("\n") };
        var watcher = new FakeConfigFileWatcher();

        var ex = Assert.Throws<InvalidConfigException>(
            () => HostConfigStore.Load("hosts.toml", reader, watcher, new FakeTimeProvider(), AlwaysExists));

        var message = Assert.Single(ex.Errors);
        Assert.Contains("remote_sessions.listen_port", message, StringComparison.Ordinal);
        Assert.Contains("global.rclone_rc_port", message, StringComparison.Ordinal);
        Assert.Equal(1, watcher.DisposeCallCount);
    }

    [Fact]
    public void Reload_EditingOnlyGlobalIntoAClash_IsRejected_AndThePreviousConfigIsKeptWhole()
    {
        // A running, valid, enabled config; the user edits only [global] so that rclone_rc_port
        // lands on the listener's port, and also renames a host in the same save. "Reject the whole
        // config, keep the previous one, and surface the error." Bug class: a reload path that
        // re-validates only the table that changed (the clash lives across two tables), or that
        // adopts part of the candidate.
        var running = (Toml(rcloneRcPort: 5590, listenPort: 47900) + "\n" + HostBody).ReplaceLineEndings("\n");
        var reader = new FakeConfigFileReader { Content = running };
        var watcher = new FakeConfigFileWatcher();
        var time = new FakeTimeProvider();
        var options = new HostConfigStoreOptions();
        using var store = HostConfigStore.Load("hosts.toml", reader, watcher, time, AlwaysExists, options);
        var before = store.Current;
        var failures = new List<ConfigReloadFailedEventArgs>();
        var changes = 0;
        store.ConfigReloadFailed += (_, e) => failures.Add(e);
        store.ConfigChanged += (_, _) => changes++;

        reader.Content = running
            .Replace("rclone_rc_port = 5590", "rclone_rc_port = 47900", StringComparison.Ordinal)
            .Replace("display_name  = \"Jump\"", "display_name  = \"Jump renamed\"", StringComparison.Ordinal);
        watcher.RaiseChanged();
        time.Advance(options.DebounceDelay);

        var failure = Assert.Single(failures);
        Assert.Equal(ConfigReloadFailureReason.ValidationFailed, failure.Reason);
        var message = Assert.Single(failure.Errors);
        Assert.Contains("remote_sessions.listen_port", message, StringComparison.Ordinal);
        Assert.Contains("global.rclone_rc_port", message, StringComparison.Ordinal);
        Assert.Same(before, store.Current);
        Assert.Equal(0, changes);
        Assert.Equal(5590, store.Current.Global.RcloneRcPort);
        Assert.Equal("Jump", store.Current.Hosts["jump"].DisplayName);
    }
}
