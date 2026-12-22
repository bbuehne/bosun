using Bosun.Configuration;
using Bosun.Supervisor;
using static Bosun.Tests.Hosting.Independent.RemoteProvisioning.Machine;

namespace Bosun.Tests.Hosting.Independent.RemoteProvisioning;

/// <summary>
/// bs-dh6n, R1 to R3 as the user meets them: which machine's files are behind the drive letter. Every mount
/// <see cref="RcdDouble"/> makes is judged when it is made (<see cref="RemoteWorld.AssertSafe"/>), and the drives
/// are read off at the end.
/// </summary>
[Collection(RemoteProvisioningCollection.Name)]
public sealed class RightMachineSpecTests
{
    public static TheoryData<string> Fields => ["hostname", "port", "user", "identity file"];

    private static Machine Changed(Machine machine, string field) => field switch
    {
        "hostname" => machine.MovedTo("b"),
        "port" => machine with { At = machine.At with { Port = 2222 } },
        "user" => machine with { At = machine.At with { User = "someoneelse" } },
        _ => machine with { At = machine.At with { IdentityFile = "C:/fake/other-identity" } },
    };

    [Theory]
    [MemberData(nameof(Fields))]
    public async Task An_edit_whose_rewrite_fails_takes_the_drive_down_and_never_brings_the_old_one_back(string field)
    {
        await using var world = await new RemoteWorld(Persistent("nas", "P:"), Persistent("media", "Q:")).StartedAsync();
        Assert.True(world.IsMountedRight("nas"), world.Explain("nas is not mounted to begin with"));

        world.Rcd.Reject("nas", "disk full");
        world.Edit("nas", m => Changed(m, field));
        await world.QuietAsync();
        var probes = world.Rcd.Count("deep:nas");
        await world.AdvanceAsync(TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(5));

        Assert.DoesNotContain(world.Rcd.Up, m => m.Key == "nas");
        Assert.Equal(1, world.Rcd.Count("mount:nas"));

        // Refused BEFORE the deep probe: a probe through the old remote would log in to the old machine.
        Assert.Equal(probes, world.Rcd.Count("deep:nas"));
        Assert.Equal(MountState.Ready, world.Snapshot("nas").State);
        Assert.Contains("disk full", world.ShownFailure("nas"), StringComparison.Ordinal);
        Assert.True(world.IsMountedRight("media"), world.Explain("media was disturbed"));
        Assert.Equal(1, world.Rcd.Count("mount:media"));

        world.Rcd.Accept("nas");
        await world.AdvanceAsync(TimeSpan.FromMinutes(6), TimeSpan.FromSeconds(5));
        world.AssertEverythingIsTheNewest();
    }

    [Fact]
    public async Task A_restarted_rcd_that_still_has_the_old_address_on_disk_mounts_nothing_through_it()
    {
        // R2: rclone is healthy again and has a remote of the right name. It is the wrong machine.
        await using var world = await new RemoteWorld(Persistent("nas", "P:")).StartedAsync();
        world.Rcd.Reject("nas", "disk full");
        world.Edit("nas", m => m.MovedTo("b"));
        await world.QuietAsync();
        var probes = world.Rcd.Count("deep:nas");

        await world.CrashRcloneAsync();
        await world.AdvanceAsync(TimeSpan.FromSeconds(6));
        Assert.True(world.Orchestrator.Current.RcloneHealthy, world.Explain("rclone did not come back"));
        Assert.Equal("nas.a.example.com", world.Rcd.Remote("nas")!.Hostname);
        Assert.True(await world.RestartRcloneAsync());
        await world.AdvanceAsync(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5));

        Assert.Empty(world.Rcd.Up);
        Assert.Equal(probes, world.Rcd.Count("deep:nas"));

