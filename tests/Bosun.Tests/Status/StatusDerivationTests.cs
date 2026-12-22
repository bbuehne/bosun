using Bosun.Configuration;
using Bosun.Status;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Support;

namespace Bosun.Tests.Status;

/// <summary>
/// Table-driven coverage of <see cref="StatusDerivation"/> (bs-ww9.6): every snapshot shape from
/// the brief's six causes, plus the precedence rules that decide which wins when more than one is
/// simultaneously true, plus the aggregate-health rollup. This is the highest-value part of the
/// deliverable -- a wrong derivation here is what sends the user to blame their VPN (ADR-012
/// Decision 3).
/// </summary>
public sealed class StatusDerivationTests
{
    private static readonly HostConfig PersistentHost = HostFixtures.Persistent("prod", drive: "P:");
    private static readonly HostConfig OnDemandHost = HostFixtures.OnDemand("archive", drive: "Q:");
    private static readonly HostConfig NoneHost = HostFixtures.None("jump");

    private static HostMountSnapshot Snapshot(
        string hostKey = "prod",
        MountState state = MountState.Ready,
        bool administrativelyEnabled = true,
        int consecutiveMountedFailures = 0,
        int consecutiveDeepProbeFailures = 0,
        int consecutiveIdleFailures = 0,
        bool userParked = false,
        string? mountUnavailableReason = null,
        MountingUnavailableCause? mountUnavailableCause = null,
        int consecutiveMountFailures = 0,
        string? lastMountFailureReason = null) => new()
    {
        HostKey = hostKey,
        State = state,
        AdministrativelyEnabled = administrativelyEnabled,
        ConsecutiveMountedFailures = consecutiveMountedFailures,
        ConsecutiveDeepProbeFailures = consecutiveDeepProbeFailures,
        ConsecutiveIdleFailures = consecutiveIdleFailures,
        UserParked = userParked,
        MountUnavailableReason = mountUnavailableReason,
        MountUnavailableCause = mountUnavailableCause,
        ConsecutiveMountFailures = consecutiveMountFailures,
        LastMountFailureReason = lastMountFailureReason,
    };

    // ------------------------------------------------------------------------------------------
    // The six causes, one test each
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void Case5_Mounted_is_Healthy()
    {
        var row = StatusDerivation.DeriveRow(Snapshot(state: MountState.Mounted), PersistentHost);

        Assert.Equal(StatusCategory.Healthy, row.Category);
        Assert.Equal("P: is mounted", row.StatusText);
    }

    // ------------------------------------------------------------------------------------------
    // bs-8y7x: amber needs a stated cause, and the row names the drive that is actually up
    // ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(1, 0, "P: is mounted, but the host did not answer its last check")]
    [InlineData(2, 0, "P: is mounted, but the host did not answer its last 2 checks")]
    [InlineData(0, 1, "P: is mounted, but the drive's connection failed its last check")]
    [InlineData(0, 3, "P: is mounted, but the drive's connection failed its last 3 checks")]
    [InlineData(2, 1, "P: is mounted, but the host did not answer its last 2 checks; the drive's connection failed its last check")]
    public void A_mounted_host_with_recent_failed_checks_says_so(int shallow, int deep, string expected)
    {
        var row = StatusDerivation.DeriveRow(
            Snapshot(state: MountState.Mounted, consecutiveMountedFailures: shallow, consecutiveDeepProbeFailures: deep),
            PersistentHost);

        Assert.Equal(StatusCategory.ProbesFailing, row.Category);
        Assert.Equal(expected, row.StatusText);
    }

    [Fact]
    public void The_amber_icon_for_failed_checks_and_the_row_text_come_from_the_same_row()
    {
        var row = StatusDerivation.DeriveRow(
            Snapshot(state: MountState.Mounted, consecutiveMountedFailures: 1), PersistentHost);

        Assert.Equal(AggregateHealth.Degraded, StatusDerivation.DeriveAggregateHealth([row]));
        var tray = Bosun.UI.Tray.TrayStatus.Compose(AggregateHealth.Degraded, Bosun.Health.AppHealth.Healthy, [row]);
        Assert.Contains("did not answer", tray.Tooltip, StringComparison.Ordinal);
    }

    [Fact]
    public void A_mounted_host_with_no_failed_checks_is_still_plainly_mounted()
    {
        var row = StatusDerivation.DeriveRow(Snapshot(state: MountState.Mounted), PersistentHost);

        Assert.Equal(StatusCategory.Healthy, row.Category);
        Assert.Equal("P: is mounted", row.StatusText);
    }

