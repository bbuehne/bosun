using Bosun.Configuration;

namespace Bosun.Tests.Configuration;

/// <summary>
/// bs-1jg: the documented upper bounds on the three [global] timing values, and the identity_file
/// rules that refuse UNC paths and paths on a drive some host mounts without ever calling the
/// existence check. Every identity-file test that is not about the check itself injects a fake
/// that throws if called, so nothing here touches the file system.
/// </summary>
public sealed class ConfigValidatorBoundsTests
{
    private static readonly Func<string, bool> AlwaysExists = _ => true;

    // -- global.failures_before_unmount ---------------------------------------------------------

    [Fact]
    public void FailuresBeforeUnmount_AtTheMaximum_IsAccepted() =>
        Assert.True(ValidateGlobal(g => g with { FailuresBeforeUnmount = 10 }).IsValid);

    [Theory]
    [InlineData(11)]
    [InlineData(1000)]
    [InlineData(int.MaxValue)]
    public void FailuresBeforeUnmount_AboveTheMaximum_IsRejectedWithItsOwnRule(int value)
    {
        var result = ValidateGlobal(g => g with { FailuresBeforeUnmount = value });

        var error = Assert.Single(result.Errors);
        Assert.Equal("failures-before-unmount-too-large", error.Rule);
        Assert.Contains("global.failures_before_unmount", error.Message);
        Assert.Contains($"(got {value})", error.Message);
    }

    [Fact]
    public void FailuresBeforeUnmount_BelowTheMinimum_StillFailsTheMinimumRule()
    {
        var error = Assert.Single(ValidateGlobal(g => g with { FailuresBeforeUnmount = 0 }).Errors);

        Assert.Equal("invalid-failures-before-unmount", error.Rule);
    }

    // -- global.probe_timeout_seconds -----------------------------------------------------------

    [Fact]
    public void ProbeTimeout_AtTheMaximum_IsAccepted() =>
        Assert.True(ValidateGlobal(g => g with { ProbeTimeoutSeconds = 30 }).IsValid);

    [Theory]
    [InlineData(31)]
    [InlineData(600)]
    [InlineData(int.MaxValue)]
    public void ProbeTimeout_AboveTheMaximum_IsRejectedWithItsOwnRule(int value)
    {
        var result = ValidateGlobal(g => g with { ProbeTimeoutSeconds = value });

        var error = Assert.Single(result.Errors);
        Assert.Equal("probe-timeout-too-large", error.Rule);
        Assert.Contains("global.probe_timeout_seconds", error.Message);
    }

    [Fact]
    public void ProbeTimeout_BelowTheMinimum_StillFailsTheMinimumRule()
    {
        var error = Assert.Single(ValidateGlobal(g => g with { ProbeTimeoutSeconds = 0 }).Errors);

        Assert.Equal("invalid-probe-timeout", error.Rule);
    }

    // -- global.suspend_unmount_timeout_seconds -------------------------------------------------

    [Fact]
    public void SuspendUnmountTimeout_AtTheMaximum_IsAccepted() =>
        Assert.True(ValidateGlobal(g => g with { SuspendUnmountTimeoutSeconds = 10 }).IsValid);

    [Theory]
    [InlineData(11)]
    [InlineData(300)]
    [InlineData(int.MaxValue)]
    public void SuspendUnmountTimeout_AboveTheMaximum_IsRejectedWithItsOwnRule(int value)
    {
        var result = ValidateGlobal(g => g with { SuspendUnmountTimeoutSeconds = value });

        var error = Assert.Single(result.Errors);
        Assert.Equal("suspend-unmount-timeout-too-large", error.Rule);
        Assert.Contains("global.suspend_unmount_timeout_seconds", error.Message);
    }

    [Fact]
    public void SuspendUnmountTimeout_BelowTheMinimum_StillFailsTheMinimumRule()
    {
        var error = Assert.Single(ValidateGlobal(g => g with { SuspendUnmountTimeoutSeconds = 0 }).Errors);

        Assert.Equal("invalid-suspend-unmount-timeout", error.Rule);
    }

    [Fact]
    public void TheDefaults_AreWithinEveryBound()
    {
        var global = new GlobalConfig();
        Assert.Equal(3, global.FailuresBeforeUnmount);
        Assert.Equal(5, global.ProbeTimeoutSeconds);
        Assert.Equal(3, global.SuspendUnmountTimeoutSeconds);

        Assert.True(ValidateGlobal(g => g).IsValid);
    }

    [Fact]
    public void AllThreeBoundsViolatedTogether_AreAllReported()
    {
        var result = ValidateGlobal(g => g with
        {
            FailuresBeforeUnmount = 11,
            ProbeTimeoutSeconds = 31,
            SuspendUnmountTimeoutSeconds = 11,
        });

        Assert.Equal(
            ["failures-before-unmount-too-large", "probe-timeout-too-large", "suspend-unmount-timeout-too-large"],
            Rules(result));
    }

    // -- identity_file: UNC and device paths ----------------------------------------------------

