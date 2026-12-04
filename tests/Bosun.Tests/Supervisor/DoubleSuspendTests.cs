using Bosun.Configuration;
using Bosun.Supervisor;
using Bosun.SystemEventIntegration;
using Bosun.Tests.Configuration.Fakes;
using Bosun.Tests.SessionMonitor.Fakes;
using Bosun.Tests.Supervisor.Support;
using Bosun.Tests.SystemEventIntegration.Fakes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bosun.Tests.Supervisor;

/// <summary>
/// bs-4gv. A wake that sends only <c>PBT_APMRESUMEAUTOMATIC</c> must bring the supervisor out of its
/// suspended state and re-probe, and a second Suspend arriving while the system is already suspended
/// must change nothing (acceptance items 2 and 3). The real <see cref="MountSupervisor"/> runs on its
/// fakes and fake clock; the wake is driven through <see cref="Win32SystemEventSource"/> and
/// <see cref="SystemEventSupervisorAdapter"/> with the spy registrar, so no real power state, mount
/// or notification registration is involved.
/// </summary>
public sealed class DoubleSuspendTests
{
    private static BosunConfig Config() =>
        HostFixtures.Build(
            HostFixtures.Global(suspendUnmountTimeoutSeconds: 3),
            HostFixtures.Persistent("prod", probeIntervalSeconds: 60, drive: "P:"),
            HostFixtures.OnDemand("archive", drive: "Q:"));

    private static async Task<PreemptionHarness> MountedAsync()
    {
        var h = new PreemptionHarness(Config());
        await h.StartAsync();
        await h.RunAsync(() => h.Supervisor.RequestMountAsync("archive"));
        Assert.Equal(MountState.Mounted, h.State("prod"));
        Assert.Equal(MountState.Mounted, h.State("archive"));
        return h;
    }

    /// <summary><b>Protects:</b> acceptance item 2. A wake reported only by the automatic-resume
    /// notification ends the suspended state and remounts what was up.
    /// <b>Catches:</b> an automatic resume that never reaches <c>ResumeAsync</c>: both hosts would stay
    /// <c>Disabled</c>.</summary>
    [Fact]
    public async Task An_automatic_wake_alone_leaves_the_suspended_state_and_re_probes_and_remounts()
    {
        var h = await MountedAsync();
        await h.SuspendAsync();
        Assert.Equal(MountState.Disabled, h.State("prod"));
        Assert.Equal(MountState.Disabled, h.State("archive"));
        var shallowBefore = h.Probe.ShallowProbeCalls.Count;
        var mountsBefore = h.RcloneFake.MountCalls.Count;

        var registrar = new FakeSystemEventRegistrar();
        using var source = new Win32SystemEventSource(
            registrar, h.Time, TimeSpan.FromMilliseconds(750), NullLogger<Win32SystemEventSource>.Instance);
        using var adapter = new SystemEventSupervisorAdapter(
            source,
            h.Supervisor,
            new FakeHostConfigStore(Config()),
            h.Time,
            NullLogger<SystemEventSupervisorAdapter>.Instance);
        source.Start();

        registrar.RaisePowerBroadcast(Win32SystemEventSource.PbtApmResumeAutomatic);
        await h.Pump();

        Assert.True(h.Probe.ShallowProbeCalls.Count > shallowBefore, "the resume must re-probe (I8)");
        Assert.Equal(MountState.Mounted, h.State("prod"));
        Assert.Equal(MountState.Mounted, h.State("archive"));
        Assert.Equal(mountsBefore + 2, h.RcloneFake.MountCalls.Count);
    }

    /// <summary><b>Protects:</b> acceptance item 3. Two Suspends in a row, then one Resume: nothing
    /// mounts while suspended, the unmounts are not repeated, and the one Resume restores both hosts
    /// once each.
    /// <b>Catches:</b> a second suspend that clears the remount record, mounts something, or leaves the
    /// supervisor unable to resume.</summary>
    [Fact]
    public async Task A_second_Suspend_while_already_suspended_is_harmless()
    {
        var h = await MountedAsync();
        await h.SuspendAsync();
        var mounts = h.RcloneFake.MountCalls.Count;
        var unmounts = h.RcloneFake.UnmountCalls.Count;
        var shallow = h.Probe.ShallowProbeCalls.Count;

        await h.SuspendAsync();

        Assert.Equal(MountState.Disabled, h.State("prod"));
        Assert.Equal(MountState.Disabled, h.State("archive"));
        Assert.Equal(mounts, h.RcloneFake.MountCalls.Count);
        Assert.Equal(unmounts, h.RcloneFake.UnmountCalls.Count);
        Assert.Equal(shallow, h.Probe.ShallowProbeCalls.Count);

        await h.ResumeAsync();

        Assert.Equal(MountState.Mounted, h.State("prod"));
        Assert.Equal(MountState.Mounted, h.State("archive"));
        Assert.Equal(mounts + 2, h.RcloneFake.MountCalls.Count);
    }
}
