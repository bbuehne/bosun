using Bosun.Configuration;

namespace Bosun.Tests.Configuration;

/// <summary>
/// bs-98hb: the tab_color format, the upper bounds on the two mounted-probe cadences, a relative
/// identity_file, and a '$' in identity_file. The existence check is always an injected fake.
/// </summary>
public sealed class ConfigValidatorInputFormatTests
{
    private static readonly Func<string, bool> AlwaysExists = _ => true;

    // -- session.tab_color ----------------------------------------------------------------------

    [Theory]
    [InlineData("#abc")]
    [InlineData("#ABC")]
    [InlineData("#2D5F3F")]
    [InlineData("#2d5f3f")]
    [InlineData("#000")]
    [InlineData("#FFFFFF")]
    public void TabColor_HashWithThreeOrSixHexDigits_IsAccepted(string value) =>
        Assert.True(ValidateHost(h => h with { Session = h.Session with { TabColor = value } }).IsValid);

    [Fact]
    public void TabColor_Absent_IsAccepted() =>
        Assert.True(ValidateHost(h => h with { Session = h.Session with { TabColor = null } }).IsValid);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    public void TabColor_Blank_IsTheSameAsAbsent(string value) =>
        Assert.True(ValidateHost(h => h with { Session = h.Session with { TabColor = value } }).IsValid);

    [Theory]
    [InlineData("red")]
    [InlineData("2D5F3F")] // no '#'
    [InlineData("#2D5F3")] // five digits
    [InlineData("#2D5F3F80")] // eight digits: alpha is not accepted by Terminal's JSON reader
    [InlineData("#12")]
    [InlineData("#")]
    [InlineData("#GGGGGG")]
    [InlineData("#12345G")]
    [InlineData("#abcd")]
    [InlineData(" #abc")]
    [InlineData("#abc ")]
    [InlineData("#abc\n")]
    [InlineData("rgb(1,2,3)")]
    public void TabColor_AnythingElse_IsRejectedWithItsOwnRule(string value)
    {
        var result = ValidateHost(h => h with { Session = h.Session with { TabColor = value } });

        var error = Assert.Single(result.Errors);
        Assert.Equal("invalid-tab-color", error.Rule);
        Assert.StartsWith("hosts.host-a: session.tab_color", error.Message);
        Assert.Contains("#RGB or #RRGGBB", error.Message);
    }

    // -- global.mounted_probe_interval_seconds / mounted_deep_probe_interval_seconds ------------

    [Fact]
    public void MountedProbeInterval_AtTheMaximum_IsAccepted() =>
        Assert.True(ValidateGlobal(g => g with { MountedProbeIntervalSeconds = 300 }).IsValid);

    [Theory]
    [InlineData(301)]
    [InlineData(86_400)]
    [InlineData(int.MaxValue)]
    public void MountedProbeInterval_AboveTheMaximum_IsRejectedWithItsOwnRule(int value)
    {
        var error = Assert.Single(ValidateGlobal(g => g with { MountedProbeIntervalSeconds = value }).Errors);

        Assert.Equal("mounted-probe-interval-too-large", error.Rule);
        Assert.Contains("global.mounted_probe_interval_seconds", error.Message);
        Assert.Contains("at most 300", error.Message);
        Assert.Contains($"(got {value})", error.Message);
    }

    [Fact]
    public void MountedProbeInterval_BelowTheMinimum_StillFailsTheMinimumRuleOnly()
    {
        var error = Assert.Single(ValidateGlobal(g => g with { MountedProbeIntervalSeconds = 0 }).Errors);

        Assert.Equal("invalid-mounted-probe-interval", error.Rule);
    }

    [Fact]
    public void MountedDeepProbeInterval_AtTheMaximum_IsAccepted() =>
        Assert.True(ValidateGlobal(g => g with { MountedDeepProbeIntervalSeconds = 900 }).IsValid);

    [Theory]
    [InlineData(901)]
    [InlineData(86_400)]
    [InlineData(int.MaxValue)]
    public void MountedDeepProbeInterval_AboveTheMaximum_IsRejectedWithItsOwnRule(int value)
    {
        var error = Assert.Single(ValidateGlobal(g => g with { MountedDeepProbeIntervalSeconds = value }).Errors);

        Assert.Equal("mounted-deep-probe-interval-too-large", error.Rule);
        Assert.Contains("global.mounted_deep_probe_interval_seconds", error.Message);
        Assert.Contains("at most 900", error.Message);
        Assert.Contains($"(got {value})", error.Message);
    }

    [Fact]
    public void MountedDeepProbeInterval_BelowTheMinimum_StillFailsTheMinimumRuleOnly()
    {
        var error = Assert.Single(ValidateGlobal(g => g with { MountedDeepProbeIntervalSeconds = -1 }).Errors);

        Assert.Equal("invalid-mounted-deep-probe-interval", error.Rule);
    }

