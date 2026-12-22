using Bosun.Hosting;
using static Bosun.Tests.Hosting.Independent.RemoteProvisioning.Machine;

namespace Bosun.Tests.Hosting.Independent.RemoteProvisioning;

/// <summary>
/// bs-dh6n, R1 to R3 at the ledger: whatever became of an older write (overtaken, timed out, sent to a process
/// that died), the ledger never says a remote holds a definition it does not hold, and the host is confirmed in
/// the end with nobody doing anything. <see cref="ProvisioningBench.AssertTruthful"/> checks the first half after
/// every step.
/// </summary>
[Collection(RemoteProvisioningCollection.Name)]
public sealed class LateWriteSpecTests
{
    private static readonly TimeSpan LongerThanTheWindowAndTheLadder = TimeSpan.FromMinutes(6);

    [Fact]
    public async Task A_write_that_lands_after_the_newer_one_never_leaves_the_old_address_confirmed()
    {
        using var bench = await new ProvisioningBench(Persistent("nas", "P:")).ProvisionedAsync();
        var toB = bench.Gates.Arm("create:nas");
        bench.Move("nas", "b");
        await bench.HeldAsync(toB);

        bench.Move("nas", "c");
        await bench.UntilAsync(() => bench.Rcd.Remote("nas") == bench.Host("nas").At, "c is written");
        await bench.UntilAsync(() => bench.Coordinator.WhenIdleAsync().IsCompleted, "the pass that wrote c ends");
        toB.Release();

        await bench.AdvanceAsync(LongerThanTheWindowAndTheLadder);
        Assert.True(bench.IsConfirmed("nas"), bench.Explain("not confirmed in the end"));
    }

    [Fact]
    public async Task An_older_write_that_lands_while_the_newer_calls_answer_is_on_its_way_is_noticed()
    {
        // The remote is at a. An edit to b is sent and rcd is slow with it; the user changes their mind, back to
        // a. The new call reads the remote, which still says a, so it writes nothing; before its answer is in,
        // the write to b lands. The answer describes a remote that is no longer there.
        using var bench = await new ProvisioningBench(Persistent("nas", "P:")).ProvisionedAsync();
        var toB = bench.Gates.Arm("create:nas");
        bench.Move("nas", "b");
        await bench.HeldAsync(toB);

        var readBack = bench.Gates.Arm("answer:get:nas");
        bench.Move("nas", "a");
        await bench.HeldAsync(readBack);
        toB.Release();
        await bench.UntilAsync(() => bench.Rcd.Remote("nas")!.Hostname == "nas.b.example.com", "b lands");
        await bench.QuietAsync();
        readBack.Release();

        await bench.QuietAsync();
        await bench.AdvanceAsync(LongerThanTheWindowAndTheLadder);
        Assert.True(bench.IsConfirmed("nas"), bench.Explain("not confirmed in the end"));
    }

