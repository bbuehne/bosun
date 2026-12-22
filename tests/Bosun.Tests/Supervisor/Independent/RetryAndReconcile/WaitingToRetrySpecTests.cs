using Bosun.Configuration;
using Bosun.Supervisor;
using Bosun.Tests.Hosting.Independent.StartupWindow;
using static Bosun.Tests.Hosting.Independent.StartupWindow.HostSpec;

namespace Bosun.Tests.Supervisor.Independent.RetryAndReconcile;

/// <summary>
/// bs-nhvs: a host that waits to retry a failed mount, or whose failed mount is still draining, while edits,
/// network changes and power events arrive in combination. ARCHITECTURE section 4, Backoff: the first pause is
/// one rung (5 s) long and never skipped by itself; an edit that affects the mount, a network change and a
/// resume end it; mode none and a removal cancel it; and there is one retry loop, whatever ended the pause.
/// </summary>
/// <remarks>The ladder is the default one: 5, 15, 30, 60, 300 seconds.</remarks>
public sealed class WaitingToRetrySpecTests
{
    private static readonly HostSpec Nas = Persistent("nas", "P:");
    private static readonly HostSpec Media = Persistent("media", "Q:");

    private const int Always = int.MaxValue;

    /// <summary>nas was refused <paramref name="failures"/> times and waits; media is up.</summary>
    private static async Task<SupervisorWorld> WaitingAsync(int failures = 1, int moreRefusals = 0)
    {
        var world = new SupervisorWorld([Nas, Media]);
        world.Rclone.RefuseMounts("nas", failures);
        await world.StartedAsync();
        foreach (var rung in new[] { 5, 15, 30, 60, 300 }.Take(failures - 1))
        {
            await world.PassAsync(TimeSpan.FromSeconds(rung));
        }

        Assert.Equal(MountState.Disabled, world.State("nas"));
        Assert.Equal(failures, world.Sent(Happened.MountSent, "nas"));
        world.Rclone.RefuseMounts("nas", moreRefusals);
        return world;
    }

    /// <summary>nas was refused once, but its drive came up all the same and rclone does not let go of it: the
    /// drain stays unconfirmed until the test ends that.</summary>
    private static async Task<SupervisorWorld> FailedMountThatWillNotGoAsync()
    {
        var world = new SupervisorWorld([Nas, Media]);
        world.Rclone.RefuseMounts("nas", 1);
        var hold = world.Checkpoints.Arm("mount:nas", deaf: true);
        _ = world.Start();
        await world.ReachAsync(hold);
        world.Rclone.Take("P:", Nas);
        world.Rclone.Stick("P:");
        hold.Release();
        await world.QuiesceAsync();
        Assert.Equal(MountState.Draining, world.State("nas"));
        return world;
    }

    /// <summary>nas was refused once and the unmount that follows is with rclone.</summary>
    private static async Task<SupervisorWorld> FailedMountStillDrainingAsync()
    {
        var world = new SupervisorWorld([Nas, Media]);
        world.Rclone.RefuseMounts("nas", 1);
        var hold = world.Checkpoints.Arm("unmount:P:", deaf: true);
        _ = world.Start();
        await world.ReachAsync(hold);
        Assert.Equal(MountState.Draining, world.State("nas"));
        return world;
    }

    // ------------------------------------------------------------------------------------------
    // The timer that has already fired
    // ------------------------------------------------------------------------------------------

