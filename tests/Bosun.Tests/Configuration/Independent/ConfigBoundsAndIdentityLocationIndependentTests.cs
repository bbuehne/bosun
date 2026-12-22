using Bosun.Configuration;
using Bosun.Tests.Configuration.Fakes;

namespace Bosun.Tests.Configuration.Independent;

/// <summary>
/// Independent test-author pass for bs-1jg, written from the maintainer's decision recorded on the
/// issue (2026-12-03) and docs/CONFIG-SCHEMA.md, not from the implementer's tests:
/// <list type="bullet">
/// <item><c>global.failures_before_unmount</c> at most 10 (<c>failures-before-unmount-too-large</c>),</item>
/// <item><c>global.probe_timeout_seconds</c> at most 30 (<c>probe-timeout-too-large</c>),</item>
/// <item><c>global.suspend_unmount_timeout_seconds</c> at most 10 (<c>suspend-unmount-timeout-too-large</c>),</item>
/// <item>an <c>identity_file</c> on a network or device path is rejected (<c>identity-file-network-path</c>),
/// and one on a drive letter a host mounts is rejected (<c>identity-file-on-mounted-drive</c>), in both
/// cases WITHOUT asking the file system about that path.</item>
/// </list>
/// </summary>
/// <remarks>
/// <para>
/// The identity-file existence check is always a recording fake (<see cref="ExistenceProbe"/>). It
/// answers "exists" only for the one known-good local key, so a rejected path that leaked into the
/// check would also surface as an extra <c>identity-file-not-found</c>. No test here touches a real
/// file, share or drive letter. <see cref="Path.GetFullPath(string)"/> is used in one property test as
/// a pure string computation (it resolves names; it does not open anything).
/// </para>
/// <para>
/// Theory parameters are readable case names, not the raw paths, because test runners mangle
/// backslash-heavy and non-ASCII display names.
/// </para>
/// </remarks>
public sealed class ConfigBoundsAndIdentityLocationIndependentTests
{
    // Rule ids from the specification.
    private const string FailuresTooLarge = "failures-before-unmount-too-large";
    private const string ProbeTimeoutTooLarge = "probe-timeout-too-large";
    private const string SuspendTimeoutTooLarge = "suspend-unmount-timeout-too-large";
    private const string NetworkPath = "identity-file-network-path";
    private const string OnMountedDrive = "identity-file-on-mounted-drive";
    private const string NotFound = "identity-file-not-found";

    // Pre-existing rule ids (minimum rules and the drive format rule) that the new rules must not disturb.
    private const string InvalidFailures = "invalid-failures-before-unmount";
    private const string InvalidProbeTimeout = "invalid-probe-timeout";
    private const string InvalidSuspendTimeout = "invalid-suspend-unmount-timeout";
    private const string InvalidDriveLetter = "invalid-drive-letter";
    private const string InvalidIdentityCharacters = "invalid-identity-file-characters";

    /// <summary>The only path the fake existence check reports as present. On C:, which no host can
    /// mount (A-C are reserved by the drive format rule).</summary>
    private const string GoodKey = @"C:\keys\id_ed25519";

    // The baseline's mounted letters. Q: and Y: are chosen so the test process's own working drive
    // (C: in practice) is never one of them.
    private const string PersistentDrive = "Q:";
    private const string OnDemandDrive = "Y:";

    // ===================================================================================
    // Fakes and builders
    // ===================================================================================

    /// <summary>Records every path the validator asks about. Answers true only for <see cref="GoodKey"/>.</summary>
    private sealed class ExistenceProbe
    {
        public List<string> Calls { get; } = [];

        public bool Exists(string path)
        {
            Calls.Add(path);
            return string.Equals(path, GoodKey, StringComparison.Ordinal);
        }
    }

    private static HostConfig NoneHost(string key, string identityFile = GoodKey, string? drive = null) => new()
    {
        Key = key,
        DisplayName = "Host " + key,
        Hostname = key + ".example.internal",
        Port = 22,
        User = "deploy-user",
        IdentityFile = identityFile,
        Mount = new MountConfig { Mode = MountMode.None, Drive = drive },
        Session = new SessionConfig(),
        Probe = new ProbeConfig { IntervalSeconds = 0, DeepProbe = false },
    };

    private static HostConfig MountingHost(string key, MountMode mode, string drive, string identityFile = GoodKey) =>
        NoneHost(key, identityFile) with
        {
            Mount = new MountConfig
            {
                Mode = mode,
                Drive = drive,
                RemotePath = "/srv/" + key,
                VfsCacheMode = "writes",
                NetworkMode = true,
                IdleUnmountSeconds = mode == MountMode.OnDemand ? 600 : 0,
            },
            Probe = new ProbeConfig { IntervalSeconds = mode == MountMode.Persistent ? 60 : 0, DeepProbe = true },
        };

