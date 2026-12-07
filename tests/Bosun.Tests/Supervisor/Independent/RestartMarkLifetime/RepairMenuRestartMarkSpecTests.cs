using Bosun.Repair;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Support;
using static Bosun.Tests.Supervisor.Independent.RestartMarkLifetime.RestartMarkSupport;

namespace Bosun.Tests.Supervisor.Independent.RestartMarkLifetime;

/// <summary>
/// bs-zhj1, the Repair menu's Restart rclone end to end: a real <see cref="RepairCommands"/> over a real
/// <see cref="MountSupervisor"/>. <c>RepairCommands</c> opens the mark just before the restart and closes it
/// when the restart returns, however it ends (ARCHITECTURE "Tray notifications"); the mark is held for the
/// whole restart, then until the first completed post-restart reconciliation or 2 minutes after the restart
/// finished, whichever is first.
/// </summary>
/// <remarks>
/// Written from the spec by the test author, independently of the implementer's tests (which check the call
/// order against a fake supervisor). Here the outcome is what the tray would show. Fakes and a fake clock only:
/// the restarter starts no process and the prompt shows no dialog.
/// </remarks>
public sealed class RepairMenuRestartMarkSpecTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private sealed class Rig
    {
        public Rig()
        {
            Harness = new SupervisorHarness(HostFixtures.Build(HostFixtures.Global(), HostFixtures.Persistent("prod", drive: "P:")));
            Commands = new RepairCommands(Harness.Supervisor, () => MenuRestarter, () => null, Prompt, Harness.Time);
        }

        public SupervisorHarness Harness { get; }

        /// <summary>The restarter the Repair menu uses; separate from the supervisor's automatic one.</summary>
        public FakeRcloneRestarter MenuRestarter { get; } = new();

        public ConfirmingPrompt Prompt { get; } = new();

        public RepairCommands Commands { get; }

        public List<MountTransitionEntry> ProdDrains => DrainsFromMounted(Harness.Supervisor, "prod");

        public async Task StartAsync()
        {
            await Harness.StartAsync();
            Assert.Equal(MountState.Mounted, Harness.Snapshot("prod").State);
        }

        /// <summary>A fresh rcd lists nothing; the healthy report reconciles.</summary>
        public async Task LoseProdAndReconcileAfterRestartAsync()
        {
            Harness.Rclone.SimulateMountLost("P:");
            await Harness.RunAsync(() => Harness.Supervisor.OnRcloneRestartedAsync());
        }

        public async Task WaitForProdRemountedAsync()
        {
            for (var i = 0; i < 60 && Harness.Snapshot("prod").State != MountState.Mounted; i++)
            {
                await Harness.AdvanceAsync(TimeSpan.FromSeconds(1));
            }

            Assert.Equal(MountState.Mounted, Harness.Snapshot("prod").State);
        }
    }

    private static TaskCompletionSource<bool> NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary><b>Protects:</b> bs-zhj1's headline: a Restart rclone that takes longer than the lifetime still
    /// drops its drives silently. <b>Catches:</b> the mark expiring a fixed 2 minutes after the request (the
    /// original bug), or <c>RepairCommands</c> closing the mark before the restart has returned.</summary>
    [Fact]
    public async Task A_Restart_rclone_slower_than_the_lifetime_still_drops_the_drive_silently()
    {
        var rig = new Rig();
        await rig.StartAsync();
        rig.MenuRestarter.Gate = NewGate();
        var command = rig.Commands.RestartRcloneAsync();
        await rig.MenuRestarter.Started;

        await rig.Harness.AdvanceAsync(Lifetime * 3);
        await rig.LoseProdAndReconcileAfterRestartAsync();

        AssertSilentRepair(Assert.Single(rig.ProdDrains), "drive dropped by a slow Restart rclone");
        rig.MenuRestarter.Gate.SetResult(true);
        await command.WaitAsync(Guard);
    }

    /// <summary><b>Protects:</b> the Repair menu closes the mark even when the restart throws. <b>Catches:</b>
    /// <c>NoteRcloneRestartFinished</c> outside a <c>finally</c>, so a restart that throws leaves the mark open
    /// forever and every later rcd crash is silent.</summary>
    [Fact]
    public async Task A_Restart_rclone_that_throws_still_closes_the_mark()
    {
        var rig = new Rig();
        await rig.StartAsync();
        rig.MenuRestarter.Throws = new InvalidOperationException("the port is held");

        await rig.Commands.RestartRcloneAsync().WaitAsync(Guard); // never throws; it shows the error
        Assert.Equal(1, rig.MenuRestarter.Calls);
        Assert.Single(rig.Prompt.Errors);

        await rig.Harness.AdvanceAsync(Lifetime + TimeSpan.FromSeconds(1));
        Assert.Empty(rig.ProdDrains);
        await rig.LoseProdAndReconcileAfterRestartAsync(); // a later, unrelated rcd crash

        AssertToastingAutomatic(Assert.Single(rig.ProdDrains), "crash after a failed Restart rclone's lifetime");
    }

    /// <summary><b>Protects:</b> the Repair menu closes the mark when the restart returns not healthy.
    /// <b>Catches:</b> the close placed on the healthy branch only, so a restart that never became healthy
    /// mutes every later crash.</summary>
    [Fact]
    public async Task A_Restart_rclone_that_returns_not_healthy_still_closes_the_mark()
    {
        var rig = new Rig();
        await rig.StartAsync();
        rig.MenuRestarter.Gate = NewGate();
        rig.MenuRestarter.Gate.SetResult(false);

        await rig.Commands.RestartRcloneAsync().WaitAsync(Guard);
        Assert.Equal(1, rig.MenuRestarter.Calls);

        await rig.Harness.AdvanceAsync(Lifetime + TimeSpan.FromSeconds(1));
        Assert.Empty(rig.ProdDrains);
        await rig.LoseProdAndReconcileAfterRestartAsync();

        AssertToastingAutomatic(Assert.Single(rig.ProdDrains), "crash after an unhealthy Restart rclone's lifetime");
    }

    /// <summary><b>Protects:</b> the first completed post-restart reconciliation consumes the mark at any time,
    /// including while the restart is still running (a real restart reports Healthy before it returns).
    /// <b>Catches:</b> "a restart is in flight" treated as "the mark is held" regardless of consumption, so a
    /// real crash after the healthy reconciliation but before <c>RestartAsync</c> returns is silent.</summary>
    [Fact]
    public async Task The_healthy_reconciliation_consumes_the_mark_even_while_the_restart_is_still_running()
    {
        var rig = new Rig();
        await rig.StartAsync();
        rig.MenuRestarter.Gate = NewGate();
        var command = rig.Commands.RestartRcloneAsync();
        await rig.MenuRestarter.Started;
        await rig.LoseProdAndReconcileAfterRestartAsync(); // the restart's own drop: consumes the mark
        AssertSilentRepair(Assert.Single(rig.ProdDrains), "the restart's own drop");
        await rig.WaitForProdRemountedAsync();

        await rig.LoseProdAndReconcileAfterRestartAsync(); // a real crash; the restart has still not returned

        var drains = rig.ProdDrains;
        Assert.Equal(2, drains.Count);
        AssertToastingAutomatic(drains[1], "a crash after the mark was consumed");
        rig.MenuRestarter.Gate.SetResult(true);
        await command.WaitAsync(Guard);
    }

    /// <summary><b>Protects:</b> a Restart rclone that returns after its healthy reconciliation consumed the mark
    /// does not reopen it. <b>Catches:</b> the finish starting a fresh 2-minute expiry on a consumed mark, so a
    /// real crash just after a successful Restart rclone is silent.</summary>
    [Fact]
    public async Task A_Restart_rclone_returning_after_its_reconciliation_does_not_reopen_the_mark()
    {
        var rig = new Rig();
        await rig.StartAsync();
        rig.MenuRestarter.Gate = NewGate();
        var command = rig.Commands.RestartRcloneAsync();
        await rig.MenuRestarter.Started;
        await rig.LoseProdAndReconcileAfterRestartAsync();
        AssertSilentRepair(Assert.Single(rig.ProdDrains), "the restart's own drop");
        await rig.WaitForProdRemountedAsync();

        rig.MenuRestarter.Gate.SetResult(true);
        await command.WaitAsync(Guard);
        await rig.LoseProdAndReconcileAfterRestartAsync(); // a real crash, moments after the restart returned

        var drains = rig.ProdDrains;
        Assert.Equal(2, drains.Count);
        AssertToastingAutomatic(drains[1], "a crash after the mark was consumed and the restart returned");
    }
}
