using Bosun.Configuration;
using Bosun.Status;
using Bosun.Supervisor;
using Bosun.Tests.Configuration.Fakes;
using Bosun.Tests.SessionMonitor.Fakes;
using Bosun.Tests.Status.Fakes;
using Bosun.Tests.Supervisor.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bosun.Tests.Status;

/// <summary>
/// Deterministic coverage of the polling half of <see cref="StatusReadModel"/> (bs-ww9.6): the
/// timer cadence, start/stop lifecycle, the <see cref="IStatusReadModel.Changed"/> event, and a poll that
/// fails or overlaps (bs-jifz). All driven by <see cref="FakeTimeProvider"/> -- no real clock, no
/// real thread hand-off, no real <c>IMountSupervisor</c> (CLAUDE.md worktree-safety rules).
/// </summary>
public sealed class StatusReadModelTests
{
    private sealed record Harness(
        StatusReadModel Model,
        FakeMountSupervisorSnapshotSource Supervisor,
        FakeTimeProvider Time);

    private static Harness Build(BosunConfig config)
    {
        var time = new FakeTimeProvider();
        var supervisor = new FakeMountSupervisorSnapshotSource();
        var configStore = new FakeHostConfigStore(config);
        var model = new StatusReadModel(supervisor, configStore, time, NullLogger<StatusReadModel>.Instance);
        return new Harness(model, supervisor, time);
    }

    private static HostMountSnapshot Mounted(string hostKey) => new()
    {
        HostKey = hostKey,
        State = MountState.Mounted,
        AdministrativelyEnabled = true,
    };

    [Fact]
    public void Current_is_seeded_synchronously_at_construction_before_Start_is_ever_called()
    {
        var host = HostFixtures.Persistent("prod", drive: "P:");
        var h = Build(HostFixtures.Build(HostFixtures.Global(), host));

        // Mutating what the supervisor would return AFTER construction must not retroactively
        // change the seed -- proving the seed genuinely happened once, in the constructor, rather
        // than being computed lazily on first read of Current.
        h.Supervisor.SnapshotToReturn = [Mounted("prod")];

        Assert.Empty(h.Model.Current.Rows);
        Assert.Equal(1, h.Supervisor.GetSnapshotCallCount);
    }

    [Fact]
    public void Start_polls_at_the_documented_interval_and_picks_up_a_changed_snapshot()
    {
        var host = HostFixtures.Persistent("prod", drive: "P:");
        var h = Build(HostFixtures.Build(HostFixtures.Global(), host));
        h.Model.Start();
        h.Supervisor.SnapshotToReturn = [Mounted("prod")];

        // Not yet polled -- less than one full interval has elapsed.
        h.Time.Advance(StatusReadModel.PollInterval - TimeSpan.FromMilliseconds(1));
        Assert.Empty(h.Model.Current.Rows);

        h.Time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Single(h.Model.Current.Rows);
        Assert.Equal(StatusCategory.Healthy, h.Model.Current.Rows[0].Category);
    }

    [Fact]
    public void Changed_fires_once_per_poll_and_never_before_Start_is_called()
    {
        var host = HostFixtures.Persistent("prod", drive: "P:");
        var h = Build(HostFixtures.Build(HostFixtures.Global(), host));
        var fireCount = 0;
        h.Model.Changed += (_, _) => fireCount++;

        h.Time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(0, fireCount);

        h.Model.Start();
        h.Time.Advance(StatusReadModel.PollInterval);
        Assert.Equal(1, fireCount);

        h.Time.Advance(StatusReadModel.PollInterval);
        Assert.Equal(2, fireCount);

        h.Time.Advance(StatusReadModel.PollInterval * 3);
        Assert.Equal(5, fireCount);
    }

