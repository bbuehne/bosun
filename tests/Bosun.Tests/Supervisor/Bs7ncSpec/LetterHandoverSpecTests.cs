using Bosun.Configuration;
using Bosun.Probe;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Support;

namespace Bosun.Tests.Supervisor.Bs7ncSpec;

/// <summary>
/// bs-7nc, decision 3 (ARCHITECTURE §4 rule 1 as amended): a host must not begin mounting a letter while
/// another host is <c>Draining</c> that letter. It stays <c>Ready</c> (a guard, not a transition); a
/// persistent host mounts through the normal deep-probe path once that drain confirms; an on-demand click on
/// a held letter is refused visibly (ADR-014 rule 8).
/// </summary>
/// <remarks>Every test runs through <see cref="GuardedRcloneClient"/>, which records a violation if any
/// <c>mount/mount</c> is made while another host is Draining that letter, or without Ready -&gt; Mounting
/// and a fresh pre-mount deep probe.</remarks>
public sealed class LetterHandoverSpecTests
{
    private static BosunConfig Build(params HostConfig[] hosts) => HostFixtures.Build(HostFixtures.Global(), hosts);

    private static HostConfig WithDrive(HostConfig host, string drive) => host with { Mount = host.Mount with { Drive = drive } };

    private static int MountCallsAt(Bs7ncRig rig, string drive) =>
        rig.Rclone.MountCalls.Count(m => string.Equals(m.MountPoint, drive, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A letter swap between two mounted persistent hosts. Which host's drain is slow, and the order the hosts
    /// appear in the config, are varied: the order decides which host the supervisor handles first.
    /// Bug caught: the second host mounting the first host's old letter while that drain is still retrying
    /// (its next retry would unmount the new mount, or listmounts would show the new mount as the old one);
    /// a held host never released; a release that skips the deep probe.
    /// </summary>
    [Theory]
    [InlineData(false, "P:")]
    [InlineData(true, "P:")]
    [InlineData(false, "Q:")]
    [InlineData(true, "Q:")]
    [InlineData(false, "both")]
    [InlineData(true, "both")]
    public async Task A_letter_swap_mounts_each_host_only_after_the_other_has_let_go_of_its_letter(bool betaFirst, string stuck)
    {
        var alpha = HostFixtures.Persistent("alpha", drive: "P:");
        var beta = HostFixtures.Persistent("beta", drive: "Q:");
        var rig = new Bs7ncRig(betaFirst ? Build(beta, alpha) : Build(alpha, beta));
        await rig.StartAsync();
        Assert.Equal(MountState.Mounted, rig.Snapshot("alpha").State);
        Assert.Equal(MountState.Mounted, rig.Snapshot("beta").State);

        if (stuck is "P:" or "both")
        {
            rig.StickUnmount("P:");
        }

        if (stuck is "Q:" or "both")
        {
            rig.StickUnmount("Q:");
        }

        var swapped = betaFirst
            ? Build(WithDrive(beta, "P:"), WithDrive(alpha, "Q:"))
            : Build(WithDrive(alpha, "Q:"), WithDrive(beta, "P:"));
        await rig.RunAsync(() => rig.Supervisor.ConfigChangedAsync(swapped));
        await rig.StepAsync(TimeSpan.FromSeconds(30));

        // Nothing has been mounted over a letter still being drained.
        rig.AssertNoGuardViolations();
        if (stuck is "P:")
        {
            // alpha still holds P:, so beta (whose Q: drain confirmed) waits in Ready.
            Assert.Equal(MountState.Draining, rig.Snapshot("alpha").State);
            Assert.Equal(MountState.Ready, rig.Snapshot("beta").State);
        }
        else if (stuck is "Q:")
        {
            Assert.Equal(MountState.Draining, rig.Snapshot("beta").State);
            Assert.Equal(MountState.Ready, rig.Snapshot("alpha").State);
        }

        if (stuck is "both")
        {
            rig.UnstickUnmountOnNextCall("Q:");
            await rig.StepAsync(TimeSpan.FromSeconds(10));
            rig.AssertNoGuardViolations();
            Assert.Equal(MountState.Draining, rig.Snapshot("alpha").State);
            Assert.Equal(MountState.Ready, rig.Snapshot("beta").State);
        }

        rig.UnstickUnmountOnNextCall("P:");
        rig.UnstickUnmountOnNextCall("Q:");
        var settled = await rig.StepUntilAsync(
            () => rig.Snapshot("alpha").State == MountState.Mounted && rig.Snapshot("beta").State == MountState.Mounted,
            TimeSpan.FromSeconds(60));

        Assert.True(settled, $"alpha {rig.Snapshot("alpha").State}, beta {rig.Snapshot("beta").State}");
        Assert.Equal("Q:", rig.Snapshot("alpha").Drive);
        Assert.Equal("P:", rig.Snapshot("beta").Drive);
        Assert.Contains(rig.Rclone.MountCalls, m => m.MountPoint == "Q:" && m.Fs.Contains("alpha", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(rig.Rclone.MountCalls, m => m.MountPoint == "P:" && m.Fs.Contains("beta", StringComparison.OrdinalIgnoreCase));
        rig.AssertNoGuardViolations();
        rig.AssertNothingReachedMountingExceptFromReady();
    }

    /// <summary>Bug caught: a held click silently ignored (ADR-014 rule 8); a click that mounts anyway; a
    /// refusal that clears the reason nowhere; an on-demand host auto-mounting when the letter frees (rule 6,
    /// ADR-008: on-demand mounts only on a click).</summary>
    [Fact]
    public async Task An_on_demand_click_on_a_letter_still_being_drained_is_refused_with_the_letter_in_the_reason()
    {
        var alpha = HostFixtures.Persistent("alpha", drive: "P:");
        var beta = HostFixtures.OnDemand("beta", drive: "Q:");
        var rig = new Bs7ncRig(Build(alpha, beta));
        await rig.StartAsync();
        Assert.Equal(MountState.Mounted, rig.Snapshot("alpha").State);
        Assert.Equal(MountState.Ready, rig.Snapshot("beta").State);

        rig.StickUnmount("P:");
        await rig.RunAsync(() => rig.Supervisor.ConfigChangedAsync(Build(WithDrive(alpha, "Q:"), WithDrive(beta, "P:"))));
        await rig.StepAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(MountState.Draining, rig.Snapshot("alpha").State);
        Assert.Equal("P:", rig.Snapshot("beta").Drive);
        var mountsAtP = MountCallsAt(rig, "P:");

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => rig.RunAsync(() => rig.Supervisor.RequestMountAsync("beta")));
        Assert.Contains("P:", ex.Message);
        Assert.Equal(MountState.Ready, rig.Snapshot("beta").State);
        Assert.Equal(mountsAtP, MountCallsAt(rig, "P:"));

        rig.UnstickUnmountOnNextCall("P:");
        await rig.StepUntilAsync(() => rig.Snapshot("alpha").State == MountState.Mounted, TimeSpan.FromSeconds(60));
        Assert.Equal(MountState.Mounted, rig.Snapshot("alpha").State);
        Assert.Equal("Q:", rig.Snapshot("alpha").Drive);

        // The letter is free, but an on-demand host waits for the user.
        await rig.StepAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(MountState.Ready, rig.Snapshot("beta").State);
        Assert.Equal(mountsAtP, MountCallsAt(rig, "P:"));

        await rig.RunAsync(() => rig.Supervisor.RequestMountAsync("beta"));
        Assert.Equal(MountState.Mounted, rig.Snapshot("beta").State);
        rig.AssertNoGuardViolations();
        rig.AssertNothingReachedMountingExceptFromReady();
    }

    /// <summary>Bug caught: the release path mounting directly (or entering Mounting without the deep probe),
    /// so a host that has just stopped passing the deep probe is mounted anyway (I1, rule 2).</summary>
    [Fact]
    public async Task A_held_host_released_by_the_drain_still_needs_its_deep_probe_to_pass()
    {
        var alpha = HostFixtures.Persistent("alpha", drive: "P:");
        var beta = HostFixtures.Persistent("beta", drive: "Q:");
        var rig = new Bs7ncRig(Build(alpha, beta));
        await rig.StartAsync();

        rig.StickUnmount("P:");
        await rig.RunAsync(() => rig.Supervisor.ConfigChangedAsync(Build(WithDrive(alpha, "R:"), WithDrive(beta, "P:"))));
        await rig.StepAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(MountState.Draining, rig.Snapshot("alpha").State);
        Assert.Equal(MountState.Ready, rig.Snapshot("beta").State);
        var mountsAtP = MountCallsAt(rig, "P:");

        var betaDeepProbes = rig.Probe.PreMountProbeCalls.Count(k => k == "beta");
        rig.Probe.SetDefaultDeep(DeepProbeOutcome.Failed);
        rig.UnstickUnmountOnNextCall("P:");
        await rig.StepAsync(TimeSpan.FromSeconds(10));

        Assert.NotEqual(MountState.Draining, rig.Snapshot("alpha").State);
        Assert.NotEqual(MountState.Mounted, rig.Snapshot("beta").State);
        Assert.Equal(mountsAtP, MountCallsAt(rig, "P:"));

        // The release did try: through the deep probe, which failed, so nothing was mounted.
        Assert.True(rig.Probe.PreMountProbeCalls.Count(k => k == "beta") > betaDeepProbes,
            "the held host was not given its mount attempt (deep probe) when the letter was freed");
        rig.AssertNoGuardViolations();
        rig.AssertNothingReachedMountingExceptFromReady();
    }

    /// <summary>Bug caught: the release path bypassing the suspend gate, so a drain that confirms while the
    /// machine is going to sleep mounts the held host's drive just before sleep (I8).</summary>
    [Fact]
    public async Task A_held_host_is_not_mounted_by_a_release_that_happens_while_suspended()
    {
        var alpha = HostFixtures.Persistent("alpha", drive: "P:");
        var beta = HostFixtures.Persistent("beta", drive: "Q:");
        var rig = new Bs7ncRig(Build(alpha, beta));
        await rig.StartAsync();

        rig.StickUnmount("P:");
        await rig.RunAsync(() => rig.Supervisor.ConfigChangedAsync(Build(WithDrive(alpha, "R:"), WithDrive(beta, "P:"))));
        await rig.StepAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(MountState.Ready, rig.Snapshot("beta").State);

        await rig.RunAsync(() => rig.Supervisor.SuspendAsync());
        var mountCallsAtSuspend = rig.Rclone.MountCalls.Count;

        rig.UnstickUnmountOnNextCall("P:");
        await rig.StepAsync(TimeSpan.FromMinutes(2));
        Assert.NotEqual(MountState.Draining, rig.Snapshot("alpha").State);
        Assert.Equal(mountCallsAtSuspend, rig.Rclone.MountCalls.Count);
        Assert.NotEqual(MountState.Mounted, rig.Snapshot("beta").State);

        await rig.RunAsync(() => rig.Supervisor.ResumeAsync());
        await rig.StepUntilAsync(() => rig.Snapshot("beta").State == MountState.Mounted, TimeSpan.FromSeconds(60));
        Assert.Equal(MountState.Mounted, rig.Snapshot("beta").State);
        Assert.Equal("P:", rig.Snapshot("beta").Drive);
        rig.AssertNoGuardViolations();
        rig.AssertNothingReachedMountingExceptFromReady();
    }

    /// <summary>A host removed from the config while its drain at P: is stuck still holds P:; a host added
    /// in the same edit at P: (the validator allows it: the old host is gone from the config) must wait.
    /// The added host's letter is written in lower case: drive letters compare without case.
    /// Bug caught: a removed-but-draining host not counted as the holder; no release when the holder is
    /// evicted rather than re-enabled; a case-sensitive comparison of letters.</summary>
    [Theory]
    [InlineData("P:")]
    [InlineData("p:")]
    public async Task A_host_added_at_the_letter_of_a_removed_host_still_draining_waits_for_that_drain(string newDrive)
    {
        var alpha = HostFixtures.Persistent("alpha", drive: "P:");
        var rig = new Bs7ncRig(Build(alpha));
        await rig.StartAsync();
        Assert.Equal(MountState.Mounted, rig.Snapshot("alpha").State);

        rig.StickUnmount("P:");
        var gamma = HostFixtures.Persistent("gamma", drive: newDrive);
        await rig.RunAsync(() => rig.Supervisor.ConfigChangedAsync(Build(gamma)));
        await rig.StepAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(MountState.Draining, rig.Snapshot("alpha").State);
        Assert.NotEqual(MountState.Mounted, rig.Snapshot("gamma").State);
        Assert.NotEqual(MountState.Mounting, rig.Snapshot("gamma").State);
        rig.AssertNoGuardViolations();

        rig.UnstickUnmountOnNextCall("P:");
        var mounted = await rig.StepUntilAsync(() => rig.Snapshot("gamma").State == MountState.Mounted, TimeSpan.FromSeconds(60));

        Assert.True(mounted, $"gamma is {rig.Snapshot("gamma").State}");
        Assert.Null(rig.TrySnapshot("alpha"));
        rig.AssertNoGuardViolations();
        rig.AssertNothingReachedMountingExceptFromReady();
    }
}
