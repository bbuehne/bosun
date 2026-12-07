using Bosun.Configuration;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Support;
using Microsoft.Extensions.Logging;

namespace Bosun.Tests.Supervisor.Independent.ReconcileWhileSuspended;

/// <summary>
/// ADR-023's amendment of 2026-12-06 (bs-bx06) and ARCHITECTURE §4 "Reconciliation": while the system is
/// suspended (from the suspend action until the resume) a reconciliation tick makes no rc call at all and
/// logs one Information line. Written from the ADR by the test author, not from the implementer's tests.
/// </summary>
/// <remarks>
/// Fakes and a fake clock only (<see cref="PreemptionHarness"/>): no real rclone, drive letter, host or
/// Terminal fragment. The reconciliation timer is the supervisor's own 30-second periodic timer, armed at
/// start; the clock is stepped one interval at a time and the channel pumped after each step, so every tick
/// in the window really runs.
/// </remarks>
public sealed class SuspendedTickMakesNoRcCallSpecTests
{
    private static readonly TimeSpan ReconciliationInterval = TimeSpan.FromSeconds(30);

    private static BosunConfig OnePersistent() =>
        HostFixtures.Build(HostFixtures.Global(), HostFixtures.Persistent("prod", drive: "P:"));

    /// <summary>
    /// <b>Protects:</b> the amendment's core rule: no <c>mount/listmounts</c> and no <c>core/version</c> from
    /// the reconciliation tick while suspended, across a window as long as the bug report's (15 minutes,
    /// 30 ticks, which made about 30 <c>mount/listmounts</c> calls before the fix).
    /// <b>Catches:</b> a reconciliation tick that keeps calling rclone through the suspended window (the
    /// bs-bx06 bug itself), and a skip that covers only the first tick after the suspend.
    /// </summary>
    [Fact]
    public async Task Thirty_ticks_while_suspended_make_no_listmounts_and_no_core_version()
    {
        var h = new PreemptionHarness(OnePersistent());
        await h.StartAsync();
        Assert.Equal(MountState.Mounted, h.State("prod"));
        await h.SuspendAsync();
        Assert.Equal(MountState.Disabled, h.State("prod"));

        var listMounts = h.RcloneFake.ListMountsCallCount;
        var versions = h.RcloneFake.GetVersionCallCount;

        for (var tick = 1; tick <= 30; tick++)
        {
            await h.AdvanceAsync(ReconciliationInterval);
            Assert.True(
                h.RcloneFake.ListMountsCallCount == listMounts,
                $"mount/listmounts was called while suspended, by tick {tick} " +
                $"({h.RcloneFake.ListMountsCallCount - listMounts} call(s))");
        }

        Assert.Equal(versions, h.RcloneFake.GetVersionCallCount);
    }

    /// <summary>
    /// <b>Protects:</b> "logs one Information line" per skipped tick, and only at Information.
    /// <b>Catches:</b> a skip that is silent (a person reading the log cannot tell the reconciliation from a
    /// dead timer), one that logs at Warning (30 warnings per 15 minutes asleep for a normal condition), or
    /// one that logs several lines per tick.
    /// </summary>
    /// <remarks>Matched on the word "reconciliation", the spec's own name for the tick; nothing else in this
    /// configuration runs on a timer while suspended (the only host is drained to <c>Disabled</c>).</remarks>
    [Fact]
    public async Task Each_skipped_tick_logs_exactly_one_information_line_and_no_warning()
    {
        var h = new PreemptionHarness(OnePersistent());
        await h.StartAsync();
        await h.SuspendAsync();
        var from = h.Log.Entries.Count;

        const int ticks = 6;
        for (var tick = 1; tick <= ticks; tick++)
        {
            await h.AdvanceAsync(ReconciliationInterval);
        }

        var window = h.Log.Entries.Skip(from).ToList();
        var reconciliationLines = window
            .Where(e => e.Message.Contains("reconciliation", StringComparison.OrdinalIgnoreCase))
            .ToList();

        Assert.True(
            reconciliationLines.Count == ticks,
            $"expected {ticks} reconciliation line(s), one per skipped tick, saw {reconciliationLines.Count}:" +
            Environment.NewLine + string.Join(Environment.NewLine, reconciliationLines.Select(e => $"  {e.Level}: {e.Message}")));
        Assert.All(reconciliationLines, e => Assert.Equal(LogLevel.Information, e.Level));
        Assert.DoesNotContain(window, e => e.Level >= LogLevel.Warning);
    }

    /// <summary>
    /// <b>Protects:</b> the window the amendment was written for: the machine has woken, the reconciliation
    /// timer fires, and its tick is queued on the channel AHEAD of the resume. The system is still suspended
    /// when that tick runs ("until the resume"), so it must make no call, and the resume's own first call
    /// (<c>core/version</c>, ADR-017's gate) is the first rc traffic after waking.
    /// <b>Catches:</b> a tick that runs a <c>mount/listmounts</c> in front of the resume (into a stuck rcd that
    /// is up to its 10-second call timeout, delaying every remount), e.g. because the skip is keyed on
    /// something the resume clears from the caller's thread before its action is dequeued.
    /// </summary>
    [Fact]
    public async Task A_tick_queued_ahead_of_the_resume_makes_no_call_before_the_resume_runs()
    {
        var h = new PreemptionHarness(HostFixtures.Build(
            HostFixtures.Global(), HostFixtures.OnDemand("od", drive: "Q:")));
        await h.StartAsync();
        await h.SuspendAsync();
        var listMounts = h.RcloneFake.ListMountsCallCount;
        var versions = h.RcloneFake.GetVersionCallCount;

        // Woken: the timer fires and queues its tick; the resume is queued behind it.
        h.FireTimers(ReconciliationInterval);
        var heldVersion = h.Rclone.HoldNextGetVersion();
        var resume = h.Supervisor.ResumeAsync();
        var pump = h.Pump();

        // The resume has reached its first call, so the tick ahead of it has finished.
        await heldVersion.Entered.WaitAsync(PreemptionHarness.Guard);
        Assert.Equal(listMounts, h.RcloneFake.ListMountsCallCount);
        Assert.Equal(versions, h.RcloneFake.GetVersionCallCount);

        heldVersion.Release();
        await pump;
        await h.Pump();
        await resume.WaitAsync(PreemptionHarness.Guard);
    }
}