    [Fact]
    public async Task An_older_write_that_lands_between_the_newer_write_and_its_answer_is_noticed()
    {
        // The same with two writes: c is applied, then the older b is, then c's answer arrives.
        using var bench = await new ProvisioningBench(Persistent("nas", "P:")).ProvisionedAsync();
        var toB = bench.Gates.Arm("create:nas");
        bench.Move("nas", "b");
        await bench.HeldAsync(toB);

        var answer = bench.Gates.Arm("answer:create:nas");
        bench.Move("nas", "c");
        await bench.HeldAsync(answer);
        toB.Release();
        await bench.UntilAsync(() => bench.Rcd.Remote("nas")!.Hostname == "nas.b.example.com", "b lands");
        await bench.QuietAsync();
        answer.Release();

        await bench.QuietAsync();
        await bench.AdvanceAsync(LongerThanTheWindowAndTheLadder);
        Assert.True(bench.IsConfirmed("nas"), bench.Explain("not confirmed in the end"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(6)]
    [InlineData(16)]
    [InlineData(29)]
    public async Task A_write_that_timed_out_and_lands_later_never_leaves_the_old_address_confirmed(int secondsAfterTheTimeout)
    {
        using var bench = await new ProvisioningBench(Persistent("nas", "P:")).ProvisionedAsync();
        var toB = bench.Gates.Arm("create:nas");
        bench.Move("nas", "b");
        await bench.HeldAsync(toB);
        await bench.AdvanceAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(toB.CallerGaveUpAt);

        bench.Move("nas", "c");
        await bench.QuietAsync();
        await bench.AdvanceAsync(TimeSpan.FromSeconds(secondsAfterTheTimeout));
        Assert.True(bench.Shown.ContainsKey("nas"), bench.Explain("nothing says why nas is not mounted"));
        toB.Release();

        await bench.AdvanceAsync(LongerThanTheWindowAndTheLadder);
        Assert.True(bench.IsConfirmed("nas"), bench.Explain("not confirmed in the end"));
        Assert.Empty(bench.Shown);
    }

    [Fact]
    public async Task A_superseded_write_that_then_times_out_and_lands_never_leaves_the_old_address_confirmed()
    {
        // Overtaken first, timed out second: nobody is waiting for the call when its outcome becomes unknown.
        using var bench = await new ProvisioningBench(Persistent("nas", "P:")).ProvisionedAsync();
        var toB = bench.Gates.Arm("create:nas");
        bench.Move("nas", "b");
        await bench.HeldAsync(toB);
        bench.Move("nas", "c");
        await bench.UntilAsync(() => bench.Rcd.Remote("nas") == bench.Host("nas").At, "c is written");

        await bench.AdvanceAsync(TimeSpan.FromSeconds(25));
        toB.Release();

        await bench.AdvanceAsync(LongerThanTheWindowAndTheLadder);
        Assert.True(bench.IsConfirmed("nas"), bench.Explain("not confirmed in the end"));
    }

    [Fact]
    public async Task A_new_rcd_that_read_the_old_address_from_its_file_is_not_vouched_for()
    {
        using var bench = await new ProvisioningBench(Persistent("nas", "P:")).ProvisionedAsync();
        bench.Rcd.Reject("nas", "disk full");
        bench.Move("nas", "b");
        await bench.QuietAsync();
        bench.RcdDies();
        await bench.QuietAsync();
        bench.RcdComesBack();
        await bench.QuietAsync();

        Assert.Equal("nas.a.example.com", bench.Rcd.Remote("nas")!.Hostname);
        Assert.False(bench.IsConfirmed("nas"));
        Assert.Contains("disk full", bench.Shown["nas"], StringComparison.Ordinal);

        bench.Rcd.Accept("nas");
        await bench.AdvanceAsync(LongerThanTheWindowAndTheLadder);
        Assert.True(bench.IsConfirmed("nas"), bench.Explain("not confirmed in the end"));
    }

    [Fact]
    public async Task A_call_begun_before_an_rcd_restart_that_reaches_the_new_rcd_is_noticed()
    {
        // One provisioning call is two requests. An edit is saved while rclone is down, so its first request is
        // still trying to connect when the new process starts listening, and the second goes to the new process.
        // "A restart ends every request the old process held" is true and does not cover it.
        using var bench = await new ProvisioningBench(Persistent("nas", "P:")).ProvisionedAsync();
        bench.RcdDies();
        await bench.QuietAsync();
        var toB = bench.Gates.Arm("connect:get:nas");
        bench.Move("nas", "b");
        await bench.HeldAsync(toB);

        bench.RcdComesBack();
        bench.Move("nas", "c");
        await bench.UntilAsync(() => bench.Rcd.Remote("nas") == bench.Host("nas").At, "c is written");
        await bench.UntilAsync(() => bench.Coordinator.WhenIdleAsync().IsCompleted, "the pass that wrote c ends");
        toB.Release();
        await bench.QuietAsync();

        await bench.AdvanceAsync(LongerThanTheWindowAndTheLadder);
        Assert.True(bench.IsConfirmed("nas"), bench.Explain("not confirmed in the end"));
    }

    [Fact]
    public async Task A_host_removed_and_added_again_elsewhere_is_not_confirmed_over_its_old_write()
    {
        var media = Persistent("media", "Q:");
        using var bench = await new ProvisioningBench(Persistent("nas", "P:"), media).ProvisionedAsync();
        var toB = bench.Gates.Arm("create:nas");
        bench.Move("nas", "b");
        await bench.HeldAsync(toB);

        bench.Publish(media);
        await bench.QuietAsync();
        bench.Publish(media, Persistent("nas", "P:", "c"));
        await bench.UntilAsync(() => bench.Rcd.Remote("nas") == bench.Host("nas").At, "c is written");
        await bench.UntilAsync(() => bench.Coordinator.WhenIdleAsync().IsCompleted, "the pass that wrote c ends");
        toB.Release();

        await bench.AdvanceAsync(LongerThanTheWindowAndTheLadder);
        Assert.True(bench.IsConfirmed("nas"), bench.Explain("not confirmed in the end"));
        Assert.True(bench.IsConfirmed("media"));
    }

    // ---- R5 at the provisioning path ------------------------------------------------------

    [Fact]
    public async Task A_failing_hosts_retry_does_not_wait_for_another_hosts_slow_call()
    {
        // media's call is answered after 9 s, inside its timeout. nas failed at once and is due again on the
        // ladder's first step, 5 s.
        using var bench = new ProvisioningBench(Persistent("nas", "P:"), Persistent("media", "Q:"));
        bench.Rcd.Reject("nas", "busy");
        var slow = bench.Gates.Arm("get:media");
        bench.Coordinator.Request(ProvisioningScope.Everything);
        await bench.HeldAsync(slow);
        await bench.QuietAsync();
        Assert.True(bench.Shown.ContainsKey("nas"));

        bench.Rcd.Accept("nas");
        await bench.AdvanceAsync(TimeSpan.FromSeconds(6));
        Assert.True(slow.CallerGaveUpAt is null && bench.Gates.Held.Count == 1, "media is still on its first call");
        Assert.True(bench.IsConfirmed("nas"), bench.Explain("nas was not retried after 5 s"));
    }

    [Fact]
    public async Task Failures_are_retried_on_the_ladder_and_no_oftener()
    {
        using var bench = new ProvisioningBench(Persistent("nas", "P:"), Persistent("media", "Q:"));
        bench.Rcd.Reject("nas", "busy");
        bench.Coordinator.Request(ProvisioningScope.Everything);
        await bench.QuietAsync();
        Assert.Equal(1, bench.Rcd.Count("create:nas"));

        // backoff_seconds = 5, 15, 30, 60, 300, then 300 for ever.
        var attempts = 1;
        foreach (var rung in new[] { 5, 15, 30, 60, 300, 300, 300 })
        {
            await bench.AdvanceAsync(TimeSpan.FromSeconds(rung - 1));
            Assert.Equal(attempts, bench.Rcd.Count("create:nas"));
            await bench.AdvanceAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(++attempts, bench.Rcd.Count("create:nas"));
        }

        Assert.Equal(1, bench.Rcd.Count("get:media"));

        // A resume is a reason to try now, and to start the ladder again.
        bench.Rcd.Accept("nas");
        bench.Coordinator.Request(ProvisioningScope.WhatIsMissing);
        await bench.QuietAsync();
        Assert.True(bench.IsConfirmed("nas"));
        Assert.Empty(bench.Shown);
        Assert.Equal(1, bench.Rcd.Count("get:media"));
    }

    [Fact]
    public async Task An_abandoned_call_that_returns_has_the_remote_checked_at_once_and_not_on_the_ladder()
    {
        // ARCHITECTURE section 3: "an abandoned call that returns triggers a read-back pass". No time passes here.
        using var bench = await new ProvisioningBench(Persistent("nas", "P:")).ProvisionedAsync();
        var toB = bench.Gates.Arm("create:nas");
        bench.Move("nas", "b");
        await bench.HeldAsync(toB);
        bench.Move("nas", "c");
        await bench.UntilAsync(() => bench.Rcd.Remote("nas") == bench.Host("nas").At, "c is written");
        await bench.UntilAsync(() => bench.Coordinator.WhenIdleAsync().IsCompleted, "the pass that wrote c ends");
        Assert.False(bench.IsConfirmed("nas"));

        toB.Release();
        await bench.QuietAsync();
        Assert.True(bench.IsConfirmed("nas"), bench.Explain("the return of the older call asked for nothing"));
    }

    [Fact]
    public async Task A_confirmation_does_not_outlive_the_rcd_it_was_about()
    {
        // R2: the new process's file lost the last write, and the read that would show it is slow.
        using var bench = await new ProvisioningBench(Persistent("nas", "P:")).ProvisionedAsync();
        var old = bench.Host("nas").At;
        bench.Move("nas", "b");
        await bench.QuietAsync();
        Assert.True(bench.IsConfirmed("nas"));

        bench.RcdDies();
        bench.Rcd.WriteFile("nas", old);
        var read = bench.Gates.Arm("get:nas");
        bench.RcdComesBack();
        await bench.HeldAsync(read);
        Assert.False(bench.IsConfirmed("nas"), bench.Explain("still vouched for by what the old process held"));

        read.Release();
        await bench.QuietAsync();
        Assert.True(bench.IsConfirmed("nas"));
    }

    // ---- every order ----------------------------------------------------------------------

    public static TheoryData<int> SeedBlocks => [.. Enumerable.Range(0, 20)];

    /// <summary>Twenty sequences for each block: edits, held and released requests, answers in any order,
    /// timeouts, refusals, a dying and returning rcd. Seeded, so a failure names its seed and replays.</summary>
    [Theory]
    [MemberData(nameof(SeedBlocks))]
    public async Task In_any_order_the_ledger_is_truthful_and_ends_confirmed(int block)
    {
        for (var seed = (block * 20) + 1; seed <= (block + 1) * 20; seed++)
        {
            var random = new Random(seed);
            using var bench = await new ProvisioningBench(Persistent("nas", "P:"), Persistent("media", "Q:")).ProvisionedAsync();
            bench.Rcd.Say($"SEED {seed}");
            for (var step = 0; step < 25; step++)
            {
                await StepAsync(bench, random);
                await bench.QuietAsync();
            }

            bench.Rcd.Say("everything mended");
            bench.Rcd.AcceptAll();
            await bench.ReleaseAllAsync();
            if (!bench.Healthy)
            {
                bench.RcdComesBack();
            }

            await bench.QuietAsync();
            await bench.AdvanceAsync(TimeSpan.FromMinutes(11), TimeSpan.FromSeconds(5));
            Assert.True(bench.Machines.All(m => bench.IsConfirmed(m.Key)), bench.Explain($"seed {seed}: not confirmed in the end"));
            Assert.True(bench.Shown.Count == 0, bench.Explain($"seed {seed}: still shown as failed"));

            // And then nothing more: a confirmed host is not asked about again.
            var calls = bench.Rcd.Total;
            await bench.AdvanceAsync(TimeSpan.FromHours(1), TimeSpan.FromMinutes(1));
            Assert.True(bench.Rcd.Total == calls, bench.Explain($"seed {seed}: still calling rcd with nothing to do"));
        }
    }

    private static async Task StepAsync(ProvisioningBench bench, Random random)
    {
        var key = random.Next(4) == 0 ? "media" : "nas";
        switch (random.Next(12))
        {
            case 0 or 1 or 2:
                bench.Move(key, "abc"[random.Next(3)].ToString());
                break;
            case 3 or 4 or 5:
                var point = new[] { "", "", "answer:", "connect:" }[random.Next(4)] + new[] { "get:", "create:", "create:" }[random.Next(3)] + key;
                bench.Rcd.Say($"hold the next {point}");
                bench.Gates.Arm(point);
                break;
            case 6 or 7 when bench.Gates.Held.Count > 0:
                var held = bench.Gates.Held[random.Next(bench.Gates.Held.Count)];
                bench.Rcd.Say($"release {held.Point}");
                held.Release();
                break;
            case 8:
                var seconds = new[] { 1, 4, 11, 31 }[random.Next(4)];
                bench.Rcd.Say($"{seconds} s pass");
                await bench.AdvanceAsync(TimeSpan.FromSeconds(seconds));
                break;
            case 9 when random.Next(2) == 0:
                bench.Rcd.Reject(key, "scripted refusal");
                break;
            case 9:
                bench.Rcd.Accept(key);
                break;
            case 10 when bench.Healthy:
                bench.RcdDies();
                break;
            case 10:
                bench.RcdComesBack();
                break;
            case 11:
                bench.Coordinator.Request(ProvisioningScope.WhatIsMissing);
                break;
        }
    }
}
