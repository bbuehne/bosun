using Bosun.Probe;
using Bosun.Supervisor;
using Bosun.Tests.Configuration.Independent;
using Bosun.Tests.Supervisor.Independent.IdleActivity;

namespace Bosun.Tests.Supervisor.Independent;

/// <summary>
/// bs-06jr and bs-t1u3, seen from a mounted drive. <c>deep_probe = false</c> in a file never turned the mounted
/// deep probe off and must not start to (ADR-016), and editing or deleting a setting that does nothing must do
/// nothing to a mount.
/// </summary>
/// <remarks>
/// The text of a real temp <c>hosts.toml</c> goes through the real store into the real supervisor, on fake
/// probes, a fake rclone, a fake watcher and fake clocks. No real mount, host or drive letter.
/// </remarks>
public sealed class RetiredSettingsWhileMountedSpecTests : IDisposable
{
    private const int DeepInterval = 300;
    private const int IdleSeconds = 1000;
    private const string Host = "archive";

    private ConfigChangeRig? _file;

    public void Dispose() => _file?.Dispose();

    /// <summary>One host with the shipped cadences. Null leaves the retired line out.</summary>
    private static string FileText(string? startWithWindows, string? deepProbe, string mode = "on-demand", int idleSeconds = IdleSeconds) =>
        $"""
        [global]
        mounted_probe_interval_seconds = 60
        mounted_deep_probe_interval_seconds = {DeepInterval}
        {(startWithWindows is null ? "" : "start_with_windows = " + startWithWindows)}

        [hosts.{Host}]
        display_name  = "Archive"
        hostname      = "{IdleActivityHarness.HostnameOf(Host)}"
        port          = 22
        user          = "someuser"
        identity_file = "~/.ssh/id_example"

        [hosts.{Host}.mount]
        mode                 = "{mode}"
        drive                = "Q:"
        remote_path          = "/srv/archive"
        idle_unmount_seconds = {idleSeconds}

        [hosts.{Host}.probe]
        interval_seconds = 0
        {(deepProbe is null ? "" : "deep_probe = " + deepProbe)}
        """.ReplaceLineEndings("\n");

    private async Task<IdleActivityHarness> MountedFromAsync(string text)
    {
        _file?.Dispose();
        _file = ConfigChangeRig.Start(text);
        var harness = new IdleActivityHarness(_file.Store.Current);
        await harness.StartAsync();
        if (harness.State(Host) != MountState.Mounted)
        {
            await harness.MountAsync(Host);
        }

        Assert.Equal(MountState.Mounted, harness.State(Host));
        Assert.Equal(0, harness.Now);
        return harness;
    }

    /// <summary>A hand edit of the file: the store reloads it, and the supervisor gets what the store raises.</summary>
    private async Task EditFileAsync(IdleActivityHarness harness, string text)
    {
        var raisedBefore = _file!.Changes.Count;
        File.WriteAllText(_file.ConfigPath, text);
        _file.RaiseAndReload();
        await DeliverAsync(harness, raisedBefore);
    }

    private async Task DeliverAsync(IdleActivityHarness harness, int raisedBefore)
    {
        Assert.Empty(_file!.Failures);
        foreach (var config in _file.Changes.Skip(raisedBefore).ToList())
        {
            await harness.ReloadAsync(config);
        }
    }

    // -- the deep probe ----------------------------------------------------------------------------------

    /// <summary>Bug: <c>deep_probe = false</c>, or the absence of the key, switches the mounted deep probe off,
    /// so a mount whose SSH channel has died stays up with a drive letter that hangs Explorer (I2).</summary>
    [Theory]
    [InlineData(null, "on-demand")]
    [InlineData("true", "on-demand")]
    [InlineData("false", "on-demand")]
    [InlineData("0", "on-demand")]
    [InlineData("\"never\"", "on-demand")]
    [InlineData("{ enabled = false }", "on-demand")]
    [InlineData(null, "persistent")]
    [InlineData("false", "persistent")]
    public async Task AMountedHost_IsDeepProbedOnTheMountedCadence_WhateverTheFileSays(string? deepProbe, string mode)
    {
        var harness = await MountedFromAsync(FileText(null, deepProbe, mode, idleSeconds: 0));

        await harness.AdvanceToAsync(DeepInterval - 1);
        Assert.Equal(0, harness.Probe.MountedCount(Host));
        await harness.AdvanceToAsync(DeepInterval);
        Assert.Equal(1, harness.Probe.MountedCount(Host));
        await harness.AdvanceToAsync(2 * DeepInterval);
        Assert.Equal(2, harness.Probe.MountedCount(Host));

        // And its answer counts: two failures in a row take the drive away (ADR-016).
        harness.Probe.SetDeep(Host, DeepProbeOutcome.Failed, times: 2);
        await harness.AdvanceToAsync((4 * DeepInterval) - 1);
        Assert.Equal(0, harness.Rclone.UnmountCount("Q:"));
        await harness.AdvanceToAsync(4 * DeepInterval);
        Assert.Equal(1, harness.Rclone.UnmountCount("Q:"));
    }