    /// <summary><b>Catches:</b> a retry that was already queued when something else ended the pause, and then
    /// enables the host a second time (a second mount, or a second loop of probes), or enables a host that has
    /// since been removed, switched off or suspended.</summary>
    /// <param name="order">t the retry timer fires, N network change, S suspend, R resume; edits: L new letter,
    /// 0 mode none, 1 back to persistent, X removed, A added again. All queued before any of them runs.</param>
    /// <param name="mounts">How many mounts of nas are sent once they do.</param>
    [Theory]
    [InlineData("tN", 1)]
    [InlineData("Nt", 1)]
    [InlineData("tL", 2)] // the retry mounts at the old letter, the edit moves it
    [InlineData("Lt", 1)]
    [InlineData("0t", 0)]
    [InlineData("Xt", 0)]
    [InlineData("01t", 1)]
    [InlineData("0t1", 1)]
    [InlineData("XAt", 1)]
    [InlineData("XtA", 1)]
    [InlineData("St", 0)]
    [InlineData("tS", 0)]
    [InlineData("tSR", 1)]
    [InlineData("StR", 1)]
    [InlineData("SRt", 1)]
    [InlineData("NtN", 1)]
    [InlineData("SNtR", 1)]
    [InlineData("S0tR", 0)]
    [InlineData("SXtRA", 1)]
    public async Task A_retry_that_has_already_fired_does_not_add_to_what_overtook_it(string order, int mounts)
    {
        await using var world = await WaitingAsync();
        var before = world.Sent(Happened.MountSent, "nas");
        var release = world.Block();
        foreach (var e in order)
        {
            if (e == 't')
            {
                world.Time.Advance(TimeSpan.FromSeconds(5));
            }
            else
            {
                _ = Raise(world, e);
            }
        }

        release.SetResult();
        await world.QuiesceAsync();

        world.AssertRules();
        Assert.True(world.Sent(Happened.MountSent, "nas") - before == mounts, world.Explain($"expected {mounts} mounts of nas"));
        if (!world.Asleep)
        {
            world.AssertAtRest();
            await world.AssertQuietForTenMinutesAsync();
        }
    }

    /// <summary><b>Catches:</b> two retry loops against one drain. The drain's retry timer has fired and its step is
    /// queued behind a suspend that drives the same drain again and arms a timer of its own; the queued step then
    /// arms another.</summary>
    [Fact]
    public async Task A_drain_retry_that_has_already_fired_does_not_become_a_second_loop_behind_a_suspend()
    {
        await using var world = new SupervisorWorld([Nas, Media]);
        await world.StartedAsync();
        world.Rclone.Stick("P:");
        await world.QuiesceAsync(world.Supervisor.RepairAllAsync());
        Assert.Equal(MountState.Draining, world.State("nas"));

        var release = world.Block();
        _ = world.Suspend();
        world.Time.Advance(TimeSpan.FromSeconds(5));
        release.SetResult();
        await world.QuiesceAsync();

        var from = world.Tape.Count;
        await world.PassAsync(TimeSpan.FromSeconds(30));
        Assert.True(
            world.Tape.Of(Happened.Unmount).Count(e => e.Index >= from && e.Drive == "P:") == 6,
            world.Explain($"one unmount every 5 s was expected in 30 s, from {from}"));
        world.AssertRules();
    }

    // ------------------------------------------------------------------------------------------
    // Off, removed, and back
    // ------------------------------------------------------------------------------------------

    /// <summary><b>Catches:</b> a host left for ever in Disabled after it was switched off or removed while it
    /// waited, and then wanted again: nothing is armed for it any more, so the edit itself has to begin it. Also
    /// a new beginning that still carries the old ladder.</summary>
    [Theory]
    [InlineData("01", MountMode.Persistent)]
    [InlineData("0D", MountMode.OnDemand)]
    [InlineData("0D1", MountMode.Persistent)]
    [InlineData("XA", MountMode.Persistent)]
    [InlineData("0XA", MountMode.Persistent)]
    [InlineData("010101", MountMode.Persistent)]
    public async Task A_host_taken_off_while_it_waits_and_wanted_again_begins_at_once(string edits, MountMode mode)
    {
        await using var world = await WaitingAsync(failures: 3);
        world.Rclone.RefuseMounts("nas", 0);
        foreach (var e in edits)
        {
            await world.QuiesceAsync(Raise(world, e));

            // Long enough for the pause it was in (30 s) to run out while the host is off.
            if (e is '0' or 'X')
            {
                await world.PassAsync(TimeSpan.FromSeconds(60));
                Assert.Equal("Q: media", world.Up);
            }
        }

        world.AssertAtRest();
        Assert.Equal(mode == MountMode.Persistent ? MountState.Mounted : MountState.Ready, world.State("nas"));
        await world.AssertQuietForTenMinutesAsync();
    }