    [Theory]
    [InlineData(@"\\server\share\id_ed25519")]
    [InlineData("//server/share/id_ed25519")]
    [InlineData(@"\\?\C:\keys\id_ed25519")]
    [InlineData(@"\\.\C:\keys\id_ed25519")]
    [InlineData(@"\\?\UNC\server\share\id_ed25519")]
    [InlineData(@"\/server\share\id")] // mixed separators are UNC to Windows too
    [InlineData(@"/\server/share/id")]
    public void IdentityFile_UncOrDevicePath_IsRejectedWithoutCallingTheExistenceCheck(string path)
    {
        var result = Validate(h => h with { IdentityFile = path }, ThrowingExistenceCheck);

        var error = Assert.Single(result.Errors);
        Assert.Equal("identity-file-network-path", error.Rule);
        Assert.StartsWith("hosts.host-a: identity_file", error.Message);
    }

    [Theory]
    [InlineData(@"C:\keys\id")]
    [InlineData("C:/keys/id")]
    public void IdentityFile_LocalAbsolutePath_IsNotTreatedAsUnc(string path)
    {
        var calls = new List<string>();

        var result = Validate(h => h with { IdentityFile = path }, p => { calls.Add(p); return true; });

        Assert.True(result.IsValid);
        Assert.Equal([path], calls);
    }

    [Theory]
    [InlineData(@"\keys\id")] // rooted on the current drive: not UNC, but not absolute either (bs-98hb)
    [InlineData("/keys/id")]
    public void IdentityFile_SingleLeadingSeparator_IsNotUncButIsNotAbsolute(string path)
    {
        var result = Validate(h => h with { IdentityFile = path }, ThrowingExistenceCheck);

        Assert.Equal("identity-file-not-absolute", Assert.Single(result.Errors).Rule);
    }

    [Fact]
    public void IdentityFile_TildeExpansionThatProducesAUncPath_IsRejectedWithoutCallingTheExistenceCheck()
    {
        // Path.Combine returns a rooted second argument unchanged, so this expands to a UNC path
        // even though the raw value does not start with two separators.
        var result = Validate(h => h with { IdentityFile = @"~\\\server\share\id" }, ThrowingExistenceCheck);

        Assert.Equal("identity-file-network-path", Assert.Single(result.Errors).Rule);
    }

    // -- identity_file: a drive some host mounts ------------------------------------------------

    [Theory]
    [InlineData(@"Z:\keys\id_ed25519")]
    [InlineData("z:/keys/id_ed25519")]
    [InlineData(@"z:\keys\id_ed25519")]
    [InlineData("Z:/keys/id_ed25519")]
    [InlineData("Z:id_ed25519")] // drive-relative
    public void IdentityFile_OnAMountedDrive_IsRejectedWithoutCallingTheExistenceCheck(string path)
    {
        var result = Validate(
            h => h with { IdentityFile = path },
            ThrowingExistenceCheck,
            mountDrive: "Z:");

        var error = Assert.Single(result.Errors);
        Assert.Equal("identity-file-on-mounted-drive", error.Rule);
        Assert.Contains("Z:", error.Message);
    }

    [Fact]
    public void IdentityFile_OnAnInvalidlyConfiguredDriveLetter_IsNotCountedAsMounted()
    {
        // drive = "C:" is already invalid-drive-letter (nothing can mount there); it must not also
        // make every key under C:\ an identity-file-on-mounted-drive error.
        var result = Validate(
            h => h with { IdentityFile = @"C:\keys\id" },
            p => true,
            mountDrive: "C:");

        var error = Assert.Single(result.Errors);
        Assert.Equal("invalid-drive-letter", error.Rule);
    }

    [Fact]
    public void IdentityFile_OnTheHostsOwnMountedDrive_IsRejected()
    {
        // The case that deadlocks hardest: the key needed to make the mount lives on the mount.
        var result = Validate(
            h => h with { IdentityFile = @"N:\keys\id" },
            ThrowingExistenceCheck);

        Assert.Equal("identity-file-on-mounted-drive", Assert.Single(result.Errors).Rule);
    }

    [Fact]
    public void IdentityFile_OnADriveMountedByADifferentHost_IsRejected()
    {
        var config = Config(
            Host("host-a", drive: "N:", identityFile: @"X:\keys\id"),
            Host("host-b", drive: "X:", identityFile: @"C:\keys\id"));

        var result = ConfigValidator.Validate(
            config,
            p => p == @"C:\keys\id" ? true : throw new InvalidOperationException(p));

        var error = Assert.Single(result.Errors);
        Assert.Equal("identity-file-on-mounted-drive", error.Rule);
        Assert.StartsWith("hosts.host-a:", error.Message);
    }

    [Fact]
    public void IdentityFile_OnADriveNoHostMounts_PassesThroughToTheExistenceCheck()
    {
        var calls = new List<string>();

        var result = Validate(h => h with { IdentityFile = @"C:\keys\id" }, p => { calls.Add(p); return true; });

        Assert.True(result.IsValid);
        Assert.Equal([@"C:\keys\id"], calls);
    }