    [Fact]
    public void Stop_halts_further_polling_and_Current_keeps_the_last_computed_snapshot()
    {
        var host = HostFixtures.Persistent("prod", drive: "P:");
        var h = Build(HostFixtures.Build(HostFixtures.Global(), host));
        h.Model.Start();
        h.Supervisor.SnapshotToReturn = [Mounted("prod")];
        h.Time.Advance(StatusReadModel.PollInterval);
        Assert.Single(h.Model.Current.Rows);
        var callsBeforeStop = h.Supervisor.GetSnapshotCallCount;

        h.Model.Stop();
        h.Supervisor.SnapshotToReturn = [];
        h.Time.Advance(TimeSpan.FromMinutes(5));

        Assert.Equal(callsBeforeStop, h.Supervisor.GetSnapshotCallCount);
        Assert.Single(h.Model.Current.Rows); // unchanged -- no poll happened to clear it
    }

    [Fact]
    public void Start_is_idempotent_a_second_call_does_not_arm_a_second_timer()
    {
        var host = HostFixtures.Persistent("prod", drive: "P:");
        var h = Build(HostFixtures.Build(HostFixtures.Global(), host));
        h.Model.Start();
        h.Model.Start();

        h.Time.Advance(StatusReadModel.PollInterval);

        // 1 call from the constructor's seed + 1 from a single timer's first tick. A second,
        // independent timer created by the redundant Start() would make this 3.
        Assert.Equal(2, h.Supervisor.GetSnapshotCallCount);
    }

    // -- bs-jifz: a poll runs on a timer thread, where an exception ends the process --

    [Fact]
    public void A_poll_that_throws_keeps_the_previous_snapshot_and_the_next_poll_recovers()
    {
        var host = HostFixtures.Persistent("prod", drive: "P:");
        var h = Build(HostFixtures.Build(HostFixtures.Global(), host));
        h.Supervisor.SnapshotToReturn = [Mounted("prod")];
        h.Model.Start();
        h.Time.Advance(StatusReadModel.PollInterval);
        var before = h.Model.Current;
        Assert.Single(before.Rows);

        var changed = 0;
        h.Model.Changed += (_, _) => changed++;
        h.Supervisor.OnGetSnapshot = () => throw new InvalidOperationException("Collection was modified");

        var exception = Record.Exception(() => h.Time.Advance(StatusReadModel.PollInterval));

        Assert.Null(exception);
        Assert.Same(before, h.Model.Current);
        Assert.Equal(0, changed);

        h.Supervisor.OnGetSnapshot = null;
        h.Supervisor.SnapshotToReturn = [];
        h.Time.Advance(StatusReadModel.PollInterval);

        Assert.Empty(h.Model.Current.Rows);
        Assert.Equal(1, changed);
    }

    [Fact]
    public void A_subscriber_that_throws_does_not_escape_the_poll()
    {
        var host = HostFixtures.Persistent("prod", drive: "P:");
        var h = Build(HostFixtures.Build(HostFixtures.Global(), host));
        h.Model.Changed += (_, _) => throw new InvalidOperationException("subscriber fault");
        h.Model.Start();

        var exception = Record.Exception(() => h.Time.Advance(StatusReadModel.PollInterval));

        Assert.Null(exception);
    }

    [Fact]
    public void The_constructor_does_not_throw_when_the_first_read_fails_and_current_is_empty_until_a_poll_succeeds()
    {
        var host = HostFixtures.Persistent("prod", drive: "P:");
        var supervisor = new FakeMountSupervisorSnapshotSource
        {
            OnGetSnapshot = () => throw new InvalidOperationException("not ready"),
        };
        var time = new FakeTimeProvider();

        var model = new StatusReadModel(
            supervisor,
            new FakeHostConfigStore(HostFixtures.Build(HostFixtures.Global(), host)),
            time,
            NullLogger<StatusReadModel>.Instance);

        Assert.Same(StatusSnapshot.Empty, model.Current);
    }