    /// <summary><b>Catches:</b> a host edited, switched off or removed while the drain of its failed mount runs, for
    /// which the end of that drain then does what was decided before the edit: evicts a host that is wanted again,
    /// enables one that is not, waits out a pause for a definition that is gone, or skips the pause for one that
    /// was not changed.</summary>
    /// <param name="edits">As above; C nas gets a new display name and W media a new folder, neither of
    /// which can have cured the failure.</param>
    /// <param name="after">nas, as soon as the drain has ended and no time has passed.</param>
    [Theory]
    [MemberData(nameof(EditsWhileItDrains))]
    public async Task Edits_queued_behind_the_unmount_of_a_failed_mount_decide_what_comes_after_it(string edits, MountState? after)
    {
        await using var world = await FailedMountStillDrainingAsync();
        foreach (var e in edits)
        {
            _ = Raise(world, e);
        }

        world.Checkpoints.ReleaseAll();
        await world.QuiesceAsync();

        world.AssertRules();
        Assert.True(world.Find("nas")?.State == after, world.Explain($"expected {after?.ToString() ?? "gone"}"));
        await world.PassAsync(TimeSpan.FromSeconds(5));
        world.AssertAtRest();
        await world.AssertQuietForTenMinutesAsync();
    }

    /// <summary>As above, but the edits are handled while the host is draining, not queued behind it.</summary>
    /// <param name="edits">As above.</param>
    /// <param name="after">nas, as soon as the drain has ended and no more time has passed.</param>
    [Theory]
    [MemberData(nameof(EditsWhileItDrains))]
    public async Task Edits_handled_while_a_failed_mount_drains_decide_what_comes_after_it(string edits, MountState? after)
    {
        await using var world = await FailedMountThatWillNotGoAsync();
        foreach (var e in edits)
        {
            await world.QuiesceAsync(Raise(world, e));
            Assert.Empty(world.Tape.Of(Happened.MountDone, "nas"));
        }

        world.Rclone.UnstickAll();
        await world.PassAsync(TimeSpan.FromSeconds(5));

        world.AssertRules();
        Assert.True(world.Find("nas")?.State == after, world.Explain($"expected {after?.ToString() ?? "gone"}"));
        await world.PassAsync(TimeSpan.FromSeconds(5));
        world.AssertAtRest();
        await world.AssertQuietForTenMinutesAsync();
    }

    public static TheoryData<string, MountState?> EditsWhileItDrains => new()
    {
        { "", MountState.Disabled },
        { "W", MountState.Disabled },
        { "C", MountState.Disabled },
        { "LC", MountState.Mounted },
        { "L", MountState.Mounted },
        { "F", MountState.Mounted },
        { "LF", MountState.Mounted },
        { "0", MountState.Disabled },
        { "01", MountState.Mounted },
        { "0L1", MountState.Mounted },
        { "X", null },
        { "XA", MountState.Mounted },
        { "XAX", null },
        { "XAXA", MountState.Mounted },
        { "XA0", MountState.Disabled },
        { "LSR", MountState.Mounted },
        { "SLR", MountState.Mounted },
        { "SXAR", MountState.Mounted },
    };

