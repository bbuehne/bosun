using System.Collections;
using Bosun.Rclone;
using Bosun.Rclone.Process;
using Bosun.Tests.Configuration.Fakes;
using Bosun.Tests.Rclone.Fakes;
using Bosun.Tests.Rclone.Process.Fakes;

namespace Bosun.Tests.Rclone.Process;

/// <summary>
/// bs-947m (decision B, warn only): Bosun names, never shows the values of, the RCLONE_* variables
/// rcd inherits that Bosun did not set. A fake environment only: the real one is never read.
/// </summary>
public sealed class InheritedRcloneVariablesTests
{
    private static readonly string[] BosunOwn = ["RCLONE_RC_USER", "RCLONE_RC_PASS"];

    [Fact]
    public void Only_rclone_variables_bosun_did_not_set_are_found_sorted()
    {
        var env = new Hashtable
        {
            ["RCLONE_VFS_CACHE_MODE"] = "off",
            ["PATH"] = @"C:\x",
            ["RCLONE_RC_USER"] = "u",
            ["RCLONE_CONFIG"] = @"C:\other.conf",
            ["MY_RCLONE_THING"] = "1",
        };

        Assert.Equal(["RCLONE_CONFIG", "RCLONE_VFS_CACHE_MODE"], InheritedRcloneVariables.Find(env, BosunOwn));
    }

    [Fact]
    public void The_prefix_and_bosuns_own_names_match_ignoring_case_as_windows_does()
    {
        var env = new Hashtable { ["rclone_timeout"] = "1s", ["Rclone_Rc_Pass"] = "p" };

        Assert.Equal(["rclone_timeout"], InheritedRcloneVariables.Find(env, BosunOwn));
    }

    [Fact]
    public void Nothing_inherited_finds_nothing()
    {
        Assert.Empty(InheritedRcloneVariables.Find(new Hashtable { ["PATH"] = "x" }, BosunOwn));
    }

    [Fact]
    public async Task Start_logs_a_warning_naming_the_inherited_variables_but_never_their_values()
    {
        var f = new Fixture(new Hashtable
        {
            ["RCLONE_VFS_CACHE_MODE"] = "secret-value-off",
            ["RCLONE_RC_PASS"] = "inherited-pass-value",
        });

        await f.Service.StartAsync(CancellationToken.None);

        Assert.Single(f.Launcher.StartCalls);
        var warning = Assert.Single(f.Log.CapturedText, IsInheritedWarning);
        Assert.Contains("RCLONE_VFS_CACHE_MODE", warning);
        Assert.DoesNotContain("RCLONE_RC_PASS", warning);
        Assert.DoesNotContain(f.Log.CapturedText, l => l.Contains("secret-value-off", StringComparison.Ordinal));
        Assert.DoesNotContain(f.Log.CapturedText, l => l.Contains("inherited-pass-value", StringComparison.Ordinal));
    }

    [Fact]
    public async Task No_inherited_variables_means_no_warning()
    {
        var f = new Fixture(new Hashtable { ["PATH"] = "x" });

        await f.Service.StartAsync(CancellationToken.None);

        Assert.DoesNotContain(f.Log.CapturedText, IsInheritedWarning);
    }

    [Fact]
    public async Task A_restart_with_the_same_variables_does_not_warn_again()
    {
        var f = new Fixture(new Hashtable { ["RCLONE_TIMEOUT"] = "1s" });

        await f.Service.StartAsync(CancellationToken.None);
        Assert.True(await f.Service.RestartAsync());

        Assert.Equal(2, f.Launcher.StartCalls.Count);
        Assert.Single(f.Log.CapturedText, IsInheritedWarning);
    }

    [Fact]
    public async Task Failing_to_read_the_environment_does_not_stop_rclone_starting()
    {
        var f = new Fixture(() => throw new InvalidOperationException("environment unavailable"));

        await f.Service.StartAsync(CancellationToken.None);

        Assert.Single(f.Launcher.StartCalls);
        Assert.Equal(RcloneProcessStatus.Healthy, f.Service.Status);
    }

    // The recording logger also captures the message template; match only the formatted line.
    private static bool IsInheritedWarning(string line) =>
        line.StartsWith("rclone will inherit ", StringComparison.Ordinal) && !line.Contains('{');

    private sealed class Fixture
    {
        public Fixture(IDictionary environment)
            : this(() => environment)
        {
        }

        public Fixture(Func<IDictionary> environment)
        {
            Service = new RcloneProcessService(
                Launcher,
                new FakeRcloneClient(),
                new RcloneProcessServiceOptions { RcloneRcPort = 5572, RcloneConfigPath = @"C:\fixture\rclone.conf" },
                Time,
                Log,
                new RcloneRcCredential("bosun-test-user", "bosun-test-pass"),
                environmentVariables: environment);
        }

        public FakeRcloneProcessLauncher Launcher { get; } = new();
        public FakeTimeProvider Time { get; } = new();
        public RecordingLogger<RcloneProcessService> Log { get; } = new();
        public RcloneProcessService Service { get; }
    }
}
