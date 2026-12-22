using Bosun.Configuration;
using static Bosun.Tests.Hosting.Independent.RemoteProvisioning.Machine;

namespace Bosun.Tests.Hosting.Independent.RemoteProvisioning;

/// <summary>
/// bs-dh6n, R5 (one host's trouble is its own; failures are shown and retried) and R6 (nothing repeats without a
/// wait). Counts are exact or bounded in every test: the defect this guards against made 795,818 probes in eleven
/// seconds.
/// </summary>
[Collection(RemoteProvisioningCollection.Name)]
public sealed class OthersAndRetriesSpecTests
{
    // ---- one slow host --------------------------------------------------------------------

    [Fact]
    public async Task At_startup_a_host_rclone_is_slow_with_does_not_hold_up_the_others_drives()
    {
        // ARCHITECTURE section 3: "Hosts are called concurrently, so a slow one holds up no other."
        await using var world = new RemoteWorld(Persistent("nas", "P:"), Persistent("media", "Q:"));
        var slow = world.Gates.Arm("get:nas");
        world.BeginStart();
        await world.UntilAsync(() => slow.IsEntered && world.Rcd.Remote("media") is not null, "media is provisioned");
        await world.QuietAsync();
        await world.AdvanceAsync(TimeSpan.FromSeconds(8));

        Assert.True(slow.CallerGaveUpAt is null, "the slow call is still inside its own timeout");
        Assert.True(world.IsMountedRight("media"), world.Explain("media waits for nas"));
    }

    [Fact]
    public async Task After_an_rclone_recovery_a_host_rclone_is_slow_with_does_not_hold_up_the_others_drives()
    {
        await using var world = await new RemoteWorld(Persistent("nas", "P:"), Persistent("media", "Q:")).StartedAsync();
        var slow = world.Gates.Arm("get:nas");
        Assert.True(await world.RestartRcloneAsync());
        await world.UntilAsync(() => slow.IsEntered, "nas is slow");
        await world.QuietAsync();
        await world.AdvanceAsync(TimeSpan.FromSeconds(8));

        Assert.True(slow.CallerGaveUpAt is null, "the slow call is still inside its own timeout");
        Assert.True(world.IsMountedRight("media"), world.Explain("media waits for nas"));
    }

    [Fact]
    public async Task After_an_edit_a_host_rclone_is_slow_with_does_not_hold_up_the_others_drives()
    {
        await using var world = await new RemoteWorld(Persistent("nas", "P:"), Persistent("media", "Q:")).StartedAsync();
        var slow = world.Gates.Arm("create:nas");
        world.Publish(world.Host("nas").MovedTo("b"), world.Host("media").MovedTo("b"));
        await world.UntilAsync(() => slow.IsEntered, "nas is slow");
        await world.QuietAsync();

        Assert.True(world.IsMountedRight("media"), world.Explain("media waits for nas"));
        Assert.DoesNotContain(world.Rcd.Up, m => m.Key == "nas");
        world.AssertSafe();
    }

    [Fact]
    public async Task A_host_that_fails_leaves_the_others_alone_and_is_shown_with_its_reason()
    {
        await using var world = new RemoteWorld(Persistent("nas", "P:"), Persistent("media", "Q:"));
        world.Rcd.Reject("nas", "disk full");
        await world.StartedAsync();

        Assert.True(world.IsMountedRight("media"), world.Explain("media is not mounted"));
        Assert.Contains("disk full", world.ShownFailure("nas"), StringComparison.Ordinal);
        Assert.Null(world.ShownFailure("media"));
        Assert.DoesNotContain(world.Rcd.Mounts, m => m.Key == "nas");
    }

    // ---- retried promptly -----------------------------------------------------------------

    public static TheoryData<string> Reasons => ["resume", "rclone recovers", "another host is edited", "the host is edited"];