    [Fact]
    public void A_tick_that_arrives_while_a_poll_is_still_running_is_skipped_not_stacked()
    {
        var host = HostFixtures.Persistent("prod", drive: "P:");
        var h = Build(HostFixtures.Build(HostFixtures.Global(), host));
        h.Model.Start();
        var reentered = false;
        h.Supervisor.OnGetSnapshot = () =>
        {
            if (reentered)
            {
                return;
            }

            reentered = true;
            h.Time.Advance(StatusReadModel.PollInterval); // the next tick, while this read has not returned
        };
        var callsBefore = h.Supervisor.GetSnapshotCallCount;

        h.Time.Advance(StatusReadModel.PollInterval);

        // One read for the outer tick. The nested tick found the guard held and did not read.
        Assert.Equal(callsBefore + 1, h.Supervisor.GetSnapshotCallCount);
    }

    [Fact]
    public void A_snapshot_host_missing_from_the_current_config_is_skipped_rather_than_throwing()
    {
        var host = HostFixtures.Persistent("prod", drive: "P:");
        var h = Build(HostFixtures.Build(HostFixtures.Global(), host));
        // Ready: no drive is up for it. (One that is mounted or draining keeps a row; see below.)
        h.Supervisor.SnapshotToReturn = [Mounted("prod"), ReadyOnly("ghost-host-not-in-config")];
        h.Model.Start();

        h.Time.Advance(StatusReadModel.PollInterval);

        var row = Assert.Single(h.Model.Current.Rows);
        Assert.Equal("prod", row.HostKey);
    }