        world.Rcd.Accept("nas");
        await world.AdvanceAsync(TimeSpan.FromMinutes(6), TimeSpan.FromSeconds(5));
        world.AssertEverythingIsTheNewest();
    }

    [Fact]
    public async Task A_restarted_rcd_whose_file_lost_the_last_write_mounts_nothing_until_it_is_written_again()
    {
        // R2: the new address was confirmed, in a process that is gone. What the next one read from disk is older.
        await using var world = await new RemoteWorld(Persistent("nas", "P:")).StartedAsync();
        var old = world.Host("nas").At;
        world.Edit("nas", m => m.MovedTo("b"));
        await world.QuietAsync();
        Assert.True(world.IsMountedRight("nas"), world.Explain("b is not mounted to begin with"));
        var mounts = world.Rcd.Count("mount:nas");

        world.Rcd.LaunchFails = true;
        await world.CrashRcloneAsync();
        world.Rcd.WriteFile("nas", old);
        world.Rcd.Reject("nas", "disk full");
        world.Rcd.LaunchFails = false;
        Assert.True(await world.RestartRcloneAsync());
        await world.AdvanceAsync(TimeSpan.FromMinutes(6), TimeSpan.FromSeconds(5));
        Assert.Equal(old, world.Rcd.Remote("nas"));
        Assert.Equal(mounts, world.Rcd.Count("mount:nas"));

        world.Rcd.Accept("nas");
        await world.AdvanceAsync(TimeSpan.FromMinutes(6), TimeSpan.FromSeconds(5));
        world.AssertEverythingIsTheNewest();
    }

    [Fact]
    public async Task A_first_start_over_a_file_from_an_earlier_run_mounts_nothing_through_the_old_address()
    {
        // hosts.toml was edited while Bosun was not running, and rclone.conf still says the old machine.
        await using var world = new RemoteWorld(Persistent("nas", "P:", "b"));
        world.Rcd.WriteFile("nas", Persistent("nas", "P:", "a").At);
        world.Rcd.Reject("nas", "disk full");
        await world.StartedAsync();
        await world.AdvanceAsync(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5));
        Assert.Empty(world.Rcd.Mounts);
        Assert.Equal(0, world.Rcd.Count("deep:nas"));

        world.Rcd.Accept("nas");
        await world.AdvanceAsync(TimeSpan.FromMinutes(6), TimeSpan.FromSeconds(5));
        world.AssertEverythingIsTheNewest();
    }

    [Theory]
    [MemberData(nameof(Fields))]
    public async Task An_edit_that_lands_during_the_deep_probe_stops_the_mount_and_the_new_machine_is_mounted(string field)
    {
        // R1's second check: the probe passed, through a remote that is no longer known to be right.
        await using var world = new RemoteWorld(Persistent("nas", "P:"));
        var probe = world.Gates.Arm("deep:nas");
        world.BeginStart();
        await world.UntilAsync(() => probe.IsEntered, "the deep probe is under way");

        var write = world.Gates.Arm("create:nas");
        world.Edit("nas", m => Changed(m, field));
        await world.UntilAsync(() => write.IsEntered, "the rewrite is under way");
        probe.Release();
        await world.UntilAsync(() => world.Started, "the start finishes");
        await world.QuietAsync();

        Assert.Empty(world.Rcd.Mounts);
        Assert.Equal(0, world.Rcd.Count("mount:nas"));
        Assert.Equal(0, world.Snapshot("nas").ConsecutiveMountFailures);

        write.Release();
        await world.QuietAsync();
        await world.AdvanceAsync(TimeSpan.FromSeconds(5));
        world.AssertEverythingIsTheNewest();
        Assert.Equal(2, world.Rcd.Count("deep:nas"));
    }

    [Fact]
    public async Task Changing_ones_mind_while_rcd_is_slow_does_not_mount_the_machine_that_was_given_up()
    {
        // a, then b (rcd is slow to write it), then back to a. The read-back for a is answered, and the write
        // to b lands, in the time that answer takes to arrive.
        await using var world = await new RemoteWorld(Persistent("nas", "P:")).StartedAsync();
        var toB = world.Gates.Arm("create:nas");
        world.Edit("nas", m => m.MovedTo("b"));
        await world.UntilAsync(() => toB.IsEntered, "the write to b is with rcd");
        await world.QuietAsync();

        var readBack = world.Gates.Arm("answer:get:nas");
        world.Edit("nas", m => m.MovedTo("a"));
        await world.UntilAsync(() => readBack.IsEntered, "the remote has been read back");
        toB.Release();
        await world.UntilAsync(() => world.Rcd.Remote("nas")!.Hostname == "nas.b.example.com", "b lands");
        await world.QuietAsync();
        readBack.Release();
        await world.QuietAsync();

        await world.AdvanceAsync(TimeSpan.FromMinutes(6), TimeSpan.FromSeconds(5));
        world.AssertEverythingIsTheNewest();
    }

    [Theory]
    [InlineData(2)]
    [InlineData(28)]
    public async Task A_write_that_timed_out_and_lands_late_is_repaired_before_anything_is_mounted(int secondsLate)
    {
        await using var world = await new RemoteWorld(Persistent("nas", "P:"), Persistent("media", "Q:")).StartedAsync();
        var toB = world.Gates.Arm("create:nas");
        world.Edit("nas", m => m.MovedTo("b"));
        await world.UntilAsync(() => toB.IsEntered, "the write to b is with rcd");
        await world.AdvanceAsync(TimeSpan.FromSeconds(11));
        world.Edit("nas", m => m.MovedTo("c"));
        await world.QuietAsync();
        await world.AdvanceAsync(TimeSpan.FromSeconds(secondsLate - 1));
        toB.Release();
        await world.AdvanceAsync(TimeSpan.FromMinutes(6), TimeSpan.FromSeconds(1));

        world.AssertEverythingIsTheNewest();
        Assert.Equal(1, world.Rcd.Count("mount:media"));
    }

    [Fact]
    public async Task A_click_on_an_on_demand_host_is_refused_with_the_reason_and_never_mounts_the_old_machine()
    {
        await using var world = await new RemoteWorld(OnDemand("archive", "Q:")).StartedAsync();
        world.Rcd.Reject("archive", "disk full");
        world.Edit("archive", m => m.MovedTo("b"));
        await world.QuietAsync();

        for (var click = 0; click < 5; click++)
        {
            var refused = await Assert.ThrowsAsync<MountRequestRefusedException>(() => world.Supervisor.RequestMountAsync("archive"));
            Assert.Contains("remote", refused.Message, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(0, world.Rcd.Count("deep:archive"));
        Assert.Empty(world.Rcd.Mounts);

        world.Rcd.Accept("archive");
        await world.AdvanceAsync(TimeSpan.FromMinutes(1));
        await world.Supervisor.RequestMountAsync("archive");
        Assert.True(world.IsMountedRight("archive"), world.Explain("the click did not mount it"));
        world.AssertSafe();
    }

    [Fact]
    public async Task An_on_demand_drive_that_was_up_before_a_sleep_comes_back_even_if_its_remote_was_in_doubt_at_the_last_moment()
    {
        // Rule 1a: a remount record is kept while the remote is the obstacle. Here the remote becomes the obstacle
        // during the remount's own deep probe, because another field of the host is edited, so the mount is
        // abandoned at the second check. The user had this drive up and has not taken it down.
        await using var world = await new RemoteWorld(OnDemand("archive", "Q:")).StartedAsync();
        await world.Supervisor.RequestMountAsync("archive");
        await world.SuspendAsync();
        Assert.Empty(world.Rcd.Up);

        var probe = world.Gates.Arm("deep:archive");
        world.Events.RaiseResume();
        await world.UntilAsync(() => probe.IsEntered, "the remount is probing");
        var write = world.Gates.Arm("create:archive");
        world.Edit("archive", m => m with { At = m.At with { IdentityFile = "C:/fake/new-key" } });
        await world.UntilAsync(() => write.IsEntered, "the rewrite is under way");
        probe.Release();
        await world.QuietAsync();
        Assert.Empty(world.Rcd.Up);

        write.Release();
        await world.AdvanceAsync(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(1));
        Assert.True(world.IsMountedRight("archive"), world.Explain("the drive the user had up did not come back"));
    }

    [Fact]
    public async Task A_drive_whose_machine_did_not_change_stays_up_while_its_remote_cannot_be_checked()
    {
        // Rule 1a, the other side: refusing to mount is not a reason to unmount.
        await using var world = await new RemoteWorld(Persistent("nas", "P:"), Persistent("media", "Q:")).StartedAsync();
        var slow = world.Gates.Arm("get:nas");
        world.Edit("media", m => m with { Path = "/srv/other" });
        await world.UntilAsync(() => slow.IsEntered, "nas is asserted again");
        await world.AdvanceAsync(TimeSpan.FromMinutes(20), TimeSpan.FromSeconds(5));

        Assert.True(world.IsMountedRight("nas"), world.Explain("nas was disturbed"));
        Assert.Equal(1, world.Rcd.Count("mount:nas"));
        world.AssertEverythingIsTheNewest();
    }

    [Fact]
    public async Task A_host_removed_and_put_back_while_its_drive_is_still_coming_down_is_supervised_again()
    {
        // R4: the newest config has the host. The unmount takes a while (rclone is away), and in that time the user
        // deletes the host and undoes it. No later event names the host again, so forgetting it is for good.
        await using var world = await new RemoteWorld(Persistent("nas", "P:"), Persistent("media", "Q:")).StartedAsync();
        var nas = world.Host("nas");
        world.Rcd.LaunchFails = true;
        await world.CrashRcloneAsync();
        world.Publish(world.Host("media"));
        await world.QuietAsync();
        world.Publish(world.Host("media"), nas);
        await world.QuietAsync();

        world.Rcd.LaunchFails = false;
        await world.AdvanceAsync(TimeSpan.FromMinutes(12), TimeSpan.FromSeconds(5));
        world.AssertEverythingIsTheNewest();
    }
}
