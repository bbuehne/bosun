using Bosun.Repair;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Independent.StuckMountCalls;
using Bosun.Tests.Supervisor.Support;
using static Bosun.Tests.Supervisor.Independent.RestartMarkLifetime.RestartMarkSupport;

namespace Bosun.Tests.Supervisor.Independent.RestartMarkLifetime;

/// <summary>
/// bs-zhj1: with two restarts in flight, the mark's expiry starts only when the LAST one finishes
/// (<c>IMountSupervisor.NoteRcloneRestartFinished</c>: "unless ... another restart is still running"). These
/// mix the two kinds the spec says share the one mark: the Repair menu's Restart rclone and Bosun's own
/// automatic restart (bs-92d).
/// </summary>
/// <remarks>
/// Written from the spec by the test author. A real <see cref="MountSupervisor"/> on the bs-92d rig's fakes, a
/// real <see cref="RepairCommands"/> over it with its own fake restarter, and a fake clock. No real rclone,
/// process, dialog or drive letter.
/// </remarks>
public sealed class OverlappingRestartsMarkSpecTests
{
    private static async Task<StuckMountCallsRig> StartedRigAsync()
    {
        var rig = new StuckMountCallsRig(HostFixtures.Persistent("prod", drive: "P:"));
        await rig.StartAsync();
        Assert.Equal(MountState.Mounted, rig.State("prod"));
        return rig;
    }

    private static async Task TriggerStuckMountCallsRestartAsync(StuckMountCallsRig rig)
    {
        rig.Rclone.Mode = ListMountsMode.Timeout;
        await rig.StepToTickAsync(3);
        rig.AssertRequests(1, "bs-92d threshold");
        rig.Rclone.Mode = ListMountsMode.Answer;
    }

    private static async Task LoseProdAndReconcileAfterRestartAsync(StuckMountCallsRig rig)
    {
        rig.Inner.SimulateMountLost("P:");
        await rig.RunAsync(() => rig.Supervisor.OnRcloneRestartedAsync());
    }

    /// <summary><b>Protects:</b> a user restart that finishes while Bosun's own restart is still running does
    /// not start the expiry. <b>Catches:</b> the automatic restart holding the mark without being counted as a
    /// restart in flight, so the user's finish starts the 2 minutes and the still-running automatic restart's
    /// dropped drive toasts.</summary>
    [Fact]
    public async Task A_user_restart_finishing_during_an_automatic_restart_does_not_start_the_expiry()
    {
        var rig = await StartedRigAsync();
        var automatic = rig.Restarter.HoldNextCall();
        await TriggerStuckMountCallsRestartAsync(rig);
        rig.Supervisor.NoteUserRequestedRcloneRestart();
        rig.Supervisor.NoteRcloneRestartFinished(); // the user's restart came and went

        await rig.StepAsync(Lifetime * 2);
        Assert.False(automatic.Task.IsCompleted);
        Assert.Empty(DrainsFromMounted(rig.Supervisor, "prod"));
        await LoseProdAndReconcileAfterRestartAsync(rig);

        AssertSilentRepair(Assert.Single(DrainsFromMounted(rig.Supervisor, "prod")), "the automatic restart is still running");
        automatic.SetResult(true);
        await rig.SettleRestartAsync();
    }

    /// <summary><b>Protects:</b> when the last of two overlapping restarts (here Bosun's own) finishes, the
    /// expiry does start. <b>Catches:</b> the automatic restart's finish lost when another restart overlapped
    /// it, leaving the mark open forever, so a crash long after both restarts is silent.</summary>
    [Fact]
    public async Task The_expiry_starts_when_the_last_overlapping_restart_finishes()
    {
        var rig = await StartedRigAsync();
        var automatic = rig.Restarter.HoldNextCall();
        await TriggerStuckMountCallsRestartAsync(rig);
        rig.Supervisor.NoteUserRequestedRcloneRestart();
        rig.Supervisor.NoteRcloneRestartFinished();
        await rig.StepAsync(Lifetime * 2);

        automatic.SetResult(true);
        await rig.SettleRestartAsync();
        await rig.StepAsync(Lifetime + TimeSpan.FromSeconds(1));
        Assert.Empty(DrainsFromMounted(rig.Supervisor, "prod"));
        await LoseProdAndReconcileAfterRestartAsync(rig);

        AssertToastingAutomatic(Assert.Single(DrainsFromMounted(rig.Supervisor, "prod")), "crash after both restarts' lifetime");
    }

    /// <summary><b>Protects:</b> an automatic restart that finishes while the user's Repair-menu Restart rclone
    /// is still running does not start the expiry. <b>Catches:</b> the automatic path closing the mark
    /// unconditionally (writing the expiry without regard to other restarts in flight), so the user's slow
    /// restart's dropped drive toasts.</summary>
    [Fact]
    public async Task An_automatic_restart_finishing_during_a_Repair_menu_restart_does_not_start_the_expiry()
    {
        var rig = await StartedRigAsync();
        var menuRestarter = new FakeRcloneRestarter
        {
            Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var commands = new RepairCommands(rig.Supervisor, () => menuRestarter, () => null, new ConfirmingPrompt(), rig.Time);
        var menu = commands.RestartRcloneAsync();
        await menuRestarter.Started;

        rig.Restarter.NextCallReturns(true);
        await TriggerStuckMountCallsRestartAsync(rig); // Bosun's own restart returns at once
        await rig.StepAsync(Lifetime * 2);
        Assert.Empty(DrainsFromMounted(rig.Supervisor, "prod"));
        await LoseProdAndReconcileAfterRestartAsync(rig);

        AssertSilentRepair(Assert.Single(DrainsFromMounted(rig.Supervisor, "prod")), "the user's restart is still running");
        menuRestarter.Gate.SetResult(true);
        await menu.WaitAsync(StuckMountCallsRig.Guard);
    }
}