    [Theory]
    [MemberData(nameof(Reasons))]
    public async Task A_failed_host_is_tried_again_at_once_after(string reason)
    {
        await using var world = new RemoteWorld(Persistent("nas", "P:"), Persistent("media", "Q:"));
        world.Rcd.Reject("nas", "disk full");
        await world.StartedAsync();

        // Far down the ladder: the next step of its own is five minutes away.
        await world.AdvanceAsync(TimeSpan.FromSeconds(5 + 15 + 30 + 60 + 1));
        world.Rcd.Accept("nas");
        Assert.DoesNotContain(world.Rcd.Up, m => m.Key == "nas");
        switch (reason)
        {
            case "resume":
                await world.SuspendAsync();
                await world.ResumeAsync();
                break;
            case "rclone recovers":
                Assert.True(await world.RestartRcloneAsync());
                break;
            case "another host is edited":
                world.Edit("media", m => m with { Path = "/srv/other" });
                break;
            default:
                world.Edit("nas", m => m.MovedTo("b"));
                break;
        }

        await world.QuietAsync();
        await world.AdvanceAsync(TimeSpan.FromSeconds(2));
        world.AssertEverythingIsTheNewest();
    }

    // ---- nothing repeats ------------------------------------------------------------------

    [Fact]
    public async Task A_refused_host_costs_one_config_call_a_ladder_step_and_no_probe_through_rclone()
    {
        await using var world = new RemoteWorld(Persistent("nas", "P:"), OnDemand("archive", "Q:"));
        world.Rcd.Reject("nas", "disk full");
        world.Rcd.Reject("archive", "disk full");
        await world.StartedAsync();
        await world.AdvanceAsync(TimeSpan.FromHours(4), TimeSpan.FromSeconds(5));

        // 5, 15, 30, 60, then every 300 s: at most 4 + 48 retries of the first attempt.
        Assert.InRange(world.Rcd.Count("create:nas"), 10, 54);
        Assert.InRange(world.Rcd.Count("create:archive"), 10, 54);
        Assert.Equal(0, world.Rcd.Count("deep:nas") + world.Rcd.Count("deep:archive"));
        Assert.Equal(0, world.Rcd.Count("mount:nas") + world.Rcd.Count("mount:archive"));

        // interval_seconds = 60 for the persistent host; the on-demand one is not polled (ADR-008).
        Assert.InRange(world.Rcd.Count("shallow:nas"), 200, 300);
        Assert.InRange(world.Rcd.Count("shallow:archive"), 1, 3);
    }

    [Fact]
    public async Task A_host_whose_every_call_times_out_costs_one_call_a_window()
    {
        await using var world = new RemoteWorld(Persistent("nas", "P:"));
        world.Gates.Arm("get:nas");
        world.Gates.Arm("create:nas");
        world.BeginStart();
        await world.QuietAsync();
        for (var step = 0; step < 720; step++)
        {
            // Every request for nas is held, however many there are, and the world lets each go nearly 30 s after its
            // caller gave up.
            world.Gates.Arm("get:nas");
            world.Gates.Arm("create:nas");
            await world.AdvanceAsync(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        }

        // Each call opens a window of 30 s: 120 calls an hour at the very most.
        Assert.InRange(world.Rcd.Count("get:nas"), 5, 121);
        Assert.InRange(world.Rcd.Count("create:nas"), 5, 121);
        world.AssertSafe();
    }

    [Fact]
    public async Task An_abandoned_mount_rests_until_the_remote_is_confirmed_however_often_it_is_abandoned()
    {
        // The loop that was real: refused right before mount/mount, drained, enabled again, probed again. Here the
        // remote is put in doubt during the probe, twelve times over.
        await using var world = await new RemoteWorld(Persistent("nas", "P:")).StartedAsync();
        const int times = 12;
        for (var i = 0; i < times; i++)
        {
            var user = $"user{i}";
            var probe = world.Gates.Arm("deep:nas");
            world.Rcd.Accept("nas");
            world.Edit("nas", m => m with { At = m.At with { User = user } });
            await world.UntilAsync(() => probe.IsEntered, "the new account is probed");
            var probes = world.Rcd.Count("deep:nas");

            world.Rcd.Reject("nas", "disk full");
            world.Edit("nas", m => m with { At = m.At with { User = $"{user}-again" } });
            await world.UntilAsync(() => world.ShownFailure("nas") is not null, "the rewrite fails");
            probe.Release();
            await world.QuietAsync();
            await world.AdvanceAsync(TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(10));

            Assert.Empty(world.Rcd.Up);
            Assert.Equal(probes, world.Rcd.Count("deep:nas"));
            Assert.Equal(0, world.Snapshot("nas").ConsecutiveMountFailures);
        }

        world.Rcd.Accept("nas");
        await world.AdvanceAsync(TimeSpan.FromMinutes(6), TimeSpan.FromSeconds(5));
        world.AssertEverythingIsTheNewest();
        Assert.Equal(times + 2, world.Rcd.Count("deep:nas"));
    }

    [Fact]
    public async Task While_rclone_is_down_nothing_is_probed_through_it_or_written_to_it()
    {
        await using var world = await new RemoteWorld(Persistent("nas", "P:"), OnDemand("archive", "Q:")).StartedAsync();
        world.Rcd.LaunchFails = true;
        await world.CrashRcloneAsync();
        await world.AdvanceAsync(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5));
        var before = (world.Rcd.Count("deep:nas"), world.Rcd.Count("get:nas"), world.Rcd.Count("create:nas"));
        for (var i = 0; i < 10; i++)
        {
            await world.SuspendAsync();
            await world.ResumeAsync();
            world.Events.RaiseNetworkAddressChanged();
            await world.AdvanceAsync(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5));
        }