    /// <summary><b>Catches:</b> an edit applied during a sleep that acts at once instead of at the wake, or one
    /// that is forgotten by the wake.</summary>
    [Theory]
    [InlineData("L", "Q: media, T: nas")]
    [InlineData("F", "P: nas, Q: media")]
    [InlineData("0", "Q: media")]
    [InlineData("01", "P: nas, Q: media")]
    [InlineData("X", "Q: media")]
    [InlineData("XA", "P: nas, Q: media")]
    [InlineData("D", "Q: media")]
    [InlineData("DL1", "P: nas, Q: media")]
    [InlineData("LNNL", "P: nas, Q: media")]
    public async Task What_is_edited_during_a_sleep_is_done_at_the_wake_and_not_before(string edits, string up)
    {
        await using var world = await WaitingAsync(failures: 2);
        await world.QuiesceAsync(world.Suspend());
        foreach (var e in edits)
        {
            await world.QuiesceAsync(Raise(world, e));
            await world.PassAsync(TimeSpan.FromSeconds(20)); // the pause it was in, and more, passes asleep
            world.AssertRules();
        }

        var wake = world.Tape.Count;
        await world.QuiesceAsync(world.Resume());

        world.AssertAtRest();
        Assert.Equal(up, world.Up);
        Assert.True(world.Sent(Happened.MountSent, "nas", wake) <= 1);
        await world.AssertQuietForTenMinutesAsync();
    }

    // ------------------------------------------------------------------------------------------
    // Network changes in bursts
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// <b>Catches:</b> an old retry timer left running next to the new one after a network change, an edit or a
    /// resume. The mount goes on failing, so each loop shows as its own series of attempts. After the last event
    /// there is one attempt at 5, 20, 50, 110 and 410 seconds, and nothing in between.
    /// </summary>
    /// <param name="burst">N network change, E an edit that affects the mount, S and R; each fully handled.</param>
    /// <param name="attempts">How many of them try the mount.</param>
    [Theory]
    [InlineData("N", 1)]
    [InlineData("NNNNNN", 6)]
    [InlineData("NEN", 3)]
    [InlineData("EEE", 3)]
    [InlineData("SR", 1)]
    [InlineData("NSNNRN", 3)]
    [InlineData("SRSRSR", 3)]
    public async Task However_often_the_pause_is_cut_short_there_is_one_retry_loop_from_the_first_rung(string burst, int attempts)
    {
        await using var world = await WaitingAsync(failures: 4, moreRefusals: Always);
        var before = world.Sent(Happened.MountSent, "nas");
        foreach (var e in burst)
        {
            await world.QuiesceAsync(Raise(world, e));
        }

        Assert.True(world.Sent(Happened.MountSent, "nas") - before == attempts, world.Explain($"expected {attempts} attempts"));
        await AssertOneLadderFromHereAsync(world);
    }

    /// <summary><b>Catches:</b> a burst that arrives while the retry's own mount is with rclone, and is then
    /// answered by more attempts than there were changes, or by several loops.</summary>
    [Fact]
    public async Task A_burst_during_the_retrys_own_mount_is_no_storm()
    {
        await using var world = await WaitingAsync(failures: 2);
        var hold = world.Checkpoints.Arm("deep:nas", deaf: true);
        world.Time.Advance(TimeSpan.FromSeconds(15));
        await world.ReachAsync(hold);
        world.Rclone.RefuseMounts("nas", Always);
        var before = world.Sent(Happened.MountSent, "nas");
        for (var i = 0; i < 5; i++)
        {
            _ = Raise(world, 'N');
        }

        hold.Release();
        await world.QuiesceAsync();

        Assert.InRange(world.Sent(Happened.MountSent, "nas") - before, 1, 1 + 5);
        await AssertOneLadderFromHereAsync(world);
    }

