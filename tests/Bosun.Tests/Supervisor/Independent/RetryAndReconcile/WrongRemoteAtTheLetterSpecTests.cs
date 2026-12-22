using Bosun.Supervisor;
using Bosun.Tests.Hosting.Independent.StartupWindow;
using static Bosun.Tests.Hosting.Independent.StartupWindow.HostSpec;

namespace Bosun.Tests.Supervisor.Independent.RetryAndReconcile;

/// <summary>
/// bs-nhvs, the reconciliation item (ADR-017: "a mount pointing at the wrong host gets caught"), together with
/// what else can be going on: a suspend, the user's own unmount, an edit under way. The letter must stop showing
/// the other machine's files, the right ones come back only behind fresh probes (I1), and the correction may
/// undo neither the suspend (I8) nor the user (ADR-015).
/// </summary>
public sealed class WrongRemoteAtTheLetterSpecTests
{
    private static readonly HostSpec Nas = Persistent("nas", "P:");
    private static readonly HostSpec Media = Persistent("media", "Q:");
    private static readonly HostSpec Stranger = Persistent("stranger", "P:");

    /// <summary>One reconciliation interval (30 s) and not a second more.</summary>
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);

    private static async Task<SupervisorWorld> StrangerAtPAsync(HostSpec? nas = null)
    {
        var world = new SupervisorWorld([nas ?? Nas, Media]);
        await world.StartedAsync();
        if (world.State("nas") != MountState.Mounted)
        {
            await world.QuiesceAsync(world.Supervisor.RequestMountAsync("nas"));
        }

        Assert.True(world.Rclone.Replace("P:", Stranger));
        Assert.Equal("P: stranger, Q: media", world.Up);
        return world;
    }

    /// <summary><b>Catches:</b> a wrong drive that a network change leaves up until the next tick: it re-derives
    /// what is mounted at once (ADR-017), with no clock advance.</summary>
    [Fact]
    public async Task A_network_change_corrects_the_letter_at_once()
    {
        await using var world = await StrangerAtPAsync();

        await world.QuiesceAsync(world.Supervisor.NetworkChangedAsync());

        world.AssertAtRest();
        Assert.Equal("P: nas, Q: media", world.Up);
        Assert.Single(world.Tape.Of(Happened.Unmount));
        await world.AssertQuietForTenMinutesAsync();
    }

    /// <summary><b>Catches:</b> a correction and a suspend that meet and between them leave the other machine's
    /// drive up through the sleep, or mount nas while the machine goes to sleep, or mount it twice at the wake.</summary>
    /// <param name="point">The call of the reconciliation (or of what follows it) the suspend finds under way.</param>
    /// <param name="deaf">Whether that call answers normally although the suspend gave up on it.</param>
    [Theory]
    [InlineData("list", false)]
    [InlineData("list", true)]
    [InlineData("unmount:P:", true)]
    [InlineData("shallow:nas", true)]
    [InlineData("deep:nas", true)]
    [InlineData("mount:nas", true)]
    public async Task A_suspend_at_any_point_of_the_correction_takes_everything_down_and_the_wake_brings_the_right_drive(string point, bool deaf)
    {
        await using var world = await StrangerAtPAsync();
        var hold = world.Checkpoints.Arm(point, deaf);
        world.Time.Advance(Tick);
        await world.ReachAsync(hold);

        var suspend = world.Suspend();
        if (deaf)
        {
            hold.Release();
        }

        await world.QuiesceAsync(suspend);
        world.AssertRules();
        Assert.Equal("", world.Up);
        await world.PassAsync(TimeSpan.FromMinutes(6));
        world.AssertRules();
        Assert.Equal("", world.Up);

        var wake = world.Tape.Count;
        await world.QuiesceAsync(world.Resume());
        world.AssertAtRest();
        Assert.Equal("P: nas, Q: media", world.Up);
        Assert.Equal(1, world.Sent(Happened.MountSent, "nas", wake));
        await world.AssertQuietForTenMinutesAsync();
    }

    /// <summary><b>Catches:</b> a letter that was taken over during the sleep (rclone would not let go of it, so
    /// nas was still draining) and that nas then mounts over, or takes for its own.</summary>
    [Fact]
    public async Task A_letter_taken_over_while_the_suspends_unmount_is_stuck_is_cleared_before_nas_mounts_again()
    {
        await using var world = new SupervisorWorld([Nas, Media]);
        await world.StartedAsync();
        world.Rclone.Stick("P:");
        await world.QuiesceAsync(world.Suspend());
        Assert.True(world.Rclone.Replace("P:", Stranger));

        await world.QuiesceAsync(world.Resume());
        await world.PassAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("P: stranger, Q: media", world.Up);
        Assert.Equal(MountState.Draining, world.State("nas"));
        world.Rclone.UnstickAll();
        await world.PassAsync(TimeSpan.FromSeconds(10));

        world.AssertAtRest();
        Assert.Equal("P: nas, Q: media", world.Up);
    }

    /// <summary><b>Catches:</b> a correction that brings back a drive the user has just unmounted: it drains as
    /// Automatic, and an automatic drain re-enables the host.</summary>
    /// <param name="when">When the user clicks: before the tick, or while the tick is in the named call.</param>
    [Theory]
    [InlineData("before")]
    [InlineData("mount:nas")]
    public async Task The_users_unmount_holds_whatever_the_correction_is_doing(string when)
    {
        await using var world = await StrangerAtPAsync();
        Task click;
        if (when == "before")
        {
            click = world.Supervisor.RequestUnmountAsync("nas");
        }
        else
        {
            var hold = world.Checkpoints.Arm(when, deaf: true);
            world.Time.Advance(Tick);
            await world.ReachAsync(hold);
            click = world.Supervisor.RequestUnmountAsync("nas");
            hold.Release();
        }

        await world.QuiesceAsync(click);
        await world.PassAsync(TimeSpan.FromMinutes(6));

        world.AssertAtRest(parked: new HashSet<string> { "nas" });
        Assert.Equal("Q: media", world.Up);
        await world.AssertQuietForTenMinutesAsync();
    }

    /// <summary><b>Catches:</b> a tick that judges a letter by a definition an edit has just replaced, or that drains
    /// a host the edit is already draining: two drains, two mounts, or a drive at the wrong letter.</summary>
    /// <param name="edit">letter, folder, machine, off or removed.</param>
    /// <param name="stuck">Whether rcd holds on to P: until after the next ticks.</param>
    [Theory]
    [InlineData("letter", false)]
    [InlineData("letter", true)]
    [InlineData("folder", false)]
    [InlineData("folder", true)]
    [InlineData("machine", true)]
    [InlineData("off", true)]
    [InlineData("removed", true)]
    [InlineData("removed", false)]
    public async Task An_edit_and_the_ticks_around_it_drain_the_wrong_drive_once(string edit, bool stuck)
    {
        await using var world = await StrangerAtPAsync();
        if (stuck)
        {
            world.Rclone.Stick("P:");
        }

        var release = world.Block();
        var edited = world.Edit("nas", h => edit switch
        {
            "letter" => h! with { Drive = "T:" },
            "folder" => h! with { RemotePath = "/srv/other" },
            "machine" => h! with { Site = "b" },
            "off" => TerminalOnly("nas"),
            _ => null,
        });
        world.Time.Advance(Tick); // the tick is queued behind the edit
        release.SetResult();
        await world.QuiesceAsync(edited);
        if (stuck)
        {
            await world.PassAsync(TimeSpan.FromSeconds(65));
            Assert.Equal("P: stranger, Q: media", world.Up);
            Assert.Equal(1, world.Sent(Happened.MountSent, "nas"));
            world.Rclone.UnstickAll();
        }

        await world.PassAsync(TimeSpan.FromSeconds(10));

        world.AssertAtRest();
        Assert.Single(world.DrainCauses("nas"));
        Assert.Equal(edit is "off" or "removed" ? 1 : 2, world.Sent(Happened.MountSent, "nas"));
        await world.AssertQuietForTenMinutesAsync();
    }

    /// <summary><b>Catches:</b> a reconciliation that, while two hosts exchange letters, finds each letter serving
    /// the other's files and drains again what has just been mounted, or a mount sent to a letter not yet free.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Two_hosts_that_exchange_letters_end_with_their_own_files_and_one_mount_each(bool stuck)
    {
        await using var world = new SupervisorWorld([Nas, Media]);
        await world.StartedAsync();
        if (stuck)
        {
            world.Rclone.Stick("P:");
        }

        await world.QuiesceAsync(world.Edit(Nas with { Drive = "Q:" }, Media with { Drive = "P:" }));
        await world.PassAsync(TimeSpan.FromSeconds(65));
        world.AssertRules();
        world.Rclone.UnstickAll();
        await world.PassAsync(TimeSpan.FromSeconds(10));

        world.AssertAtRest();
        Assert.Equal("P: media, Q: nas", world.Up);
        Assert.Equal(2, world.Sent(Happened.MountSent, "nas"));
        Assert.Equal(2, world.Sent(Happened.MountSent, "media"));
        await world.AssertQuietForTenMinutesAsync();
    }

    /// <summary><b>Catches:</b> a check that asks only whether a letter serves some configured host: here both
    /// letters show nas. And a correction that takes nas's own, healthy drive down as well.</summary>
    [Fact]
    public async Task A_letter_that_shows_another_configured_hosts_files_is_corrected_without_touching_that_host()
    {
        await using var world = new SupervisorWorld([Nas, Media]);
        await world.StartedAsync();
        Assert.True(world.Rclone.Replace("Q:", Nas));

        await world.PassAsync(Tick);

        world.AssertAtRest();
        Assert.Equal("P: nas, Q: media", world.Up);
        Assert.Equal(1, world.Sent(Happened.MountSent, "nas"));
        Assert.Empty(world.DrainCauses("nas"));
    }

    /// <summary><b>Catches:</b> a correction that mounts an on-demand drive again by itself (rule 6), or that gives
    /// it a record for the next wake (ADR-022 decision 6: a suspend only).</summary>
    [Fact]
    public async Task An_on_demand_drive_that_was_corrected_stays_down_also_after_the_next_sleep()
    {
        await using var world = await StrangerAtPAsync(OnDemand("nas", "P:"));

        await world.PassAsync(Tick);
        Assert.Equal("Q: media", world.Up);
        Assert.Equal(MountState.Ready, world.State("nas"));
        await world.QuiesceAsync(world.Suspend());
        await world.QuiesceAsync(world.Resume());

        world.AssertAtRest();
        Assert.Equal("Q: media", world.Up);
    }

    /// <summary><b>Catches:</b> a correction that works only once, or that repeats without a pause when the wrong
    /// drive is put back each time: one correction per tick, each behind fresh probes, until the cause is gone.</summary>
    [Fact]
    public async Task A_letter_that_is_taken_over_again_and_again_is_corrected_once_per_tick()
    {
        await using var world = await StrangerAtPAsync();
        for (var i = 1; i <= 5; i++)
        {
            await world.PassAsync(Tick);
            Assert.Equal("P: nas, Q: media", world.Up);
            Assert.Equal(1 + i, world.Sent(Happened.MountSent, "nas"));
            Assert.True(world.Rclone.Replace("P:", Stranger));
        }

        await world.PassAsync(Tick);
        world.AssertAtRest();
        await world.AssertQuietForTenMinutesAsync();
    }
}