        Assert.Equal(before, (world.Rcd.Count("deep:nas"), world.Rcd.Count("get:nas"), world.Rcd.Count("create:nas")));

        world.Rcd.LaunchFails = false;
        await world.AdvanceAsync(TimeSpan.FromMinutes(6), TimeSpan.FromSeconds(5));
        world.AssertEverythingIsTheNewest();
    }

    [Fact]
    public async Task An_rclone_that_keeps_crashing_costs_a_bounded_number_of_calls_each_time()
    {
        await using var world = await new RemoteWorld(Persistent("nas", "P:"), Persistent("media", "Q:")).StartedAsync();
        for (var i = 1; i <= 30; i++)
        {
            await world.CrashRcloneAsync();
            await world.AdvanceAsync(TimeSpan.FromSeconds(6));

            // For each crash one round of provisioning and one probe that leads to a mount; twice that is the bound.
            Assert.True(world.Rcd.Count("get:nas") <= 1 + (2 * i), world.Explain("provisioning repeats"));
            Assert.True(world.Rcd.Count("deep:nas") <= 1 + (2 * i), world.Explain("deep probes repeat"));
        }

        await world.AdvanceAsync(TimeSpan.FromMinutes(6), TimeSpan.FromSeconds(5));
        world.AssertEverythingIsTheNewest();
    }

    // ---- what a handler does --------------------------------------------------------------

    [Fact]
    public async Task A_status_handler_that_throws_does_not_stop_rclones_recovery_from_provisioning_again()
    {
        // R7. The window's handler throws once, when rclone goes down. The next rclone has to be provisioned and
        // the drives have to come back.
        await using var world = await new RemoteWorld(Persistent("nas", "P:")).StartedAsync();
        var thrown = 0;
        world.Orchestrator.ReadinessChanged += (_, e) =>
        {
            if (!e.Readiness.RcloneHealthy && Interlocked.Increment(ref thrown) == 1)
            {
                throw new InvalidOperationException("a handler of ReadinessChanged threw");
            }
        };

        // Where the exception surfaces is not the claim here; that the user's own restart then works is.
        await Record.ExceptionAsync(() => world.RestartRcloneAsync());
        Assert.True(thrown > 0, "the handler never threw");
        await Record.ExceptionAsync(() => world.RestartRcloneAsync());
        await world.AdvanceAsync(TimeSpan.FromMinutes(6), TimeSpan.FromSeconds(5));
        Assert.True(world.Rcd.Alive, "rclone is not up, so nothing below means anything");
        world.AssertEverythingIsTheNewest();
    }

    [Fact]
    public async Task A_status_handler_that_throws_on_a_failed_host_does_not_stop_its_retries()
    {
        await using var world = new RemoteWorld(Persistent("nas", "P:"), Persistent("media", "Q:"));
        world.Rcd.Reject("nas", "disk full");
        await world.StartedAsync();
        world.Orchestrator.ReadinessChanged += (_, _) => throw new InvalidOperationException("a handler of ReadinessChanged threw");
        world.Rcd.Reject("nas", "still full");
        await world.AdvanceAsync(TimeSpan.FromSeconds(6));
        world.Rcd.Accept("nas");
        await world.AdvanceAsync(TimeSpan.FromMinutes(6), TimeSpan.FromSeconds(5));

        world.AssertEverythingIsTheNewest();
    }
}
