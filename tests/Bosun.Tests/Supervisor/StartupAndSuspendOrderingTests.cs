using Bosun.Configuration;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Support;
using Microsoft.Extensions.Logging;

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

    // ------------------------------------------------------------------------------------------
    // bs-v3ka: a suspend that arrives WHILE the start is probing a slow host
    // ------------------------------------------------------------------------------------------

    private static PreemptionHarness TwoPersistent() =>
        new(Config(HostFixtures.Persistent("prod", drive: "P:"), HostFixtures.Persistent("media", drive: "Q:")));

    /// <summary>The start has mounted <c>prod</c> and is inside <c>media</c>'s probe, which is held open.
    /// Returns once it is. The pump is the start's own, still running.</summary>
    private static async Task<(Task Pump, HeldCall Held)> StartHeldAtShallowOfMediaAsync(PreemptionHarness h, HoldMode mode)
    {
        var held = h.Gate.HoldNextShallow(Hostname("media"), mode);
        _ = h.Supervisor.StartAsync();
        var pump = h.Pump();
        await held.Entered.WaitAsync(PreemptionHarness.Guard);
        return (pump, held);
    }

    private static string Hostname(string key) => PreemptionHarness.Hostname(key);

    /// <summary>
    /// <b>Protects:</b> I8 and the suspend's 3 s budget (bs-v3ka). The start is stuck in a probe of a slow
    /// host (here for ever: the call is never released and the clock is never moved); a suspend must still
    /// unmount the host the start already mounted, without waiting for that probe. <b>Catches:</b> a start
    /// whose probes the suspend cannot cancel, which holds the suspend behind the probe's own timeout (5 s
    /// by default, up to 30 s) and so overruns the budget with a drive up.
    /// </summary>
    [Theory]
    [InlineData(HoldMode.ReturnCancelled)]
    [InlineData(HoldMode.ThrowOnCancel)]
    public async Task A_suspend_while_the_start_probes_a_slow_host_unmounts_the_mounted_one_without_waiting(HoldMode mode)
    {
        var h = TwoPersistent();
        var (pump, _) = await StartHeldAtShallowOfMediaAsync(h, mode);
        Assert.Equal(MountState.Mounted, h.State("prod"));

        await h.SuspendDuringAsync(pump);

        Assert.Equal(1, h.RcloneFake.UnmountCallCountFor("P:"));
        Assert.Equal(MountState.Disabled, h.State("prod"));
        Assert.Equal([DrainCause.Suspend], h.DrainCauses("prod"));
        Assert.Equal(MountState.Disabled, h.State("media"));
        Assert.Single(h.RcloneFake.MountCalls); // prod's, sent before the suspend; nothing after it
        Assert.DoesNotContain(h.Log.Entries, e => e.Level >= LogLevel.Warning);
    }

    /// <summary>
    /// <b>Protects:</b> a probe the suspend cut short is not evidence about the host: no Probing, no
    /// Unreachable, no backoff (ADR-023 decision 4 and D2: there is no Probing to Disabled edge, so the host is not
    /// moved into Probing until its probe has been answered). And the resume starts it from scratch, behind
    /// fresh probes (I1). <b>Catches:</b> a start that records the cancelled probe as a failure, or one that
    /// enters Probing first and has nowhere to go.
    /// </summary>
    [Fact]
    public async Task The_host_whose_probe_was_cut_short_is_left_Disabled_with_no_history_and_comes_back_at_the_resume()
    {
        var h = TwoPersistent();
        var (pump, _) = await StartHeldAtShallowOfMediaAsync(h, HoldMode.ReturnCancelled);

        await h.SuspendDuringAsync(pump);

        Assert.Empty(h.Transitions("media"));
        Assert.DoesNotContain("media", h.Probe.DeepProbeCalls);

        await h.ResumeAsync();

        Assert.Equal(MountState.Mounted, h.State("prod"));
        Assert.Equal(MountState.Mounted, h.State("media"));
        Assert.Equal(1, h.Probe.DeepProbeCalls.Count(c => c == "media")); // behind a probe sent after the wake
    }

    /// <summary>
    /// <b>Protects:</b> "the result of a probe that was running when the suspend arrived is discarded, even
    /// a success" (ADR-023 decision 3), now for the start. The call ignores its token and returns Success
    /// after the suspend was called. <b>Catches:</b> a start that reads the result and carries on into the
    /// deep probe and <c>mount/mount</c> of a host while a suspend is pending.
    /// </summary>
    [Fact]
    public async Task A_shallow_probe_that_succeeds_after_the_suspend_was_called_does_not_lead_to_a_mount()
    {
        var h = TwoPersistent();
        var (pump, held) = await StartHeldAtShallowOfMediaAsync(h, HoldMode.IgnoreToken);
        var mountsBefore = h.RcloneFake.MountCalls.Count;

        var suspend = h.Supervisor.SuspendAsync();
        held.Release();
        await pump.WaitAsync(PreemptionHarness.Guard);
        await h.Pump();
        await suspend.WaitAsync(PreemptionHarness.Guard);

        Assert.Equal(mountsBefore, h.RcloneFake.MountCalls.Count);
        Assert.Equal(MountState.Disabled, h.State("media"));
        Assert.Empty(h.Transitions("media"));
        Assert.Equal(MountState.Disabled, h.State("prod"));
    }

    /// <summary>
    /// <b>Protects:</b> the point between a passed deep probe and <c>mount/mount</c> (I1 and I8 together).
    /// The deep probe the start is in is cut by the suspend; the mount is abandoned on the existing
    /// Mounting to Draining edge as a suspend, not counted as a failed deep probe. <b>Catches:</b> a start
    /// whose deep probe cannot be cut (suspend waits out the probe) or whose abandoned mount is recorded as a
    /// failure, which would pace the host's next attempt after the resume.
    /// </summary>
    [Theory]
    [InlineData(HoldMode.ReturnCancelled)]
    [InlineData(HoldMode.ThrowOnCancel)]
    public async Task A_suspend_while_the_start_deep_probes_a_host_abandons_its_mount_as_a_suspend_not_a_failure(HoldMode mode)
    {
        var h = TwoPersistent();
        var held = h.Gate.HoldNextDeep("media", mode);
        _ = h.Supervisor.StartAsync();
        var pump = h.Pump();
        await held.Entered.WaitAsync(PreemptionHarness.Guard);

        await h.SuspendDuringAsync(pump);

        Assert.Equal([DrainCause.Suspend], h.DrainCauses("media"));
        Assert.Single(h.RcloneFake.MountCalls); // prod's only
        Assert.Equal(MountState.Disabled, h.State("media"));
        Assert.Equal(MountState.Disabled, h.State("prod"));
        Assert.DoesNotContain(h.Log.Entries, e => e.Level >= LogLevel.Warning);

        await h.ResumeAsync();

        Assert.Equal(MountState.Mounted, h.State("media"));
        Assert.Equal(MountState.Mounted, h.State("prod"));
    }

    /// <summary>
    /// <b>Protects:</b> the same for a deep probe that returns Success after the suspend was called: its
    /// answer is not a licence to mount. <b>Catches:</b> a start that tests only the probe's outcome and not
    /// whether a suspend arrived while it ran.
    /// </summary>
    [Fact]
    public async Task A_deep_probe_that_passes_after_the_suspend_was_called_does_not_lead_to_a_mount()
    {
        var h = TwoPersistent();
        var held = h.Gate.HoldNextDeep("media", HoldMode.IgnoreToken);
        _ = h.Supervisor.StartAsync();
        var pump = h.Pump();
        await held.Entered.WaitAsync(PreemptionHarness.Guard);
        var mountsBefore = h.RcloneFake.MountCalls.Count;

        var suspend = h.Supervisor.SuspendAsync();
        held.Release();
        await pump.WaitAsync(PreemptionHarness.Guard);
        await h.Pump();
        await suspend.WaitAsync(PreemptionHarness.Guard);

        Assert.Equal(mountsBefore, h.RcloneFake.MountCalls.Count);
        Assert.Equal([DrainCause.Suspend], h.DrainCauses("media"));
        Assert.Equal(MountState.Disabled, h.State("media"));
    }
}