    [Fact]
    public void IdentityFile_OnANonMountedDrive_StillReportsNotFoundWhenTheCheckSaysSo()
    {
        var result = Validate(h => h with { IdentityFile = @"C:\keys\id" }, _ => false);

        Assert.Equal("identity-file-not-found", Assert.Single(result.Errors).Rule);
    }

    [Fact]
    public void IdentityFile_OnTheDriveOfAModeNoneHost_IsNotTreatedAsMounted()
    {
        // Same population as drive-collision: a mode = "none" host mounts nothing.
        var config = Config(
            Host("host-a", drive: "N:", identityFile: @"Y:\keys\id"),
            Host("host-b", drive: "Y:", identityFile: @"C:\keys\id", mode: MountMode.None));
        var calls = new List<string>();

        var result = ConfigValidator.Validate(config, p => { calls.Add(p); return true; });

        Assert.True(result.IsValid);
        Assert.Contains(@"Y:\keys\id", calls);
    }

    [Fact]
    public void IdentityFile_ColonNotInSecondPosition_IsNotADriveLetterPath()
    {
        var calls = new List<string>();

        var result = Validate(h => h with { IdentityFile = @"C:\keys:id" }, p => { calls.Add(p); return true; });

        Assert.True(result.IsValid);
        Assert.Single(calls);
    }

    // -- together -------------------------------------------------------------------------------

    [Fact]
    public void IdentityFileRulesAndGlobalBounds_AreReportedTogether()
    {
        var config = Config(
            Host("host-a", drive: "N:", identityFile: @"\\server\share\id"),
            Host("host-b", drive: "O:", identityFile: @"N:\keys\id"),
            Host("host-c", drive: "P:", identityFile: @"C:\keys\id"));
        config = config with
        {
            Global = config.Global with { FailuresBeforeUnmount = 11, ProbeTimeoutSeconds = 31, SuspendUnmountTimeoutSeconds = 11 },
        };
        var calls = new List<string>();

        var result = ConfigValidator.Validate(config, p => { calls.Add(p); return false; });

        Assert.Equal(
            [
                "failures-before-unmount-too-large",
                "identity-file-network-path",
                "identity-file-not-found",
                "identity-file-on-mounted-drive",
                "probe-timeout-too-large",
                "suspend-unmount-timeout-too-large",
            ],
            Rules(result));
        Assert.Equal([@"C:\keys\id"], calls);
    }

    [Fact]
    public void IdentityFileRule_CombinesWithTheCharacterRule()
    {
        // A UNC path with '%' trips both its own rule and the cmd.exe-safety rule; neither hides the other.
        var result = Validate(h => h with { IdentityFile = @"\\server\100%\id" }, ThrowingExistenceCheck);

        Assert.Equal(["identity-file-network-path", "invalid-identity-file-characters"], Rules(result));
    }

    // -- fixtures -------------------------------------------------------------------------------

    private const string DefaultKey = @"C:\keys\id";

    // Throws for every path except the default key, which the fixture's other (innocent) hosts use.
    private static bool ThrowingExistenceCheck(string path) =>
        path == DefaultKey
            ? true
            : throw new InvalidOperationException($"the identity-file existence check must not be called (got '{path}')");

    private static string[] Rules(ConfigValidationResult result) =>
        result.Errors.Select(e => e.Rule).OrderBy(r => r, StringComparer.Ordinal).ToArray();

    private static ConfigValidationResult ValidateGlobal(Func<GlobalConfig, GlobalConfig> mutate)
    {
        var config = Config(Host("host-a", drive: "N:", identityFile: @"C:\keys\id"));
        return ConfigValidator.Validate(config with { Global = mutate(config.Global) }, AlwaysExists);
    }

    /// <summary>One host named host-a on N:, plus (when <paramref name="mountDrive"/> is given) a
    /// second host host-b that mounts that letter.</summary>
    private static ConfigValidationResult Validate(
        Func<HostConfig, HostConfig> mutate,
        Func<string, bool> identityFileExists,
        string? mountDrive = null)
    {
        var hosts = new List<HostConfig> { mutate(Host("host-a", drive: "N:", identityFile: @"C:\keys\id")) };
        if (mountDrive is not null)
        {
            hosts.Add(Host("host-b", drive: mountDrive, identityFile: @"C:\keys\id"));
        }

        return ConfigValidator.Validate(Config(hosts.ToArray()), identityFileExists);
    }

    private static BosunConfig Config(params HostConfig[] hosts) => new()
    {
        Global = new GlobalConfig(),
        Hosts = hosts.ToDictionary(h => h.Key),
    };

    private static HostConfig Host(string key, string drive, string identityFile, MountMode mode = MountMode.Persistent) => new()
    {
        Key = key,
        DisplayName = $"Display {key}",
        Hostname = $"{key}.example.internal",
        Port = 22,
        User = "someuser",
        IdentityFile = identityFile,
        Mount = new MountConfig
        {
            Mode = mode,
            Drive = drive,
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
