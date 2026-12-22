using Bosun.Configuration;
using Bosun.Rclone;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Support;

namespace Bosun.Tests.Supervisor;

/// <summary>
/// bs-nhvs: a change of <c>mount.mode</c> against every state a host can be in when the edit lands, and every mode
/// it can have been in. The expected end state, once the edit has been applied and the supervisor has run for ten
/// minutes in a healthy world, is worked out from the rules in docs/ARCHITECTURE.md section 4, not from the code:
/// <list type="bullet">
/// <item>to <c>none</c>: the host ends <c>Disabled</c>, and nothing is probed, mounted or retried for it again;</item>
/// <item>from <c>none</c>: the host is supervised again, as at startup;</item>
/// <item>persistent and on-demand: an on-demand host rests <c>Ready</c> unless the user mounts it, a persistent host
/// mounts itself; a live mount is kept through the flip (no drain), and a host waiting to retry, or draining for
/// another reason, carries on to its new tier's resting state.</item>
/// </list>
/// </summary>
public sealed class ModeEditMatrixTests
{
    private static readonly RcloneRcException Refused = new("mount/mount", 500, "rc call to 'mount/mount' failed: refused");

    public enum Situation
    {
        /// <summary>Up (persistent: mounted by the start; on-demand: mounted by a request).</summary>
        Mounted,
        /// <summary>Probed and reachable, not mounted (on-demand only).</summary>
        Ready,
        /// <summary>Disabled, waiting out a mount-retry pause after a failed mount.</summary>
        WaitingToRetry,
        /// <summary>Draining for another reason (a repair), the unmount not yet confirmed.</summary>
        Draining,
        /// <summary>Mode none: not supervised.</summary>
        NotSupervised,
    }

    public static TheoryData<Situation, MountMode, MountMode> Cases()
    {
        var data = new TheoryData<Situation, MountMode, MountMode>();
        foreach (var newMode in new[] { MountMode.Persistent, MountMode.OnDemand, MountMode.None })
        {
            foreach (var oldMode in new[] { MountMode.Persistent, MountMode.OnDemand })
            {
                data.Add(Situation.Mounted, oldMode, newMode);
                data.Add(Situation.WaitingToRetry, oldMode, newMode);
                data.Add(Situation.Draining, oldMode, newMode);
            }

            data.Add(Situation.Ready, MountMode.OnDemand, newMode);
            data.Add(Situation.NotSupervised, MountMode.None, newMode);
        }

        return data;
    }

    private static HostConfig Host(MountMode mode) => mode switch
    {
        MountMode.Persistent => HostFixtures.Persistent("prod", drive: "P:"),
        MountMode.OnDemand => HostFixtures.OnDemand("prod", drive: "P:"),
        _ => HostFixtures.None("prod"),
    };

    private static BosunConfig Config(HostConfig host) =>
        HostFixtures.Build(HostFixtures.Global(backoffSeconds: [5, 15, 30], suspendUnmountTimeoutSeconds: 3), host);

    private static MountState Expected(Situation situation, MountMode oldMode, MountMode newMode)
    {
        if (newMode == MountMode.None)
        {
            return MountState.Disabled;
        }

        if (situation == Situation.Mounted)
        {
            return MountState.Mounted; // a live mount is kept through the flip, in either direction
        }

        return newMode == MountMode.Persistent ? MountState.Mounted : MountState.Ready;
    }

    private static async Task<SupervisorHarness> ArrangeAsync(Situation situation, MountMode oldMode)
    {
        var h = new SupervisorHarness(Config(Host(oldMode)));
        switch (situation)
        {
            case Situation.Mounted:
                await h.StartAsync();
                if (oldMode == MountMode.OnDemand)
                {
                    await h.RunAsync(() => h.Supervisor.RequestMountAsync("prod"));
                }

                break;
            case Situation.Ready:
                await h.StartAsync();
                break;
            case Situation.WaitingToRetry:
                if (oldMode == MountMode.Persistent)
                {
                    h.Rclone.MakeMountFail("P:", Refused);
                    await h.StartAsync();
                }
                else
                {
                    await h.StartAsync();
                    h.Rclone.MakeMountFail("P:", Refused);
                    await h.RunAsync(() => h.Supervisor.RequestMountAsync("prod"));
                }

                break;
            case Situation.Draining:
                await h.StartAsync();
                if (oldMode == MountMode.OnDemand)
                {
                    await h.RunAsync(() => h.Supervisor.RequestMountAsync("prod"));
                }

                h.Rclone.ConfirmUnmountAfterCall("P:", int.MaxValue);
                await h.RunAsync(() => h.Supervisor.RepairAllAsync());
                break;
            default:
                await h.StartAsync();
                break;
        }

        Assert.Equal(
            situation switch
            {
                Situation.Mounted => MountState.Mounted,
                Situation.Ready => MountState.Ready,
                Situation.Draining => MountState.Draining,
                _ => MountState.Disabled,
            },
            h.Snapshot("prod").State);
        return h;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task An_edit_of_the_mode_ends_in_the_state_the_rules_give(Situation situation, MountMode oldMode, MountMode newMode)
    {
        var h = await ArrangeAsync(situation, oldMode);
        var shallowBefore = h.Probe.ShallowProbeCalls.Count;
        var mountsBefore = h.Rclone.MountCalls.Count;

        await h.RunAsync(() => h.Supervisor.ConfigChangedAsync(Config(Host(newMode))));

        // An unmount that was held open lets go once the edit is in (the drain it belongs to then ends).
        if (situation == Situation.Draining)
        {
            h.Rclone.SimulateMountLost("P:");
        }

        for (var i = 0; i < 20; i++)
        {
            await h.AdvanceAsync(TimeSpan.FromSeconds(30));
        }

        Assert.Equal(Expected(situation, oldMode, newMode), h.Snapshot("prod").State);

        if (newMode == MountMode.None)
        {
            // Off means off: nothing after the edit probes the host or mounts it (a live mount was unmounted
            // once, by the drain the edit began).
            Assert.Equal(mountsBefore, h.Rclone.MountCalls.Count);
            if (situation is Situation.WaitingToRetry or Situation.Ready or Situation.NotSupervised)
            {
                Assert.Equal(shallowBefore, h.Probe.ShallowProbeCalls.Count);
            }
        }
        else if (Expected(situation, oldMode, newMode) == MountState.Mounted && situation != Situation.Mounted)
        {
            Assert.Equal(mountsBefore + 1, h.Rclone.MountCalls.Count);
        }

        if (situation == Situation.Mounted && newMode != MountMode.None)
        {
            Assert.Equal(mountsBefore, h.Rclone.MountCalls.Count); // a live mount is kept through the flip
        }
    }
}