    // -- an edit of nothing ------------------------------------------------------------------------------

    /// <summary>start_with_windows before and after, deep_probe before and after; null is "no such line".</summary>
    public static TheoryData<string?, string?, string?, string?> EditsOfNothing => new()
    {
        { "true", "false", null, null },
        { "true", null, null, null },
        { null, "true", null, null },
        { null, null, "true", "false" },
        { null, null, "false", "true" },
        { null, null, "true", null },
        { null, null, "false", null },
        { null, null, null, "false" },
        { null, null, "true", "[1, 2]" },
        { "true", null, "true", null },
    };

    /// <summary>Everything the supervisor did, in order and with its times: what the edited run and the
    /// untouched run must have in common.</summary>
    private static string Story(IdleActivityHarness harness) => harness.Dump(Host) + "\n" + harness.Log.Dump();

    /// <summary>
    /// Bug: a retired key still takes part in deciding whether a host changed (or a changed <c>[global]</c>
    /// re-arms everything), so the edit drains the drive, probes at once, pushes the next probe back, or
    /// restarts the idle clock. Fifty seconds into a mount every one of those differs from the run in which
    /// nobody touched the file. The idle unmount is checked to the second: a restarted clock would be 50 s late.
    /// </summary>
    [Theory]
    [MemberData(nameof(EditsOfNothing))]
    public async Task EditingOnlyARetiredKey_LeavesAMountedHostExactlyAsItWas(
        string? windowsBefore, string? windowsAfter, string? deepBefore, string? deepAfter)
    {
        var untouched = await MountedFromAsync(FileText(windowsBefore, deepBefore));
        await untouched.AdvanceToAsync(50);
        var untouchedAt50 = Story(untouched);
        await untouched.AdvanceToAsync(IdleSeconds);

        var edited = await MountedFromAsync(FileText(windowsBefore, deepBefore));
        await edited.AdvanceToAsync(50);
        await EditFileAsync(edited, FileText(windowsAfter, deepAfter));
        Assert.Equal(untouchedAt50, Story(edited));

        await edited.AdvanceToAsync(IdleSeconds - 1);
        Assert.Equal(MountState.Mounted, edited.State(Host));
        Assert.Equal(3, edited.Probe.MountedCount(Host)); // at 300, 600 and 900
        await edited.AdvanceToAsync(IdleSeconds);

        Assert.Equal(IdleSeconds, edited.DrainTime(Host, DrainCause.IdleTimeout));
        Assert.Equal(Story(untouched), Story(edited));
    }

    /// <summary>Bug: the edit counts as a success and forgives failures already seen, so a dead mount gets
    /// another full round of probes before it goes (I2).</summary>
    [Fact]
    public async Task EditingOnlyARetiredKey_DoesNotForgiveADeepProbeFailure()
    {
        var harness = await MountedFromAsync(FileText("true", "true", "persistent", idleSeconds: 0));
        harness.Probe.SetDeep(Host, DeepProbeOutcome.Failed, times: 2);
        await harness.AdvanceToAsync(DeepInterval + 50);
        Assert.Equal(1, harness.Snapshot(Host).ConsecutiveDeepProbeFailures);

        await EditFileAsync(harness, FileText(null, null, "persistent", idleSeconds: 0));

        Assert.Equal(1, harness.Snapshot(Host).ConsecutiveDeepProbeFailures);
        await harness.AdvanceToAsync((2 * DeepInterval) - 1);
        Assert.Equal(0, harness.Rclone.UnmountCount("Q:"));
        await harness.AdvanceToAsync(2 * DeepInterval);
        Assert.Equal(1, harness.Rclone.UnmountCount("Q:"));
    }

    /// <summary>Bug: the first save from the host editor drops the retired lines, and that is taken for a change
    /// to the mounted host. Renaming a host would then unmount its drive once, on every existing file.</summary>
    [Fact]
    public async Task ASaveThatDropsTheRetiredKeys_LeavesTheMountedHostAlone()
    {
        var harness = await MountedFromAsync(FileText("true", "true"));
        await harness.AdvanceToAsync(50);
        var before = Story(harness);
        var raisedBefore = _file!.Changes.Count;

        ConfigChangeRig.AssertSucceeded(await _file.Writer.SaveHostAsync(
            _file.Store.Current.Hosts[Host] with { DisplayName = "Renamed" }, Bosun.Configuration.HostSaveMode.Update));
        Assert.True(_file.Changes.Count > raisedBefore, "the save raised no change, so this test would prove nothing");
        await DeliverAsync(harness, raisedBefore);

        Assert.Equal(before, Story(harness));
        await harness.AdvanceToAsync(DeepInterval);
        Assert.Equal(1, harness.Probe.MountedCount(Host));
        await harness.AdvanceToAsync(IdleSeconds);
        Assert.Equal(IdleSeconds, harness.DrainTime(Host, DrainCause.IdleTimeout));
    }
}