    [Fact]
    public void TheDefaultMountedIntervals_AreWithinTheirBounds()
    {
        var global = new GlobalConfig();
        Assert.Equal(60, global.MountedProbeIntervalSeconds);
        Assert.Equal(300, global.MountedDeepProbeIntervalSeconds);

        Assert.True(ValidateGlobal(g => g).IsValid);
    }

    // -- identity_file: relative ----------------------------------------------------------------

    [Theory]
    [InlineData("id_ed25519")]
    [InlineData("relative/id")]
    [InlineData(@".\keys\id")]
    [InlineData(@"..\keys\id")]
    [InlineData(@"\keys\id")]
    [InlineData("/keys/id")]
    [InlineData("C:id")] // drive-relative
    [InlineData("~other/id")] // only a bare ~ or ~/ ~\ is expanded
    public void IdentityFile_Relative_IsRejectedWithoutCallingTheExistenceCheck(string path)
    {
        var result = ValidateHost(h => h with { IdentityFile = path }, ThrowingExistenceCheck);

        var error = Assert.Single(result.Errors);
        Assert.Equal("identity-file-not-absolute", error.Rule);
        Assert.StartsWith("hosts.host-a: identity_file", error.Message);
        Assert.Contains("not an absolute path", error.Message);
    }

    [Theory]
    [InlineData(@"C:\keys\id")]
    [InlineData("C:/keys/id")]
    [InlineData("~/.ssh/id_ed25519")]
    [InlineData(@"~\.ssh\id_ed25519")]
    public void IdentityFile_AbsoluteOrHomeRelative_IsAcceptedAndChecked(string path)
    {
        var calls = new List<string>();

        var result = ValidateHost(h => h with { IdentityFile = path }, p => { calls.Add(p); return true; });

        Assert.True(result.IsValid);
        Assert.Single(calls);
        Assert.True(Path.IsPathFullyQualified(calls[0]), calls[0]);
    }

    [Fact]
    public void IdentityFile_BlankValue_IsStillReportedAsNotFound_NotAsRelative()
    {
        var result = ValidateHost(h => h with { IdentityFile = string.Empty }, _ => false);

        Assert.Equal("identity-file-not-found", Assert.Single(result.Errors).Rule);
    }

    // -- identity_file: '$' ---------------------------------------------------------------------

    [Theory]
    [InlineData(@"C:\keys\$HOME\id")]
    [InlineData(@"C:\keys\${HOME}\id")]
    [InlineData(@"C:\keys\pa$$word\id")]
    [InlineData(@"C:\keys\id$")]
    public void IdentityFile_ContainingADollar_IsRejectedWithTheCharactersRule(string path)
    {
        var result = ValidateHost(h => h with { IdentityFile = path }, AlwaysExists);

        var error = Assert.Single(result.Errors);
        Assert.Equal("invalid-identity-file-characters", error.Rule);
        Assert.Contains("'$'", error.Message);
    }

    // -- fixtures -------------------------------------------------------------------------------

    private const string DefaultKey = @"C:\keys\id";

    private static bool ThrowingExistenceCheck(string path) =>
        path == DefaultKey
            ? true
            : throw new InvalidOperationException($"the identity-file existence check must not be called (got '{path}')");

    private static ConfigValidationResult ValidateGlobal(Func<GlobalConfig, GlobalConfig> mutate)
    {
        var config = Config(Host());
        return ConfigValidator.Validate(config with { Global = mutate(config.Global) }, AlwaysExists);
    }

    private static ConfigValidationResult ValidateHost(
        Func<HostConfig, HostConfig> mutate, Func<string, bool>? identityFileExists = null) =>
        ConfigValidator.Validate(Config(mutate(Host())), identityFileExists ?? AlwaysExists);

    private static BosunConfig Config(params HostConfig[] hosts) => new()
    {
        Global = new GlobalConfig(),
        Hosts = hosts.ToDictionary(h => h.Key),
    };

    private static HostConfig Host() => new()
    {
        Key = "host-a",
        DisplayName = "Display host-a",
        Hostname = "host-a.example.internal",
        Port = 22,
        User = "someuser",
        IdentityFile = DefaultKey,
        Mount = new MountConfig
        {
            Mode = MountMode.Persistent,
            Drive = "N:",
            RemotePath = "/srv/share",
            VfsCacheMode = "writes",
            NetworkMode = true,
            IdleUnmountSeconds = 0,
        },
        Session = new SessionConfig
        {
            Autostart = false,
            Reconnect = true,
            Tmux = true,
            TmuxSession = "main",
        },
        Probe = new ProbeConfig { IntervalSeconds = 60, DeepProbe = true },
    };
}