    /// <summary>One persistent host on <see cref="PersistentDrive"/>, one on-demand host on
    /// <see cref="OnDemandDrive"/>, one shell-only host. All keys are <see cref="GoodKey"/>.</summary>
    private static List<HostConfig> BaselineHosts() =>
    [
        MountingHost("alpha", MountMode.Persistent, PersistentDrive),
        MountingHost("beta", MountMode.OnDemand, OnDemandDrive),
        NoneHost("gamma"),
    ];

    private static BosunConfig ConfigOf(GlobalConfig global, IEnumerable<HostConfig> hosts) => new()
    {
        Global = global,
        Hosts = hosts.ToDictionary(h => h.Key, h => h),
    };

    private static BosunConfig BaselineWith(GlobalConfig global) => ConfigOf(global, BaselineHosts());

    /// <summary>Baseline hosts, with the shell-only host <c>gamma</c>'s key replaced.</summary>
    private static BosunConfig BaselineWithGammaKey(string identityFile)
    {
        var hosts = BaselineHosts();
        hosts[2] = NoneHost("gamma", identityFile);
        return ConfigOf(new GlobalConfig(), hosts);
    }

    private static string Describe(ConfigValidationResult result) =>
        result.IsValid ? "(no errors)" : string.Join(" | ", result.Errors.Select(e => $"{e.Rule}: {e.Message}"));

    private static void AssertClean(ConfigValidationResult result) =>
        Assert.True(result.IsValid, Describe(result));

    private static void AssertSingleRule(ConfigValidationResult result, string expectedRule)
    {
        Assert.False(result.IsValid, $"expected {expectedRule}, but the config was accepted");
        Assert.True(
            result.Errors.Count == 1 && result.Errors[0].Rule == expectedRule,
            $"expected exactly one {expectedRule}; got {Describe(result)}");
    }

    private static void AssertNeverAsked(ExistenceProbe probe, string path) =>
        Assert.False(
            probe.Calls.Contains(path, StringComparer.OrdinalIgnoreCase),
            $"the validator asked the file system about '{path}'; calls were: {string.Join(", ", probe.Calls)}");

    // ===================================================================================
    // Baselines
    // ===================================================================================

    [Fact]
    public void Baseline_IsValid_AndEveryHostsKeyIsChecked()
    {
        // Bug class: a baseline that is itself invalid would let "exactly one error" pass for the
        // wrong reason. Also pins that C:\ keys (a letter nobody may mount) still get the check.
        var probe = new ExistenceProbe();
        AssertClean(ConfigValidator.Validate(BaselineWith(new GlobalConfig()), probe.Exists));
        Assert.Equal(3, probe.Calls.Count);
        Assert.All(probe.Calls, c => Assert.Equal(GoodKey, c));
    }

    [Fact]
    public void Defaults_Are3_5_3_AndProduceNoErrors()
    {
        // Spec: defaults 3 / 5 / 3 produce no errors. Bug class: a maximum set below a default.
        var global = new GlobalConfig();
        Assert.Equal(3, global.FailuresBeforeUnmount);
        Assert.Equal(5, global.ProbeTimeoutSeconds);
        Assert.Equal(3, global.SuspendUnmountTimeoutSeconds);
        AssertClean(ConfigValidator.Validate(BaselineWith(global), new ExistenceProbe().Exists));
    }

    [Fact]
    public void Defaults_ParsedFromTomlWithNoGlobalTable_ProduceNoErrors()
    {
        // Same guarantee via the parser: absent [global] binds the defaults, which must validate.
        var config = ConfigParser.Parse(StoreToml.Replace(GlobalBlock, string.Empty, StringComparison.Ordinal));
        AssertClean(ConfigValidator.Validate(config, new ExistenceProbe().Exists));
    }

