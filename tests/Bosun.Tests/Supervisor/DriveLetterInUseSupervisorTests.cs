using Bosun.Rclone;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Support;

namespace Bosun.Tests.Supervisor;

/// <summary>
/// bs-7nc: a <c>mount/mount</c> that fails because the drive letter is taken (USB disk, subst, net use) goes
/// down the existing mount-failure route, unchanged, and differs only in the reason the window shows. The
/// rclone text is read from source, not observed. Bosun does not check the letter itself first.
/// </summary>
public sealed class DriveLetterInUseSupervisorTests
{
    private const string TakenText = "rc call to 'mount/mount' failed: mountpoint path already exists: P:";

    private static SupervisorHarness Harness() =>
        new(HostFixtures.Build(HostFixtures.Global(backoffSeconds: [5, 15, 30]), HostFixtures.Persistent("prod", drive: "P:")));

    [Fact]
    public async Task A_taken_letter_ends_not_mounted_with_the_sentence_as_the_reason()
    {
        var harness = Harness();
        harness.Rclone.MakeMountFail("P:", new RcloneRcException("mount/mount", 500, TakenText));

        await harness.StartAsync();

        var snapshot = harness.Snapshot("prod");
        Assert.NotEqual(MountState.Mounted, snapshot.State);
        Assert.Equal(DriveLetterInUseFailure.Describe("P:"), snapshot.LastMountFailureReason);
        Assert.Equal(1, snapshot.ConsecutiveMountFailures);
        Assert.Null(snapshot.LastMountFailureHostKey);
        Assert.True(snapshot.LastMountFailureDriveInUse);
        Assert.DoesNotContain(harness.Supervisor.GetTransitionHistory(), t => t.To == MountState.Mounted);

        // It was one mount/mount that rclone refused; there is no local check of the letter before it.
        Assert.Single(harness.Rclone.MountCalls);
    }

    [Fact]
    public async Task The_retry_cadence_is_the_ordinary_mount_retry_ladder_and_a_freed_letter_mounts()
    {
        var harness = Harness();
        harness.Rclone.MakeMountFail("P:", new RcloneRcException("mount/mount", 500, TakenText));
        await harness.StartAsync();
        Assert.Single(harness.Rclone.MountCalls);

        await harness.AdvanceAsync(TimeSpan.FromSeconds(4));
        Assert.Single(harness.Rclone.MountCalls); // not before the first rung (5 s)

        await harness.AdvanceAsync(TimeSpan.FromSeconds(1)); // the letter is free again by now (the fake fails once)
        Assert.Equal(MountState.Mounted, harness.Snapshot("prod").State);
        Assert.Equal(2, harness.Rclone.MountCalls.Count);
        Assert.Null(harness.Snapshot("prod").LastMountFailureReason);
        Assert.False(harness.Snapshot("prod").LastMountFailureDriveInUse); // cleared by the successful mount
    }

    [Fact]
    public async Task Text_that_does_not_match_keeps_the_generic_reason_with_rclones_own_words()
    {
        var harness = Harness();
        harness.Rclone.MakeMountFail("P:", new RcloneRcException("mount/mount", 500, "rc call to 'mount/mount' failed: something else broke"));

        await harness.StartAsync();

        Assert.Equal(
            "mount/mount failed: rc call to 'mount/mount' failed: something else broke",
            harness.Snapshot("prod").LastMountFailureReason);
        Assert.False(harness.Snapshot("prod").LastMountFailureDriveInUse);
    }

    [Fact]
    public async Task A_taken_letter_named_differently_from_the_hosts_own_is_not_classified()
    {
        var harness = Harness();
        harness.Rclone.MakeMountFail(
            "P:", new RcloneRcException("mount/mount", 500, "rc call to 'mount/mount' failed: mountpoint path already exists: Q:"));

        await harness.StartAsync();

        Assert.StartsWith("mount/mount failed:", harness.Snapshot("prod").LastMountFailureReason);
        Assert.False(harness.Snapshot("prod").LastMountFailureDriveInUse);
    }
}
