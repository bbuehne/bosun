using Bosun.Rclone;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Support;

namespace Bosun.Tests.Supervisor;

/// <summary>
/// bs-7nc follow-up: rclone may report a mount as <c>P:\</c> or <c>p:/</c> where the configuration says
/// <c>P:</c>. Every place the supervisor compares a listmounts mount point with a configured drive goes
/// through <see cref="MountPointComparer"/>, so the unclaimed-mount sweep can never unmount a claimed drive
/// over a trailing separator, and a drain still sees the mount as listed.
/// </summary>
public sealed class MountPointNormalisationTests
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData("P:", "P:", true)]
    [InlineData("P:\\", "P:", true)]
    [InlineData("p:/", "P:", true)]
    [InlineData("P:", "P:\\", true)]
    [InlineData(" P:\\ ", "p:", true)]
    [InlineData("P:", "Q:", false)]
    [InlineData("P:\\sub", "P:", false)]
    [InlineData(null, "P:", false)]
    public void Mount_points_compare_after_trimming_trailing_separators_ignoring_case(string? a, string? b, bool same)
    {
        Assert.Equal(same, MountPointComparer.Same(a, b));
    }

    [Theory]
    [InlineData("P:\\")]
    [InlineData("p:/")]
    public async Task The_sweep_never_unmounts_a_claimed_drive_listed_with_a_trailing_separator(string listedAs)
    {
        var host = HostFixtures.OnDemand("archive", drive: "Q:");
        var harness = new SupervisorHarness(HostFixtures.Build(HostFixtures.Global(), host));
        harness.Rclone.SeedExistingMount(listedAs.Replace('p', 'Q').Replace('P', 'Q'), RcloneRemoteNaming.MountFsFor(host));

        await harness.StartAsync();
        Assert.Equal(MountState.Mounted, harness.Snapshot("archive").State); // adopted, not cleared at startup

        await harness.AdvanceAsync(Tick);
        await harness.AdvanceAsync(Tick);

        Assert.Empty(harness.Rclone.UnmountCalls);
        Assert.Equal(MountState.Mounted, harness.Snapshot("archive").State); // and not "missing": no drain
    }

    [Fact]
    public async Task A_drain_still_sees_the_mount_as_listed_when_rclone_reports_it_with_a_trailing_separator()
    {
        var host = HostFixtures.OnDemand("archive", drive: "Q:");
        var harness = new SupervisorHarness(HostFixtures.Build(HostFixtures.Global(), host));
        harness.Rclone.SeedExistingMount("Q:\\", RcloneRemoteNaming.MountFsFor(host));
        await harness.StartAsync();
        Assert.Equal(MountState.Mounted, harness.Snapshot("archive").State);

        // The fake removes by exact name, so "Q:" does not remove the entry "Q:\": the mount is still
        // listed, and the drain must not take its absence under another spelling for confirmation.
        await harness.RunAsync(() => harness.Supervisor.RequestUnmountAsync("archive"));

        Assert.Equal(MountState.Draining, harness.Snapshot("archive").State);
    }
}
