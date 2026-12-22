using Bosun.Configuration;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Support;

namespace Bosun.Tests.Supervisor;

/// <summary>
/// How <c>MountSupervisor.StartAsync</c> and a suspend order themselves (bs-j2tc, bs-v3ka; ADR-012's
/// amendment of 2026-12-21 and ADR-023). Invariant I8: nothing may stand through a sleep, and nothing may be
/// mounted, or probed towards a mount, once a suspend has been called.
/// </summary>
/// <remarks>Fakes and the fake clock only. A held call is one the test keeps open; nothing sleeps.</remarks>
public sealed class StartupAndSuspendOrderingTests
{
    private static BosunConfig Config(params HostConfig[] hosts) =>
        HostFixtures.Build(HostFixtures.Global(suspendUnmountTimeoutSeconds: 3), hosts);

    // ------------------------------------------------------------------------------------------
    // bs-j2tc: a suspend that ran BEFORE the start
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// <b>Protects:</b> I8 for the one start that adopts a mount after a suspend already ran (the suspend
    /// found no hosts, so it drained nothing). <b>Catches:</b> a start that adopts the surviving mount and
    /// leaves it up through the sleep, or one that probes and mounts while the system is suspended.
    /// </summary>
    [Fact]
    public async Task A_start_after_a_suspend_unmounts_what_it_would_adopt_and_enables_nothing_until_resume()
    {
        var h = new PreemptionHarness(Config(HostFixtures.Persistent("prod", drive: "P:"), HostFixtures.OnDemand("scratch", drive: "S:")));
        h.RcloneFake.SeedExistingMount("P:", "bosun-prod:/srv/share");

        await h.SuspendAsync();
        await h.StartAsync();

        Assert.Equal(1, h.RcloneFake.UnmountCallCountFor("P:"));
        Assert.Empty(h.RcloneFake.MountCalls);
        Assert.Equal(MountState.Disabled, h.State("prod"));
        Assert.Equal(MountState.Disabled, h.State("scratch"));
        Assert.Empty(h.Probe.ShallowProbeCalls); // no probe towards a mount while the system is suspended
        Assert.Equal([DrainCause.Suspend], h.DrainCauses("prod"));
    }

    /// <summary>
    /// <b>Protects:</b> the hosts the start left Disabled are not lost: the resume enables them, and the
    /// persistent one mounts only behind a fresh probe (I1). <b>Catches:</b> a start that leaves a host
    /// neither enabled nor reachable by the resume.
    /// </summary>
    [Fact]
    public async Task The_resume_after_such_a_start_enables_every_host_and_mounts_behind_a_fresh_probe()
    {
        var h = new PreemptionHarness(Config(HostFixtures.Persistent("prod", drive: "P:"), HostFixtures.OnDemand("scratch", drive: "S:")));
        h.RcloneFake.SeedExistingMount("P:", "bosun-prod:/srv/share");
        await h.SuspendAsync();
        await h.StartAsync();

        await h.ResumeAsync();

        Assert.Equal(MountState.Mounted, h.State("prod"));
        Assert.Equal(MountState.Ready, h.State("scratch"));
        Assert.Single(h.RcloneFake.MountCalls);
        Assert.Single(h.Probe.DeepProbeCalls); // the mount was authorised by a probe sent after the wake
        Assert.True(h.Probe.ShallowProbeCalls.Count >= 2);
    }

    /// <summary>
    /// <b>Protects:</b> the same rule for an on-demand drive the user had up: a suspend gives it the ADR-022
    /// record, so it comes back at the resume, as if the suspend had found it mounted.
    /// </summary>
    [Fact]
    public async Task An_on_demand_mount_adopted_after_a_suspend_is_remembered_for_the_resume()
    {
        var h = new PreemptionHarness(Config(HostFixtures.OnDemand("scratch", drive: "S:")));
        h.RcloneFake.SeedExistingMount("S:", "bosun-scratch:/srv/share");
        await h.SuspendAsync();
        await h.StartAsync();
        Assert.Equal(1, h.RcloneFake.UnmountCallCountFor("S:"));

        await h.ResumeAsync();

        Assert.Equal(MountState.Mounted, h.State("scratch"));
    }

    /// <summary>
    /// <b>Protects:</b> the ordinary start is unchanged. <b>Catches:</b> a fix that gates the start on
    /// something other than a suspend that has actually run.
    /// </summary>
    [Fact]
    public async Task A_start_with_no_suspend_before_it_adopts_and_enables_as_before()
    {
        var h = new PreemptionHarness(Config(HostFixtures.Persistent("prod", drive: "P:"), HostFixtures.Persistent("media", drive: "Q:")));
        h.RcloneFake.SeedExistingMount("P:", "bosun-prod:/srv/share");

        await h.StartAsync();

        Assert.Equal(MountState.Mounted, h.State("prod"));
        Assert.Equal(MountState.Mounted, h.State("media"));
        Assert.Empty(h.RcloneFake.UnmountCalls);
    }

    /// <summary>
    /// <b>Protects:</b> a suspend that is only PENDING when the start runs (called, queued behind it) is
    /// the ordinary case and still ends with everything down: the start leaves the hosts it has not begun,
    /// and the suspend drains what the start adopted.
    /// </summary>
    [Fact]
    public async Task A_suspend_queued_behind_the_start_drains_what_the_start_adopted()
    {
        var h = new PreemptionHarness(Config(HostFixtures.Persistent("prod", drive: "P:"), HostFixtures.Persistent("media", drive: "Q:")));
        h.RcloneFake.SeedExistingMount("P:", "bosun-prod:/srv/share");

        var start = h.Supervisor.StartAsync();
        var suspend = h.Supervisor.SuspendAsync();
        await h.Pump();
        await Task.WhenAll(start, suspend).WaitAsync(PreemptionHarness.Guard);

        Assert.Equal(1, h.RcloneFake.UnmountCallCountFor("P:"));
        Assert.Empty(h.RcloneFake.MountCalls);
        Assert.Equal(MountState.Disabled, h.State("prod"));
        Assert.Equal(MountState.Disabled, h.State("media"));
    }
}