    [Theory]
    [InlineData(MountState.Mounted)]
    [InlineData(MountState.Draining)]
    public void While_a_letter_change_drains_the_row_names_the_letter_that_is_up_not_the_one_in_the_config(MountState state)
    {
        // The config already says R:; the supervisor is still holding P: until the old drive is gone.
        var configNowSaysR = HostFixtures.Persistent("prod", drive: "R:");
        var row = StatusDerivation.DeriveRow(Snapshot(state: state) with { Drive = "P:" }, configNowSaysR);

        Assert.Equal("P:", row.Drive);
        Assert.StartsWith("P:", row.StatusText, StringComparison.Ordinal);
        Assert.DoesNotContain("R:", row.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public void A_snapshot_with_no_drive_falls_back_to_the_configured_letter()
    {
        var row = StatusDerivation.DeriveRow(Snapshot(state: MountState.Mounted) with { Drive = null }, PersistentHost);

        Assert.Equal("P:", row.Drive);
    }

    [Theory]
    [InlineData(MountState.Mounted)]
    [InlineData(MountState.Mounting)]
    [InlineData(MountState.Draining)]
    public void A_host_set_to_none_keeps_showing_its_drive_while_the_drive_is_still_up(MountState state)
    {
        var configNowNone = HostFixtures.None("prod");
        var row = StatusDerivation.DeriveRow(Snapshot(state: state) with { Drive = "P:" }, configNowNone);

        Assert.NotEqual(StatusCategory.NotConfigured, row.Category);
        Assert.Equal("P:", row.Drive);
        Assert.StartsWith("P:", row.StatusText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(MountState.Ready)]
    [InlineData(MountState.Disabled)]
    [InlineData(MountState.Unreachable)]
    public void A_host_set_to_none_with_no_drive_up_is_still_no_mount_configured(MountState state)
    {
        var row = StatusDerivation.DeriveRow(Snapshot(state: state), HostFixtures.None("prod"));

        Assert.Equal(StatusCategory.NotConfigured, row.Category);
    }

    [Fact]
    public void A_removed_host_still_draining_keeps_a_row_naming_its_drive_and_the_reason()
    {
        var row = StatusDerivation.DeriveRemovedRow(Snapshot(hostKey: "gone", state: MountState.Draining) with { Drive = "P:" });

        Assert.Equal("gone", row.HostKey);
        Assert.Equal("P:", row.Drive);
        Assert.Equal(MountState.Draining, row.State);
        Assert.Equal("gone was removed from the config -- unmounting P:...", row.StatusText);
        Assert.Equal(AggregateHealth.Healthy, StatusDerivation.DeriveAggregateHealth([row]));
    }

    [Fact]
    public void A_removed_host_whose_drive_is_still_mounted_says_so()
    {
        var row = StatusDerivation.DeriveRemovedRow(Snapshot(hostKey: "gone", state: MountState.Mounted) with { Drive = "P:" });

        Assert.Equal("gone was removed from the config -- P: is still mounted and will be unmounted", row.StatusText);
    }

    [Fact]
    public void Case2_Unreachable_reports_the_consecutive_failure_count()
    {
        var row = StatusDerivation.DeriveRow(
            Snapshot(state: MountState.Unreachable, consecutiveIdleFailures: 4), PersistentHost);

        Assert.Equal(StatusCategory.Unreachable, row.Category);
        Assert.Equal("P: is not mounted -- host unreachable after 4 consecutive failed probes", row.StatusText);
    }

    [Fact]
    public void Case2_Unreachable_uses_singular_probe_wording_for_a_count_of_one()
    {
        var row = StatusDerivation.DeriveRow(
            Snapshot(state: MountState.Unreachable, consecutiveIdleFailures: 1), PersistentHost);

        Assert.Equal("P: is not mounted -- host unreachable after 1 consecutive failed probe", row.StatusText);
    }

    [Fact]
    public void Case3_bsww94_reachable_but_mount_failing_surfaces_count_and_last_error()
    {
        var row = StatusDerivation.DeriveRow(
            Snapshot(
                state: MountState.Disabled,
                consecutiveMountFailures: 4,
                lastMountFailureReason: "mount/mount failed: access denied"),
            PersistentHost);

        Assert.Equal(StatusCategory.MountFailing, row.Category);
        Assert.Equal(
            "P: is not mounted -- mount failed 4 times; last error: mount/mount failed: access denied",
            row.StatusText);
    }

    [Fact]
    public void Case3_uses_singular_time_wording_for_a_count_of_one()
    {
        var row = StatusDerivation.DeriveRow(
            Snapshot(
                state: MountState.Ready,
                consecutiveMountFailures: 1,
                lastMountFailureReason: "deep probe failed entering Mounting: Timeout"),
            PersistentHost);

        Assert.Equal(
            "P: is not mounted -- mount failed 1 time; last error: deep probe failed entering Mounting: Timeout",
            row.StatusText);
    }

    [Fact]
    public void Case3_falls_back_to_unknown_error_rather_than_a_blank_reason()
    {
        var row = StatusDerivation.DeriveRow(
            Snapshot(state: MountState.Ready, consecutiveMountFailures: 1, lastMountFailureReason: null),
            PersistentHost);

        Assert.Equal(StatusCategory.MountFailing, row.Category);
        Assert.Contains("unknown error", row.StatusText);
    }

    [Fact]
    public void Case4_Parked_renders_as_deliberate_never_as_a_fault()
    {
        var row = StatusDerivation.DeriveRow(Snapshot(state: MountState.Ready, userParked: true), PersistentHost);

        Assert.Equal(StatusCategory.Parked, row.Category);
        Assert.Equal(
            "P: is parked -- you unmounted it; mount it again from the tray when you're ready",
            row.StatusText);
    }

    [Fact]
    public void Case1_process_wide_unavailability_matches_ADR012s_own_worked_example()
    {
        var row = StatusDerivation.DeriveRow(
            Snapshot(state: MountState.Ready, mountUnavailableReason: "WinFsp is not installed"), PersistentHost);

        Assert.Equal(StatusCategory.MountingUnavailable, row.Category);
        Assert.Equal("P: is not mounted -- WinFsp is not installed", row.StatusText);
    }

    // ------------------------------------------------------------------------------------------
    // bs-yyg: an app-wide fault is shown once, in the banner -- not copied onto every row
    // ------------------------------------------------------------------------------------------

    private const string RcdMessage =
        "rclone rcd started but did not respond to core/version within 00:00:15. The rc port answered HTTP 401 (PID 4242).";

    [Fact]
    public void An_rclone_fault_gives_the_short_reference_not_the_rcd_message()
    {
        var row = StatusDerivation.DeriveRow(
            Snapshot(
                state: MountState.Ready,
                mountUnavailableReason: RcdMessage,
                mountUnavailableCause: MountingUnavailableCause.RcloneUnhealthy),
            PersistentHost);

        Assert.Equal(StatusCategory.MountingUnavailable, row.Category);
        Assert.Equal("Waiting: rclone is not ready (see banner)", row.StatusText);
        Assert.DoesNotContain("core/version", row.StatusText, StringComparison.Ordinal);
        Assert.DoesNotContain("401", row.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_mount_capable_host_gets_the_same_short_text_so_nothing_app_wide_is_repeated_per_row()
    {
        var snapshot = Snapshot(
            state: MountState.Ready, mountUnavailableReason: RcdMessage, mountUnavailableCause: MountingUnavailableCause.RcloneUnhealthy);

        var persistent = StatusDerivation.DeriveRow(snapshot, PersistentHost);
        var onDemand = StatusDerivation.DeriveRow(snapshot with { HostKey = "archive" }, OnDemandHost);

        Assert.Equal(persistent.StatusText, onDemand.StatusText);
    }

    [Fact]
    public void A_WinFsp_cause_gets_its_own_short_reference()
    {
        var row = StatusDerivation.DeriveRow(
            Snapshot(
                state: MountState.Ready,
                mountUnavailableReason: "WinFsp is not installed",
                mountUnavailableCause: MountingUnavailableCause.WinFspMissing),
            PersistentHost);

        Assert.Equal("Waiting: WinFsp is not installed (see banner)", row.StatusText);
    }

    [Fact]
    public void Host_specific_mount_failures_are_unchanged_by_the_app_level_text()
    {
        // The reason here deliberately looks like an rcd message: it is THIS host's failure, so it
        // stays in the row verbatim.
        var row = StatusDerivation.DeriveRow(
            Snapshot(
                state: MountState.Ready,
                consecutiveMountFailures: 2,
                lastMountFailureReason: "mount/mount failed: " + RcdMessage),
            PersistentHost);

        Assert.Equal(StatusCategory.MountFailing, row.Category);
        Assert.Equal($"P: is not mounted -- mount failed 2 times; last error: mount/mount failed: {RcdMessage}", row.StatusText);
    }

    [Fact]
    public void Host_specific_unreachable_text_is_unchanged()
    {
        var row = StatusDerivation.DeriveRow(
            Snapshot(state: MountState.Unreachable, consecutiveIdleFailures: 3), PersistentHost);

        Assert.Equal("P: is not mounted -- host unreachable after 3 consecutive failed probes", row.StatusText);
    }

    [Fact]
    public void A_parked_host_still_says_it_is_parked_while_rclone_is_down()
    {
        var row = StatusDerivation.DeriveRow(
            Snapshot(
                state: MountState.Ready,
                userParked: true,
                mountUnavailableReason: RcdMessage,
                mountUnavailableCause: MountingUnavailableCause.RcloneUnhealthy),
            PersistentHost);

        Assert.Equal(StatusCategory.Parked, row.Category);
    }

    [Fact]
    public void Case6_on_demand_resting_in_Ready_is_not_a_fault()
    {
        var row = StatusDerivation.DeriveRow(Snapshot(hostKey: "archive", state: MountState.Ready), OnDemandHost);

        Assert.Equal(StatusCategory.OnDemandIdle, row.Category);
        Assert.Equal("Q: is not mounted -- on-demand; mount it from the tray when you need it", row.StatusText);
    }

    [Fact]
    public void Mode_none_is_NotConfigured_not_one_of_the_six_causes()
    {
        var row = StatusDerivation.DeriveRow(
            Snapshot(hostKey: "jump", state: MountState.Disabled, administrativelyEnabled: false), NoneHost);

        Assert.Equal(StatusCategory.NotConfigured, row.Category);
    }

    [Theory]
    [InlineData(MountState.Probing)]
    [InlineData(MountState.Mounting)]
    [InlineData(MountState.Draining)]
    [InlineData(MountState.Disabled)]
    public void Transitional_states_with_no_fault_signal_are_Pending_not_a_fault_category(MountState state)
    {
        var row = StatusDerivation.DeriveRow(Snapshot(state: state), PersistentHost);

        Assert.Equal(StatusCategory.Pending, row.Category);
    }

    // ------------------------------------------------------------------------------------------
    // Precedence: which cause wins when more than one is simultaneously true
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void Mounted_wins_over_a_stale_nonzero_mount_failure_count()
    {
        // ConsecutiveMountFailures only resets to zero on a successful mount -- and this snapshot
        // IS that successful mount, still carrying the count from the failing attempts before it.
        var row = StatusDerivation.DeriveRow(
            Snapshot(state: MountState.Mounted, consecutiveMountFailures: 3, lastMountFailureReason: "stale"),
            PersistentHost);

        Assert.Equal(StatusCategory.Healthy, row.Category);
    }

    [Fact]
    public void Parked_wins_over_process_wide_unavailability()
    {
        var row = StatusDerivation.DeriveRow(
            Snapshot(state: MountState.Ready, userParked: true, mountUnavailableReason: "WinFsp is not installed"),
            PersistentHost);

        Assert.Equal(StatusCategory.Parked, row.Category);
    }

    [Fact]
    public void Process_wide_unavailability_wins_over_a_stale_mount_failure_count()
    {
        var row = StatusDerivation.DeriveRow(
            Snapshot(
                state: MountState.Ready,
                mountUnavailableReason: "rclone rcd is not healthy",
                consecutiveMountFailures: 2,
                lastMountFailureReason: "stale"),
            PersistentHost);

        Assert.Equal(StatusCategory.MountingUnavailable, row.Category);
    }

    [Fact]
    public void Currently_Unreachable_wins_over_a_stale_mount_failure_count_the_freshest_signal_rule()
    {
        // The host can carry a nonzero ConsecutiveMountFailures from an earlier cycle while having
        // since gone genuinely Unreachable for an unrelated reason. Unreachable must win: it is the
        // more current, more actionable fact -- reporting the stale count instead would be the
        // exact misdirection ADR-012 Decision 3 exists to prevent.
        var row = StatusDerivation.DeriveRow(
            Snapshot(
                state: MountState.Unreachable,
                consecutiveIdleFailures: 2,
                consecutiveMountFailures: 3,
                lastMountFailureReason: "stale"),
            PersistentHost);

        Assert.Equal(StatusCategory.Unreachable, row.Category);
    }

    [Fact]
    public void On_demand_mount_failure_still_surfaces_as_MountFailing_not_as_OnDemandIdle()
    {
        var row = StatusDerivation.DeriveRow(
            Snapshot(
                hostKey: "archive",
                state: MountState.Ready,
                consecutiveMountFailures: 2,
                lastMountFailureReason: "mount/mount failed: drive letter in use"),
            OnDemandHost);

        Assert.Equal(StatusCategory.MountFailing, row.Category);
    }

    // ------------------------------------------------------------------------------------------
    // Aggregate health rollup
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void Aggregate_Healthy_when_every_host_is_fine()
    {
        var rows = new[]
        {
            StatusDerivation.DeriveRow(Snapshot(state: MountState.Mounted), PersistentHost),
            StatusDerivation.DeriveRow(Snapshot(hostKey: "archive", state: MountState.Ready), OnDemandHost),
        };

        Assert.Equal(AggregateHealth.Healthy, StatusDerivation.DeriveAggregateHealth(rows));
    }

    [Fact]
    public void Aggregate_Error_for_process_wide_unavailability()
    {
        var rows = new[]
        {
            StatusDerivation.DeriveRow(
                Snapshot(mountUnavailableReason: "WinFsp is not installed"), PersistentHost),
        };

        Assert.Equal(AggregateHealth.Error, StatusDerivation.DeriveAggregateHealth(rows));
    }

    [Fact]
    public void Aggregate_Error_for_a_persistent_host_repeatedly_failing_to_mount()
    {
        var rows = new[]
        {
            StatusDerivation.DeriveRow(
                Snapshot(state: MountState.Disabled, consecutiveMountFailures: 5, lastMountFailureReason: "x"),
                PersistentHost),
        };

        Assert.Equal(AggregateHealth.Error, StatusDerivation.DeriveAggregateHealth(rows));
    }

    [Fact]
    public void Aggregate_does_NOT_escalate_for_an_on_demand_host_repeatedly_failing_to_mount()
    {
        // bs-ww9.4 item 3: an on-demand mount failure already got immediate feedback from the
        // click that caused it, so it must not also push the tray icon into an error state.
        var rows = new[]
        {
            StatusDerivation.DeriveRow(
                Snapshot(hostKey: "archive", state: MountState.Ready, consecutiveMountFailures: 5, lastMountFailureReason: "x"),
                OnDemandHost),
        };

        Assert.Equal(AggregateHealth.Healthy, StatusDerivation.DeriveAggregateHealth(rows));
    }

    [Fact]
    public void Aggregate_Error_still_wins_over_a_host_with_failed_uploads()
    {
        var rows = new[]
        {
            StatusDerivation.DeriveRow(MountedWithUploadFailures(2), OnDemandHost),
            StatusDerivation.DeriveRow(
                Snapshot(state: MountState.Disabled, consecutiveMountFailures: 5, lastMountFailureReason: "x"),
                PersistentHost),
        };

        Assert.Equal(AggregateHealth.Error, StatusDerivation.DeriveAggregateHealth(rows));
    }

    [Fact]
    public void Aggregate_Degraded_for_a_persistent_host_merely_Unreachable()
    {
        var rows = new[]
        {
            StatusDerivation.DeriveRow(
                Snapshot(state: MountState.Unreachable, consecutiveIdleFailures: 2), PersistentHost),
        };

        Assert.Equal(AggregateHealth.Degraded, StatusDerivation.DeriveAggregateHealth(rows));
    }

    [Fact]
    public void Aggregate_does_NOT_degrade_for_an_on_demand_host_Unreachable()
    {
        var rows = new[]
        {
            StatusDerivation.DeriveRow(
                Snapshot(hostKey: "archive", state: MountState.Unreachable, consecutiveIdleFailures: 2), OnDemandHost),
        };

        Assert.Equal(AggregateHealth.Healthy, StatusDerivation.DeriveAggregateHealth(rows));
    }

    [Fact]
    public void Aggregate_Degraded_for_a_Mounted_host_accumulating_shallow_probe_failures()
    {
        var rows = new[]
        {
            StatusDerivation.DeriveRow(
                Snapshot(state: MountState.Mounted, consecutiveMountedFailures: 2), PersistentHost),
        };

        Assert.Equal(AggregateHealth.Degraded, StatusDerivation.DeriveAggregateHealth(rows));
    }

    [Fact]
    public void Aggregate_Degraded_for_a_Mounted_host_accumulating_deep_probe_failures()
    {
        var rows = new[]
        {
            StatusDerivation.DeriveRow(
                Snapshot(state: MountState.Mounted, consecutiveDeepProbeFailures: 1), PersistentHost),
        };

        Assert.Equal(AggregateHealth.Degraded, StatusDerivation.DeriveAggregateHealth(rows));
    }

    [Fact]
    public void Aggregate_does_NOT_degrade_for_a_Parked_host()
    {
        var rows = new[]
        {
            StatusDerivation.DeriveRow(Snapshot(state: MountState.Ready, userParked: true), PersistentHost),
        };

        Assert.Equal(AggregateHealth.Healthy, StatusDerivation.DeriveAggregateHealth(rows));
    }

    [Fact]
    public void Aggregate_does_NOT_degrade_for_an_on_demand_host_resting_in_Ready()
    {
        var rows = new[]
        {
            StatusDerivation.DeriveRow(Snapshot(hostKey: "archive", state: MountState.Ready), OnDemandHost),
        };

        Assert.Equal(AggregateHealth.Healthy, StatusDerivation.DeriveAggregateHealth(rows));
    }

    // ------------------------------------------------------------------------------------------
    // bs-qwv: a per-host rclone remote provisioning failure
    // ------------------------------------------------------------------------------------------

    private const string ProvisioningReason = "config/create failed: boom";

    [Fact]
    public void ProvisioningFailure_names_the_cause_in_plain_language_on_that_hosts_row()
    {
        var row = StatusDerivation.DeriveRow(Snapshot(), PersistentHost, provisioningFailure: ProvisioningReason);

        Assert.Equal(StatusCategory.ProvisioningFailed, row.Category);
        Assert.Equal(
            "P: is not mounted -- the rclone remote for this host could not be set up: config/create failed: boom",
            row.StatusText);
        Assert.Equal(ProvisioningReason, row.ProvisioningFailure);
    }

    [Fact]
    public void ProvisioningFailure_for_another_host_does_not_touch_this_row()
    {
        // The caller passes only THIS host's entry; a null means "no failure for this host".
        var row = StatusDerivation.DeriveRow(Snapshot(), PersistentHost, provisioningFailure: null);

        Assert.NotEqual(StatusCategory.ProvisioningFailed, row.Category);
        Assert.Null(row.ProvisioningFailure);
        Assert.DoesNotContain("rclone remote", row.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public void ProvisioningFailure_without_a_reason_still_says_something()
    {
        var row = StatusDerivation.DeriveRow(Snapshot(), PersistentHost, provisioningFailure: "");

        Assert.Equal(
            "P: is not mounted -- the rclone remote for this host could not be set up: unknown error",
            row.StatusText);
    }

    [Fact]
    public void ProvisioningFailure_on_a_Mounted_host_is_still_shown_because_the_remote_may_be_stale()
    {
        var row = StatusDerivation.DeriveRow(Snapshot(state: MountState.Mounted), PersistentHost, ProvisioningReason);

        Assert.Equal(StatusCategory.ProvisioningFailed, row.Category);
        Assert.Equal(
            "P: is mounted, but the rclone remote for this host could not be set up: config/create failed: boom",
            row.StatusText);
    }

    [Fact]
    public void ProvisioningFailure_is_more_current_than_unreachable_and_than_old_mount_failures()
    {
        var unreachable = StatusDerivation.DeriveRow(
            Snapshot(state: MountState.Unreachable, consecutiveIdleFailures: 3), PersistentHost, ProvisioningReason);
        var mountFailing = StatusDerivation.DeriveRow(
            Snapshot(state: MountState.Disabled, consecutiveMountFailures: 5, lastMountFailureReason: "x"),
            PersistentHost, ProvisioningReason);

        Assert.Equal(StatusCategory.ProvisioningFailed, unreachable.Category);
        Assert.Equal(StatusCategory.ProvisioningFailed, mountFailing.Category);
    }

    [Fact]
    public void ProvisioningFailure_yields_to_process_wide_unavailability_and_to_the_users_own_park()
    {
        var unavailable = StatusDerivation.DeriveRow(
            Snapshot(
                mountUnavailableReason: "WinFsp is not installed",
                mountUnavailableCause: MountingUnavailableCause.WinFspMissing),
            PersistentHost, ProvisioningReason);
        var parked = StatusDerivation.DeriveRow(
            Snapshot(state: MountState.Ready, userParked: true), PersistentHost, ProvisioningReason);

        Assert.Equal(StatusCategory.MountingUnavailable, unavailable.Category);
        Assert.Equal(StatusCategory.Parked, parked.Category);
    }

    [Fact]
    public void ProvisioningFailure_is_ignored_for_a_host_with_no_mount_configured()
    {
        var row = StatusDerivation.DeriveRow(Snapshot(hostKey: "jump"), NoneHost, ProvisioningReason);

        Assert.Equal(StatusCategory.NotConfigured, row.Category);
        Assert.Null(row.ProvisioningFailure);
    }

    [Fact]
    public void Aggregate_Error_for_a_persistent_host_whose_remote_could_not_be_set_up()
    {
        var rows = new[]
        {
            StatusDerivation.DeriveRow(Snapshot(), PersistentHost, ProvisioningReason),
        };

        Assert.Equal(AggregateHealth.Error, StatusDerivation.DeriveAggregateHealth(rows));
    }

    [Fact]
    public void Aggregate_does_NOT_escalate_for_an_on_demand_host_whose_remote_could_not_be_set_up()
    {
        var rows = new[]
        {
            StatusDerivation.DeriveRow(
                Snapshot(hostKey: "archive", state: MountState.Ready), OnDemandHost, ProvisioningReason),
        };

        Assert.Equal(AggregateHealth.Healthy, StatusDerivation.DeriveAggregateHealth(rows));
    }

    [Fact]
    public void Aggregate_Degraded_not_Error_for_a_Mounted_host_whose_remote_could_not_be_set_up()
    {
        var rows = new[]
        {
            StatusDerivation.DeriveRow(Snapshot(state: MountState.Mounted), PersistentHost, ProvisioningReason),
        };

        Assert.Equal(AggregateHealth.Degraded, StatusDerivation.DeriveAggregateHealth(rows));
    }

    // ------------------------------------------------------------------------------------------
    // bs-obf: files rclone could not upload, shown on the host's own row
    // ------------------------------------------------------------------------------------------

    private static HostMountSnapshot MountedWithUploadFailures(int count) =>
        Snapshot(hostKey: "archive", state: MountState.Mounted) with { UploadFailureCount = count };

    [Theory]
    [InlineData(1, "Q: is mounted, but 1 file failed to upload")]
    [InlineData(3, "Q: is mounted, but 3 files failed to upload")]
    public void Upload_failures_are_stated_on_the_mounted_hosts_row(int count, string expected)
    {
        var row = StatusDerivation.DeriveRow(MountedWithUploadFailures(count), OnDemandHost);

        Assert.Equal(StatusCategory.UploadsFailing, row.Category);
        Assert.Equal(expected, row.StatusText);
        Assert.Equal(count, row.UploadFailureCount);
    }

    [Fact]
    public void A_mounted_host_without_upload_failures_is_still_just_healthy()
    {
        var row = StatusDerivation.DeriveRow(MountedWithUploadFailures(0), OnDemandHost);

        Assert.Equal(StatusCategory.Healthy, row.Category);
        Assert.Equal("Q: is mounted", row.StatusText);
    }

    [Fact]
    public void Upload_failures_belong_to_their_own_host_and_never_reach_another_hosts_row()
    {
        var other = StatusDerivation.DeriveRow(
            Snapshot(hostKey: "prod", state: MountState.Mounted), PersistentHost);

        Assert.Equal(StatusCategory.Healthy, other.Category);
        Assert.Equal(0, other.UploadFailureCount);
    }

    [Fact]
    public void Upload_failures_make_the_aggregate_health_Degraded()
    {
        // Was "do not make the aggregate health worse" (bs-obf: row-only, no icon change). Reversed by
        // the maintainer on 2026-11-02 (bs-t12): erroredFiles > 0 turns the icon amber. Still not a
        // banner issue; that is the app-health model's, not the roll-up's.
        var rows = new[] { StatusDerivation.DeriveRow(MountedWithUploadFailures(2), OnDemandHost) };

        Assert.Equal(StatusCategory.UploadsFailing, rows[0].Category);
        Assert.Equal(AggregateHealth.Degraded, StatusDerivation.DeriveAggregateHealth(rows));
    }
}