    // ===================================================================================
    // failures_before_unmount: 1..10
    // ===================================================================================

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(9)]
    [InlineData(10)]
    public void FailuresBeforeUnmount_WithinRange_IsAccepted(int value)
    {
        // Bug class: off-by-one at the inclusive maximum (10 rejected by a '>= 10' comparison).
        AssertClean(ConfigValidator.Validate(BaselineWith(new GlobalConfig { FailuresBeforeUnmount = value }), new ExistenceProbe().Exists));
    }

    [Theory]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(1000)]
    [InlineData(int.MaxValue)]
    public void FailuresBeforeUnmount_AboveTen_IsRejectedWithItsOwnRule(int value)
    {
        // I2: a large threshold keeps a dead mount up long enough to hang Explorer. Bug classes: no
        // maximum, a maximum off by one, a rule id shared with the minimum rule, or an overflow that
        // lets int.MaxValue slip under the bound.
        AssertSingleRule(
            ConfigValidator.Validate(BaselineWith(new GlobalConfig { FailuresBeforeUnmount = value }), new ExistenceProbe().Exists),
            FailuresTooLarge);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void FailuresBeforeUnmount_BelowOne_KeepsTheMinimumRuleOnly(int value)
    {
        // The pre-existing minimum is unchanged. Bug class: the new maximum check also firing (or
        // replacing the minimum check) for out-of-range low values.
        AssertSingleRule(
            ConfigValidator.Validate(BaselineWith(new GlobalConfig { FailuresBeforeUnmount = value }), new ExistenceProbe().Exists),
            InvalidFailures);
    }

    // ===================================================================================
    // probe_timeout_seconds: 1..30
    // ===================================================================================

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(29)]
    [InlineData(30)]
    public void ProbeTimeout_WithinRange_IsAccepted(int value)
    {
        AssertClean(ConfigValidator.Validate(BaselineWith(new GlobalConfig { ProbeTimeoutSeconds = value }), new ExistenceProbe().Exists));
    }

    [Theory]
    [InlineData(31)]
    [InlineData(60)]
    [InlineData(3600)]
    [InlineData(int.MaxValue)]
    public void ProbeTimeout_AboveThirty_IsRejectedWithItsOwnRule(int value)
    {
        // A long timeout on one dead host stalls the serial probe channel for every host.
        AssertSingleRule(
            ConfigValidator.Validate(BaselineWith(new GlobalConfig { ProbeTimeoutSeconds = value }), new ExistenceProbe().Exists),
            ProbeTimeoutTooLarge);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void ProbeTimeout_ZeroOrNegative_KeepsTheMinimumRuleOnly(int value)
    {
        AssertSingleRule(
            ConfigValidator.Validate(BaselineWith(new GlobalConfig { ProbeTimeoutSeconds = value }), new ExistenceProbe().Exists),
            InvalidProbeTimeout);
    }

    // ===================================================================================
    // suspend_unmount_timeout_seconds: 1..10
    // ===================================================================================

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(9)]
    [InlineData(10)]
    public void SuspendUnmountTimeout_WithinRange_IsAccepted(int value)
    {
        AssertClean(ConfigValidator.Validate(BaselineWith(new GlobalConfig { SuspendUnmountTimeoutSeconds = value }), new ExistenceProbe().Exists));
    }

    [Theory]
    [InlineData(11)]
    [InlineData(30)]
    [InlineData(300)]
    [InlineData(int.MaxValue)]
    public void SuspendUnmountTimeout_AboveTen_IsRejectedWithItsOwnRule(int value)
    {
        // I8: a long wait blocks the SystemEvents thread far past Windows' ~2 s suspend allowance.
        AssertSingleRule(
            ConfigValidator.Validate(BaselineWith(new GlobalConfig { SuspendUnmountTimeoutSeconds = value }), new ExistenceProbe().Exists),
            SuspendTimeoutTooLarge);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void SuspendUnmountTimeout_ZeroOrNegative_KeepsTheMinimumRuleOnly(int value)
    {
        AssertSingleRule(
            ConfigValidator.Validate(BaselineWith(new GlobalConfig { SuspendUnmountTimeoutSeconds = value }), new ExistenceProbe().Exists),
            InvalidSuspendTimeout);
    }

    [Fact]
    public void AllThreeAtTheirMaximumTogether_IsAccepted()
    {
        // Bug class: an invented cross-field limit (e.g. on failures x timeout) that the spec does
        // not contain, or bounds that interfere with each other.
        var global = new GlobalConfig { FailuresBeforeUnmount = 10, ProbeTimeoutSeconds = 30, SuspendUnmountTimeoutSeconds = 10 };
        AssertClean(ConfigValidator.Validate(BaselineWith(global), new ExistenceProbe().Exists));
    }

    [Fact]
    public void AllThreeAboveTheirMaximum_ReportsThreeDistinctRules()
    {
        // Spec: each violation has its own rule id and all are reported. Bug class: the global
        // checks returning after the first violation, or two bounds sharing one rule id.
        var global = new GlobalConfig { FailuresBeforeUnmount = 11, ProbeTimeoutSeconds = 31, SuspendUnmountTimeoutSeconds = 11 };
        var result = ConfigValidator.Validate(BaselineWith(global), new ExistenceProbe().Exists);

        Assert.True(result.Errors.Count == 3, Describe(result));
        Assert.Equal(
            new[] { FailuresTooLarge, ProbeTimeoutTooLarge, SuspendTimeoutTooLarge }.Order(),
            result.Errors.Select(e => e.Rule).Order());
    }

    // ===================================================================================
    // identity_file: network and device paths
    // ===================================================================================

    private static readonly Dictionary<string, string> NetworkOrDevicePaths = new()
    {
        ["unc-backslashes"] = @"\\server\share\id_ed25519",
        ["unc-forward-slashes"] = "//server/share/id_ed25519",
        ["unc-mixed-back-then-forward"] = @"\/server\share\id_ed25519",
        ["unc-mixed-forward-then-back"] = @"/\server/share/id_ed25519",
        ["unc-server-only"] = @"\\server",
        ["unc-bare-double-slash"] = "//",
        ["unc-ip-literal"] = @"\\192.0.2.10\keys\id", // no admin-share "$": that is also refused by invalid-identity-file-characters (bs-98hb)
        ["unc-three-separators"] = @"\\\server\share\id",
        ["long-path-local-drive"] = @"\\?\C:\keys\id_ed25519",
        ["long-path-unc"] = @"\\?\UNC\server\share\id_ed25519",
        ["device-namespace-local-drive"] = @"\\.\C:\keys\id_ed25519",
        ["device-namespace-pipe"] = @"\\.\pipe\id",
        ["long-path-forward-slashes"] = "//?/C:/keys/id_ed25519",
        ["device-forward-slashes"] = "//./C:/keys/id_ed25519",
        ["globalroot-mup"] = @"\\?\GLOBALROOT\Device\Mup\server\share\id",
    };

    public static TheoryData<string> NetworkOrDevicePathNames => new(NetworkOrDevicePaths.Keys);

    [Theory]
    [MemberData(nameof(NetworkOrDevicePathNames))]
    public void IdentityFile_OnANetworkOrDevicePath_IsRejected_WithoutAskingTheFileSystem(string name)
    {
        // Spec: '\\' or '//' prefixed paths, device and long-path prefixes included, are rejected
        // with identity-file-network-path; the existence check is not called and not-found is not
        // reported. Bug classes: the existence check still runs first (File.Exists on an unreachable
        // share blocks), only one separator style is recognised, or not-found is reported as well.
        var path = NetworkOrDevicePaths[name];
        var probe = new ExistenceProbe();

        var result = ConfigValidator.Validate(BaselineWithGammaKey(path), probe.Exists);

        AssertSingleRule(result, NetworkPath);
        AssertNeverAsked(probe, path);
        Assert.Equal(2, probe.Calls.Count); // alpha and beta still checked
    }

    [Fact]
    public void IdentityFile_NtObjectPrefixToUnc_IsRejected_WithoutAskingTheFileSystem()
    {
        // \??\UNC\server\share\id begins with ONE backslash, but .NET treats '\??\' as an extended
        // (device) prefix and hands it to Windows unmodified, and Windows passes '\??\' paths straight
        // to the object manager, where \??\UNC is the network redirector. So File.Exists on it goes to
        // the network exactly like \\server\share\id. The spec rejects device prefixes for this
        // reason. Bug class: the "two leading separators" test is the whole check, so the NT form of a
        // UNC path walks past it into a blocking File.Exists.
        const string path = @"\??\UNC\server\share\id_ed25519";
        Assert.True(Path.IsPathFullyQualified(path), "precondition: .NET treats \\??\\ as a fully qualified device path");

        var probe = new ExistenceProbe();
        var result = ConfigValidator.Validate(BaselineWithGammaKey(path), probe.Exists);

        AssertNeverAsked(probe, path);
        AssertSingleRule(result, NetworkPath);
    }

    [Fact]
    public void IdentityFile_NtObjectPrefixToLocalDrive_IsRejectedLikeTheOtherDevicePrefixes()
    {
        // Same prefix to a local drive. The spec rejects \\?\C:\ and \\.\C:\ (device prefixes); \??\C:\
        // is the same thing in its NT spelling. Bug class: device-prefix handling that only knows the
        // two Win32 spellings.
        const string path = @"\??\C:\keys\id_ed25519";
        var probe = new ExistenceProbe();
        var result = ConfigValidator.Validate(BaselineWithGammaKey(path), probe.Exists);

        AssertNeverAsked(probe, path);
        AssertSingleRule(result, NetworkPath);
    }

    [Theory]
    [InlineData("tilde-slash-then-unc")]
    [InlineData("tilde-backslash-then-unc")]
    public void IdentityFile_WhoseTildeExpansionIsUnc_IsRejected_WithoutAskingTheFileSystem(string name)
    {
        // Spec: both rules look at the ~-expanded path. '~/' followed by a rooted UNC path expands
        // (Path.Combine semantics: a rooted second argument wins) to the UNC path itself. Bug class:
        // the location rules look at the literal text ("~/..." looks local) while the existence
        // check is handed the expanded UNC path.
        var path = name == "tilde-slash-then-unc" ? @"~/\\server\share\id" : @"~\\\server\share\id";
        var probe = new ExistenceProbe();

        var result = ConfigValidator.Validate(BaselineWithGammaKey(path), probe.Exists);

        Assert.DoesNotContain(probe.Calls, c => c.StartsWith(@"\\", StringComparison.Ordinal) || c.StartsWith("//", StringComparison.Ordinal));
        AssertSingleRule(result, NetworkPath);
    }

    [Fact]
    public void IdentityFile_UnderHome_IsCheckedAtItsExpandedPath()
    {
        // Spec: the existence check is called with the ~-expanded path. Bug class: the literal "~"
        // string handed to File.Exists (never found), or the expansion skipped by the new code path.
        const string path = "~/.ssh/id_ed25519";
        var probe = new ExistenceProbe();

        ConfigValidator.Validate(BaselineWithGammaKey(path), probe.Exists);

        var gammaCall = Assert.Single(probe.Calls, c => c != GoodKey);
        Assert.False(gammaCall.StartsWith('~'), $"existence check was given the unexpanded path '{gammaCall}'");
        Assert.EndsWith(Path.Combine(".ssh", "id_ed25519"), gammaCall.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase);
    }

    private static readonly Dictionary<string, string> LocalLookingPaths = new()
    {
        ["drive-c"] = @"C:\other\id_ed25519",
        ["drive-nobody-mounts"] = @"V:\keys\id_ed25519",
    };

    public static TheoryData<string> LocalLookingPathNames => new(LocalLookingPaths.Keys);

    [Theory]
    [MemberData(nameof(LocalLookingPathNames))]
    public void IdentityFile_OnAPathThatIsNeitherNetworkNorMounted_StillGetsTheExistenceCheck(string name)
    {
        // Spec: other identity paths still get the existence check (and so a missing one is
        // identity-file-not-found). Bug classes: an over-broad prefix test (one leading separator
        // treated as UNC; the letter 'Q' without a colon treated as drive Q:), or the existence
        // check dropped altogether by the new code.
        var path = LocalLookingPaths[name];
        var probe = new ExistenceProbe();

        var result = ConfigValidator.Validate(BaselineWithGammaKey(path), probe.Exists);

        Assert.Contains(path, probe.Calls);
        AssertSingleRule(result, NotFound);
    }

    private static readonly Dictionary<string, string> NotAbsolutePaths = new()
    {
        ["root-relative-backslash"] = @"\keys\id_ed25519",
        ["root-relative-slash"] = "/keys/id_ed25519",
        ["relative"] = @"keys\id_ed25519",
        ["letter-without-colon"] = @"Q\keys\id_ed25519",
    };

    public static TheoryData<string> NotAbsolutePathNames => new(NotAbsolutePaths.Keys);

    [Theory]
    [MemberData(nameof(NotAbsolutePathNames))]
    public void IdentityFile_ThatIsNotAbsolute_IsRejected_WithoutAskingTheFileSystem(string name)
    {
        // bs-98hb: Bosun, ssh and rclone resolve a relative path against three different folders.
        // One leading separator and a bare drive letter are not absolute on Windows either.
        var path = NotAbsolutePaths[name];
        var probe = new ExistenceProbe();

        var result = ConfigValidator.Validate(BaselineWithGammaKey(path), probe.Exists);

        AssertSingleRule(result, "identity-file-not-absolute");
        AssertNeverAsked(probe, path);
    }

    [Fact]
    public void IdentityFile_NetworkPathOnOneHost_DoesNotStopTheCheckOnAnother()
    {
        // Bug class: rejecting one host's path short-circuits the identity validation of the rest
        // (an early return out of the host loop).
        var hosts = BaselineHosts();
        hosts[2] = NoneHost("gamma", @"\\server\share\id");
        hosts.Add(NoneHost("delta", @"C:\keys\missing"));
        var probe = new ExistenceProbe();

        var result = ConfigValidator.Validate(ConfigOf(new GlobalConfig(), hosts), probe.Exists);

        Assert.True(result.Errors.Count == 2, Describe(result));
        Assert.Contains(result.Errors, e => e.Rule == NetworkPath);
        Assert.Contains(result.Errors, e => e.Rule == NotFound);
        Assert.Contains(@"C:\keys\missing", probe.Calls);
    }

    [Fact]
    public void IdentityFile_NetworkPathWithABadCharacter_ReportsBothRules()
    {
        // Spec: each violation its own rule, all reported. '!' trips invalid-identity-file-characters
        // independently of the location. Bug class: one identity rule suppressing the other.
        const string path = @"\\server\share\wow!\id";
        var probe = new ExistenceProbe();

        var result = ConfigValidator.Validate(BaselineWithGammaKey(path), probe.Exists);

        AssertNeverAsked(probe, path);
        Assert.True(result.Errors.Count == 2, Describe(result));
        Assert.Contains(result.Errors, e => e.Rule == NetworkPath);
        Assert.Contains(result.Errors, e => e.Rule == InvalidIdentityCharacters);
    }

    // ===================================================================================
    // identity_file: a drive letter a host mounts
    // ===================================================================================

    private static readonly Dictionary<string, string> OnPersistentDrivePaths = new()
    {
        ["upper-backslash"] = @"Q:\keys\id_ed25519",
        ["lower-backslash"] = @"q:\keys\id_ed25519",
        ["upper-slash"] = "Q:/keys/id_ed25519",
        ["lower-slash"] = "q:/keys/id_ed25519",
        ["mixed-separators"] = @"Q:/keys\id_ed25519",
        ["drive-relative"] = "Q:id_ed25519",
        ["drive-relative-lower"] = "q:id_ed25519",
        ["drive-alone"] = "Q:",
        ["drive-root-dot"] = @"Q:\.",
        ["doubled-separator"] = @"Q:\\keys\\id_ed25519",
    };

    public static TheoryData<string> OnPersistentDrivePathNames => new(OnPersistentDrivePaths.Keys);

    [Theory]
    [MemberData(nameof(OnPersistentDrivePathNames))]
    public void IdentityFile_OnTheDriveAPersistentHostMounts_IsRejected_WithoutAskingTheFileSystem(string name)
    {
        // Spec: a path on a drive letter any host mounts is rejected with
        // identity-file-on-mounted-drive and never handed to the existence check. Case-insensitive,
        // either separator, drive-relative and bare-letter forms included. Bug classes: a
        // case-sensitive letter compare, requiring a separator after the colon, or checking before
        // rejecting (File.Exists on a dead mount blocks).
        var path = OnPersistentDrivePaths[name];
        var probe = new ExistenceProbe();

        var result = ConfigValidator.Validate(BaselineWithGammaKey(path), probe.Exists);

        AssertSingleRule(result, OnMountedDrive);
        AssertNeverAsked(probe, path);
    }

    [Fact]
    public void IdentityFile_OnTheDriveAnOnDemandHostMounts_IsRejected()
    {
        // On-demand hosts mount too (from the tray). Bug class: only Persistent counted as mounting.
        const string path = @"Y:\keys\id_ed25519";
        var probe = new ExistenceProbe();

        var result = ConfigValidator.Validate(BaselineWithGammaKey(path), probe.Exists);

        AssertSingleRule(result, OnMountedDrive);
        AssertNeverAsked(probe, path);
    }

    [Theory]
    [InlineData(MountMode.Persistent)]
    [InlineData(MountMode.OnDemand)]
    public void IdentityFile_OnItsOwnHostsDrive_IsRejected(MountMode mode)
    {
        // A key needed to make a mount cannot live on that mount. Bug class: the mounted set built
        // from "other hosts" only, excluding the host being validated.
        const string path = @"X:\keys\id_ed25519";
        var hosts = BaselineHosts();
        hosts.Add(MountingHost("self", mode, "X:", path));
        var probe = new ExistenceProbe();

        var result = ConfigValidator.Validate(ConfigOf(new GlobalConfig(), hosts), probe.Exists);

        AssertSingleRule(result, OnMountedDrive);
        AssertNeverAsked(probe, path);
    }

    [Fact]
    public void IdentityFile_OnTheLetterOfAShellOnlyHost_IsChecked_NotRejected()
    {
        // Spec: a mode = "none" host mounts nothing, even with a well-formed drive written down.
        // Bug class: the mounted set built from every host's drive field regardless of mode.
        const string path = @"X:\keys\id_ed25519";
        var hosts = BaselineHosts();
        hosts[2] = NoneHost("gamma", path);
        hosts.Add(NoneHost("shellonly", GoodKey, drive: "X:"));
        var probe = new ExistenceProbe();

        var result = ConfigValidator.Validate(ConfigOf(new GlobalConfig(), hosts), probe.Exists);

        Assert.Contains(path, probe.Calls);
        AssertSingleRule(result, NotFound);
    }

    private static readonly Dictionary<string, (string Drive, string KeyPath)> MalformedDrives = new()
    {
        // A malformed drive fails the format rule, so it can never be mounted and must not claim a
        // letter for this rule. C: matters most: counting it would reject every key under C:\.
        ["reserved-c"] = ("C:", @"C:\keys\id_other"),
        ["no-colon"] = ("W", @"W:\keys\id_ed25519"),
        ["trailing-backslash"] = (@"W:\", @"W:\keys\id_ed25519"),
        ["two-letters"] = ("WW:", @"W:\keys\id_ed25519"),
        ["leading-space"] = (" W:", @"W:\keys\id_ed25519"),
        ["trailing-space"] = ("W: ", @"W:\keys\id_ed25519"),
        ["digit"] = ("1:", @"C:\keys\id_digit"), // a "1:\..." key is not absolute (bs-98hb), so the key sits on C:
    };

    public static TheoryData<string> MalformedDriveNames => new(MalformedDrives.Keys);

    [Theory]
    [MemberData(nameof(MalformedDriveNames))]
    public void IdentityFile_OnTheLetterOfAMalformedDrive_IsNotTreatedAsMounted(string name)
    {
        // Spec (implementer's documented interpretation, which I agree with): "a host mounts" means
        // mode != none AND a well-formed drive. The malformed host reports invalid-drive-letter; the
        // key on that letter is checked normally. Bug classes: a lenient parse of the drive field
        // (first character, trimmed) that disagrees with the format rule, or C: being "mounted".
        var (drive, keyPath) = MalformedDrives[name];
        var hosts = BaselineHosts();
        hosts.Add(MountingHost("broken", MountMode.Persistent, drive));
        hosts[2] = NoneHost("gamma", keyPath);
        var probe = new ExistenceProbe();

        var result = ConfigValidator.Validate(ConfigOf(new GlobalConfig(), hosts), probe.Exists);

        Assert.Contains(keyPath, probe.Calls);
        Assert.DoesNotContain(result.Errors, e => e.Rule == OnMountedDrive);
        Assert.Contains(result.Errors, e => e.Rule == InvalidDriveLetter);
        Assert.Contains(result.Errors, e => e.Rule == NotFound);
    }

    [Fact]
    public void LowercaseDriveInMountConfig_CountsAsMounted_ExactlyWhenTheFormatRuleAcceptsIt()
    {
        // The mounted-letter set and the drive format rule must agree on what a well-formed drive is
        // (docs: "as for drive-collision"). If 'w:' passes the format rule, Bosun will mount W:, so a
        // key on W:\ must be refused; if it fails the format rule, nothing mounts and the key is
        // checked. Bug class: the two rules normalising case differently, so a mountable lowercase
        // drive does not protect against keys on it.
        const string keyPath = @"W:\keys\id_ed25519";
        var hosts = BaselineHosts();
        hosts.Add(MountingHost("lower", MountMode.Persistent, "w:"));
        hosts[2] = NoneHost("gamma", keyPath);
        var probe = new ExistenceProbe();

        var result = ConfigValidator.Validate(ConfigOf(new GlobalConfig(), hosts), probe.Exists);

        var driveAccepted = !result.Errors.Any(e => e.Rule == InvalidDriveLetter);
        var keyRejectedAsMounted = result.Errors.Any(e => e.Rule == OnMountedDrive);
        Assert.True(
            driveAccepted == keyRejectedAsMounted,
            $"drive 'w:' accepted by the format rule: {driveAccepted}; key on W: treated as mounted: {keyRejectedAsMounted}. {Describe(result)}");
        if (keyRejectedAsMounted)
        {
            AssertNeverAsked(probe, keyPath);
        }
    }

    // ===================================================================================
    // The no-file-system-access guarantee, as a property over hostile spellings
    // ===================================================================================

    private static readonly string[] HostileIdentitySpellings =
    [
        @"\\server\share\id",
        "//server/share/id",
        @"\/server/share/id",
        @"\\?\UNC\server\share\id",
        @"\\?\Q:\keys\id",
        @"\\.\Q:\keys\id",
        @"\??\UNC\server\share\id",
        @"\??\Q:\keys\id",
        "/??/UNC/server/share/id",
        @"~/\\server\share\id",
        @"~\Q:\keys\id",
        "~/Q:id",
        @" \\server\share\id",
        "\t//server/share/id",
        "\u2215\u2215server\u2215share\u2215id", // DIVISION SLASH
        "\uFF0F\uFF0Fserver\uFF0Fshare\uFF0Fid", // FULLWIDTH SOLIDUS
        "\u29F5\u29F5server\u29F5share\u29F5id", // REVERSE SOLIDUS OPERATOR
        "Q:id",
        "q:",
        @"Y:/keys\id",
        @"\keys\id",
        "keys/id",
    ];

    [Fact]
    public void ExistenceCheck_IsNeverAskedAboutAPathWindowsResolvesToTheNetworkADeviceOrAMountedDrive()
    {
        // The guarantee the spec exists for: whatever spelling a user writes, the validator never
        // hands File.Exists a path that Windows will resolve to a share, a device namespace, or a
        // drive Bosun mounts. Path.GetFullPath here is a string computation (no I/O) that mirrors what
        // File.Exists would resolve. Look-alike slashes and leading whitespace are included to show
        // they resolve locally (not a bypass) while the real bypass, '\??\', does not. Bug class: a
        // prefix test that does not match how Windows actually resolves the path.
        var mounted = new[] { PersistentDrive, OnDemandDrive };
        var offending = new List<string>();

        foreach (var spelling in HostileIdentitySpellings)
        {
            var probe = new ExistenceProbe();
            ConfigValidator.Validate(BaselineWithGammaKey(spelling), probe.Exists);

            foreach (var asked in probe.Calls.Where(c => c != GoodKey))
            {
                var resolved = Path.GetFullPath(asked);
                var isNetworkOrDevice = resolved.StartsWith(@"\\", StringComparison.Ordinal) || resolved.StartsWith(@"\??\", StringComparison.Ordinal);
                var isOnMountedDrive = mounted.Any(d => resolved.StartsWith(d, StringComparison.OrdinalIgnoreCase));
                if (isNetworkOrDevice || isOnMountedDrive)
                {
                    offending.Add($"'{spelling}' -> asked '{asked}' -> resolves to '{resolved}'");
                }
            }
        }

        Assert.True(offending.Count == 0, "existence check reached a blocking location:\n" + string.Join("\n", offending));
    }

    // ===================================================================================
    // Several violations together
    // ===================================================================================

    [Fact]
    public void EveryNewViolationAtOnce_IsReportedUnderItsOwnRule()
    {
        // Spec: a config with several violations reports all of them. Bug class: the identity rules
        // and the global bounds sharing an early exit, or one identity rule masking the other.
        var hosts = BaselineHosts();
        hosts[2] = NoneHost("gamma", @"\\server\share\id");
        hosts.Add(NoneHost("delta", @"Q:\keys\id"));
        var global = new GlobalConfig { FailuresBeforeUnmount = 11, ProbeTimeoutSeconds = 31, SuspendUnmountTimeoutSeconds = 11 };
        var probe = new ExistenceProbe();

        var result = ConfigValidator.Validate(ConfigOf(global, hosts), probe.Exists);

        Assert.True(result.Errors.Count == 5, Describe(result));
        Assert.Equal(
            new[] { FailuresTooLarge, ProbeTimeoutTooLarge, SuspendTimeoutTooLarge, NetworkPath, OnMountedDrive }.Order(),
            result.Errors.Select(e => e.Rule).Order());
        AssertNeverAsked(probe, @"\\server\share\id");
        AssertNeverAsked(probe, @"Q:\keys\id");
    }

    // ===================================================================================
    // End to end through the store: rejected whole, previous kept, no file-system lookup
    // ===================================================================================

    private const string GlobalBlock = """
        [global]
        failures_before_unmount         = 3
        probe_timeout_seconds           = 5
        suspend_unmount_timeout_seconds = 3


        """;

    private const string StoreToml = GlobalBlock + """
        [hosts.files]
        display_name  = "Files"
        hostname      = "files.example.internal"
        port          = 22
        user          = "deploy-user"
        identity_file = 'C:\keys\id_ed25519'

          [hosts.files.mount]
          mode                 = "persistent"
          drive                = "Q:"
          remote_path          = "/srv/files"
          vfs_cache_mode       = "writes"
          network_mode         = true
          idle_unmount_seconds = 0

          [hosts.files.probe]
          interval_seconds = 60
          deep_probe       = true

        [hosts.jump]
        display_name  = "Jump"
        hostname      = "jump.example.internal"
        port          = 22
        user          = "deploy-user"
        identity_file = 'C:\keys\id_ed25519'

          [hosts.jump.mount]
          mode = "none"

          [hosts.jump.probe]
          interval_seconds = 0
          deep_probe       = false
        """;

    private const string JumpKeyLine = "user          = \"deploy-user\"\nidentity_file = 'C:\\keys\\id_ed25519'\n\n  [hosts.jump.mount]";

    public static TheoryData<string, string, string> RejectedTomlEdits => new()
    {
        { "failures-11", "failures_before_unmount         = 3", "failures_before_unmount         = 11" },
        { "probe-timeout-31", "probe_timeout_seconds           = 5", "probe_timeout_seconds           = 31" },
        { "suspend-timeout-11", "suspend_unmount_timeout_seconds = 3", "suspend_unmount_timeout_seconds = 11" },
        { "identity-unc", JumpKeyLine, JumpKeyLine.Replace(@"'C:\keys\id_ed25519'", @"'\\server\share\id'", StringComparison.Ordinal) },
        { "identity-on-mounted-drive", JumpKeyLine, JumpKeyLine.Replace(@"'C:\keys\id_ed25519'", @"'q:/keys/id'", StringComparison.Ordinal) },
    };

    [Theory]
    [MemberData(nameof(RejectedTomlEdits))]
    public void Reload_ViolatingANewRule_RejectsTheWholeConfig_KeepsThePrevious_AndNeverLooksUpTheBadPath(string name, string find, string replace)
    {
        // Spec: validation rejects the whole config and retains the previous one. Bug classes: the
        // new rules not reached on the reload path, or the store's own existence check touching a
        // share or a mounted drive before the validator rejects it.
        var edited = StoreToml.ReplaceLineEndings("\n").Replace(find, replace, StringComparison.Ordinal);
        Assert.True(edited != StoreToml.ReplaceLineEndings("\n"), $"test setup: edit '{name}' did not apply");

        var probe = new ExistenceProbe();
        var reader = new FakeConfigFileReader { Content = StoreToml };
        var watcher = new FakeConfigFileWatcher();
        var time = new FakeTimeProvider();
        var options = new HostConfigStoreOptions();
        using var store = HostConfigStore.Load("hosts.toml", reader, watcher, time, probe.Exists, options);
        var before = store.Current;
        var failures = new List<ConfigReloadFailedEventArgs>();
        store.ConfigReloadFailed += (_, e) => failures.Add(e);

        reader.Content = edited;
        watcher.RaiseChanged();
        time.Advance(options.DebounceDelay);

        Assert.Same(before, store.Current);
        var failure = Assert.Single(failures);
        Assert.Equal(ConfigReloadFailureReason.ValidationFailed, failure.Reason);
        Assert.NotEmpty(failure.Errors);
        Assert.All(probe.Calls, c => Assert.Equal(GoodKey, c));
    }

    [Fact]
    public void StoreToml_IsAcceptedAsIs()
    {
        // Guards the theory above: "previous kept" is meaningless if the starting config is invalid.
        AssertClean(ConfigValidator.Validate(ConfigParser.Parse(StoreToml), new ExistenceProbe().Exists));
    }
}
