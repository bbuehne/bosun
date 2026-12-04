using Bosun.Rclone;
using Bosun.Status;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Support;

namespace Bosun.Tests.Status;

/// <summary>
/// bs-7nc: how a taken drive letter reads in the status row. Like a host-key refusal, the sentence stands
/// alone ("P: is not mounted -- P: is already in use ...") instead of being wrapped in "mount failed N
/// times; last error: ...". It is still a mount failure, so the icon rules are the ordinary ones.
/// </summary>
public sealed class DriveInUseStatusTests
{
    private static HostMountSnapshot Snapshot(bool driveInUse, string reason, MountState state = MountState.Disabled) => new()
    {
        HostKey = "prod",
        State = state,
        AdministrativelyEnabled = true,
        ConsecutiveMountFailures = 3,
        LastMountFailureReason = reason,
        LastMountFailureDriveInUse = driveInUse,
    };

    [Fact]
    public void The_sentence_stands_alone_without_the_mount_failed_wrapper()
    {
        var row = StatusDerivation.DeriveRow(
            Snapshot(true, DriveLetterInUseFailure.Describe("P:")), HostFixtures.Persistent("prod", drive: "P:"), 0);

        Assert.Equal(StatusCategory.MountFailing, row.Category);
        Assert.Equal(
            "P: is not mounted -- P: is already in use by something else on this PC. Free the letter or choose another drive for this host.",
            row.StatusText);
        Assert.DoesNotContain("mount failed", row.StatusText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("last error", row.StatusText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_persistent_host_turns_the_icon_to_Error_and_an_on_demand_host_does_not()
    {
        var persistent = StatusDerivation.DeriveRow(
            Snapshot(true, DriveLetterInUseFailure.Describe("P:")), HostFixtures.Persistent("prod", drive: "P:"), 0);
        var onDemand = StatusDerivation.DeriveRow(
            Snapshot(true, DriveLetterInUseFailure.Describe("P:")), HostFixtures.OnDemand("prod", drive: "P:"), 0);

        Assert.Equal(AggregateHealth.Error, StatusDerivation.DeriveAggregateHealth([persistent]));
        Assert.Equal(AggregateHealth.Healthy, StatusDerivation.DeriveAggregateHealth([onDemand]));
    }

    [Fact]
    public void Any_other_mount_failure_keeps_the_wrapped_wording()
    {
        var row = StatusDerivation.DeriveRow(
            Snapshot(false, "mount/mount failed: something else"), HostFixtures.Persistent("prod", drive: "P:"), 0);

        Assert.Equal("P: is not mounted -- mount failed 3 times; last error: mount/mount failed: something else", row.StatusText);
    }
}