    /// <summary><b>Catches:</b> a network change that starts something for a host whose failed mount still drains:
    /// a second unmount loop, or an attempt at a letter rcd still holds. And one that, once the drain has ended,
    /// is taken for a reason to skip the pause that this failure has earned.</summary>
    [Fact]
    public async Task A_burst_while_the_failed_mount_drains_starts_nothing()
    {
        await using var world = new SupervisorWorld([Nas, Media]);
        await world.StartedAsync();
        world.Rclone.Stick("P:");
        await world.QuiesceAsync(world.Supervisor.RepairAllAsync());
        await world.PassAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(MountState.Draining, world.State("nas"));

        var from = world.Tape.Count;
        for (var i = 0; i < 5; i++)
        {
            await world.QuiesceAsync(Raise(world, 'N'));
        }

        Assert.Equal(0, world.Sent(Happened.ShallowProbe, "nas", from));
        await world.PassAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, world.Sent(Happened.MountSent, "nas"));
        Assert.True(
            world.Tape.Of(Happened.Unmount).Count(e => e.Index >= from && e.Drive == "P:") == 6,
            world.Explain($"one unmount every 5 s was expected in 30 s, from {from}"));
    }

    /// <summary><b>Catches:</b> network changes queued around a suspend of which one still enables a waiting host
    /// after the suspend has arrived.</summary>
    [Fact]
    public async Task A_burst_with_a_suspend_in_it_mounts_nothing_until_the_wake()
    {
        await using var world = await WaitingAsync();
        var before = world.Sent(Happened.MountSent);
        var release = world.Block();
        foreach (var e in "NNSNN")
        {
            _ = Raise(world, e);
        }

        release.SetResult();
        await world.QuiesceAsync();

        Assert.Equal(before, world.Sent(Happened.MountSent));
        world.AssertRules();
        await world.QuiesceAsync(world.Resume());
        world.AssertAtRest();
        Assert.Equal(before + 2, world.Sent(Happened.MountSent)); // nas and media, once each
        await world.AssertQuietForTenMinutesAsync();
    }

    /// <summary><b>Catches:</b> a network change that mounts an on-demand host whose own mount had failed: ending a
    /// pause is not a click (rule 6).</summary>
    [Theory]
    [InlineData('N')]
    [InlineData('E')]
    [InlineData('R')]
    public async Task An_on_demand_host_whose_mount_failed_is_probed_but_not_mounted_by_itself(char e)
    {
        await using var world = new SupervisorWorld([OnDemand("nas", "P:"), Media]);
        await world.StartedAsync();
        world.Rclone.RefuseMounts("nas", 1);
        var click = world.Supervisor.RequestMountAsync("nas");
        await world.QuiesceAsync();
        await Task.WhenAny(click).WaitAsync(SupervisorWorld.Guard);
        Assert.Equal(MountState.Disabled, world.State("nas"));

        if (e == 'R')
        {
            await world.QuiesceAsync(world.Suspend());
        }

        await world.QuiesceAsync(Raise(world, e));

        Assert.Equal(MountState.Ready, world.State("nas"));
        Assert.Equal(1, world.Sent(Happened.MountSent, "nas"));
        world.AssertAtRest();
        await world.AssertQuietForTenMinutesAsync();
    }

    // ------------------------------------------------------------------------------------------

    private static async Task AssertOneLadderFromHereAsync(SupervisorWorld world)
    {
        var from = world.Sent(Happened.MountSent, "nas");
        var expected = 0;
        for (var at = 5; at <= 420; at += 5)
        {
            await world.PassAsync(TimeSpan.FromSeconds(5));
            expected += at is 5 or 20 or 50 or 110 or 410 ? 1 : 0;
            Assert.True(
                world.Sent(Happened.MountSent, "nas") - from == expected,
                world.Explain($"{world.Sent(Happened.MountSent, "nas") - from} attempts {at} s after the last event, expected {expected}"));
        }

        world.AssertRules();
    }

    private static Task Raise(SupervisorWorld world, char e) => e switch
    {
        'S' => world.Suspend(),
        'R' => world.Resume(),
        'N' => world.Supervisor.NetworkChangedAsync(),
        'L' => world.Edit("nas", h => h! with { Drive = h.Drive == "P:" ? "T:" : "P:" }),
        'F' or 'E' => world.Edit("nas", h => h! with { RemotePath = h.RemotePath + "/deeper" }),
        'C' => world.Edit("nas", h => h! with { DisplayName = "Files" }),
        'W' => world.Edit("media", h => h! with { RemotePath = h.RemotePath + "/deeper" }),
        '0' => world.Edit("nas", _ => TerminalOnly("nas")),
        '1' or 'A' => world.Edit("nas", _ => Nas),
        'D' => world.Edit("nas", _ => OnDemand("nas", "P:")),
        'X' => world.Edit("nas", _ => null),
        _ => throw new ArgumentOutOfRangeException(nameof(e)),
    };
}