    [Theory]
    [InlineData(MountState.Draining)]
    [InlineData(MountState.Mounted)]
    [InlineData(MountState.Mounting)]
    public void A_host_removed_from_the_config_keeps_a_row_while_its_drive_is_up_or_going_down(MountState state)
    {
        var host = HostFixtures.Persistent("prod", drive: "P:");
        var h = Build(HostFixtures.Build(HostFixtures.Global(), host));
        h.Supervisor.SnapshotToReturn =
        [
            Mounted("prod"),
            new HostMountSnapshot { HostKey = "gone", State = state, AdministrativelyEnabled = true, Drive = "Q:" },
        ];
        h.Model.Start();

        h.Time.Advance(StatusReadModel.PollInterval);

        var gone = h.Model.Current.Rows.Single(r => r.HostKey == "gone");
        Assert.Equal("Q:", gone.Drive);
        Assert.Contains("removed from the config", gone.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public void A_removed_host_is_dropped_from_the_rows_once_its_drive_is_gone()
    {
        var host = HostFixtures.Persistent("prod", drive: "P:");
        var h = Build(HostFixtures.Build(HostFixtures.Global(), host));
        h.Supervisor.SnapshotToReturn =
        [
            Mounted("prod"),
            new HostMountSnapshot { HostKey = "gone", State = MountState.Draining, AdministrativelyEnabled = true, Drive = "Q:" },
        ];
        h.Model.Start();
        h.Time.Advance(StatusReadModel.PollInterval);
        Assert.Equal(2, h.Model.Current.Rows.Count);

        // The supervisor evicts the host when the drain is confirmed, so it leaves the snapshot.
        h.Supervisor.SnapshotToReturn = [Mounted("prod")];
        h.Time.Advance(StatusReadModel.PollInterval);

        Assert.Equal("prod", Assert.Single(h.Model.Current.Rows).HostKey);
    }

    [Fact]
    public void Aggregate_health_on_the_snapshot_always_matches_DeriveAggregateHealth_over_its_own_rows()
    {
        var host = HostFixtures.Persistent("prod", drive: "P:");
        var h = Build(HostFixtures.Build(HostFixtures.Global(), host));
        h.Supervisor.SnapshotToReturn =
        [
            new HostMountSnapshot
            {
                HostKey = "prod",
                State = MountState.Ready,
                AdministrativelyEnabled = true,
                MountUnavailableReason = "WinFsp is not installed",
            },
        ];
        h.Model.Start();

        h.Time.Advance(StatusReadModel.PollInterval);

        Assert.Equal(AggregateHealth.Error, h.Model.Current.Health);
        Assert.Equal(StatusDerivation.DeriveAggregateHealth(h.Model.Current.Rows), h.Model.Current.Health);
    }

    [Fact]
    public void A_hosts_provisioning_failure_reaches_only_that_hosts_row_and_clears_when_the_source_clears()
    {
        // bs-qwv, through the real StatusReadModel and the real StatusDerivation.
        var hostA = HostFixtures.Persistent("host-a", drive: "P:");
        var hostB = HostFixtures.Persistent("host-b", drive: "Q:");
        var failures = new Dictionary<string, string> { ["host-b"] = "boom for host-b" };
        var time = new FakeTimeProvider();
        var supervisor = new FakeMountSupervisorSnapshotSource
        {
            SnapshotToReturn = [Mounted("host-a"), ReadyOnly("host-b")],
        };
        var model = new StatusReadModel(
            supervisor,
            new FakeHostConfigStore(HostFixtures.Build(HostFixtures.Global(), hostA, hostB)),
            time,
            NullLogger<StatusReadModel>.Instance,
            () => failures);
        model.Start();

        time.Advance(StatusReadModel.PollInterval);

        var a = model.Current.Rows.Single(r => r.HostKey == "host-a");
        var b = model.Current.Rows.Single(r => r.HostKey == "host-b");
        Assert.Equal("P: is mounted", a.StatusText);
        Assert.Null(a.ProvisioningFailure);
        Assert.Equal(StatusCategory.ProvisioningFailed, b.Category);
        Assert.Equal(
            "Q: is not mounted -- the rclone remote for this host could not be set up: boom for host-b",
            b.StatusText);
        Assert.Equal(AggregateHealth.Error, model.Current.Health);

        // A successful re-provision replaces the dictionary; the very next poll must drop the text.
        failures = [];
        time.Advance(StatusReadModel.PollInterval);

        var bAfter = model.Current.Rows.Single(r => r.HostKey == "host-b");
        Assert.NotEqual(StatusCategory.ProvisioningFailed, bAfter.Category);
        Assert.Null(bAfter.ProvisioningFailure);
        Assert.DoesNotContain("rclone remote", bAfter.StatusText, StringComparison.Ordinal);
        Assert.Equal(AggregateHealth.Healthy, model.Current.Health);
    }

    private static HostMountSnapshot ReadyOnly(string hostKey) => new()
    {
        HostKey = hostKey,
        State = MountState.Ready,
        AdministrativelyEnabled = true,
    };

    [Fact]
    public void RecentTransitions_is_carried_through_verbatim_from_the_supervisor()
    {
        var host = HostFixtures.Persistent("prod", drive: "P:");
        var h = Build(HostFixtures.Build(HostFixtures.Global(), host));
        var entry = new MountTransitionEntry
        {
            TimestampUtc = DateTimeOffset.UnixEpoch,
            HostKey = "prod",
            From = MountState.Probing,
            To = MountState.Ready,
            Trigger = "probe ok",
        };
        h.Supervisor.TransitionHistoryToReturn = [entry];
        h.Model.Start();

        h.Time.Advance(StatusReadModel.PollInterval);

        Assert.Same(entry, Assert.Single(h.Model.Current.RecentTransitions));
    }

    [Fact]
    public void Dispose_stops_polling()
    {
        var host = HostFixtures.Persistent("prod", drive: "P:");
        var h = Build(HostFixtures.Build(HostFixtures.Global(), host));
        h.Model.Start();
        h.Time.Advance(StatusReadModel.PollInterval);
        var callsBeforeDispose = h.Supervisor.GetSnapshotCallCount;

        h.Model.Dispose();
        h.Time.Advance(TimeSpan.FromMinutes(5));

        Assert.Equal(callsBeforeDispose, h.Supervisor.GetSnapshotCallCount);
    }
}
