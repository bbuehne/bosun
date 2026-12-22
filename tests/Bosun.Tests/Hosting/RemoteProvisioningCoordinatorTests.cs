using Bosun.Configuration;
using Bosun.Hosting;
using Bosun.Rclone;
using Bosun.Supervisor;
using Bosun.Tests.Configuration.Fakes;
using Bosun.Tests.Supervisor.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bosun.Tests.Hosting;

/// <summary>
/// bs-dh6n: the one path by which rclone remotes are written. A fake provisioner (no rcd, no network),
/// a fake clock and a store a test can change; every wait is on the clock or a task a test completes.
/// </summary>
public sealed class RemoteProvisioningCoordinatorTests
{
    private sealed class Rig : IDisposable
    {
        public Rig(params HostConfig[] hosts)
        {
            Store = new MutableStore(HostFixtures.Build(HostFixtures.Global(), hosts));
            Ledger = new RemoteLedger(() => Healthy);
            Provisioner = new ScriptedProvisioner();
            Coordinator = new RemoteProvisioningCoordinator(
                Store, () => Provisioner, Ledger, () => Healthy, f => FailureReports.Add(f), Time, NullLogger.Instance);
        }

        public bool Healthy { get; set; } = true;

        public FakeTimeProvider Time { get; } = new();

        public MutableStore Store { get; }

        public RemoteLedger Ledger { get; }

        public ScriptedProvisioner Provisioner { get; }

        public RemoteProvisioningCoordinator Coordinator { get; }

        public List<IReadOnlyDictionary<string, string>> FailureReports { get; } = [];

        public bool Confirmed(HostConfig host) => Ledger.IsProvisioned(host.Key, RemoteDefinition.Of(host));

        public void Dispose() => Coordinator.Dispose();
    }

    private sealed class MutableStore(BosunConfig initial) : IHostConfigStore
    {
        public BosunConfig Current { get; private set; } = initial;

#pragma warning disable CS0067 // never raised: the coordinator is asked, it does not listen
        public event EventHandler<ConfigChangedEventArgs>? ConfigChanged;
        public event EventHandler<ConfigReloadFailedEventArgs>? ConfigReloadFailed;
#pragma warning restore CS0067

        public void Set(BosunConfig config) => Current = config;
    }

    /// <summary>Records each call with the hostname it was made for. A test makes a host fail, or holds its
    /// call until the test lets it go (cancelling the call's token also lets it go, as an HTTP call would).</summary>
    private sealed class ScriptedProvisioner : IRcloneRemoteProvisioner
    {
        private readonly object gate = new();
        private readonly Dictionary<string, string> failing = new(StringComparer.Ordinal);
        private readonly Dictionary<string, TaskCompletionSource> holds = new(StringComparer.Ordinal);
        private readonly HashSet<string> armed = new(StringComparer.Ordinal);
        private readonly Dictionary<string, TaskCompletionSource> entered = new(StringComparer.Ordinal);

        public List<(string Key, string Hostname)> Calls { get; } = [];

        public void Fail(string key, string reason)
        {
            lock (gate)
            {
                failing[key] = reason;
            }
        }

        public void Mend(string key)
        {
            lock (gate)
            {
                failing.Remove(key);
            }
        }

        /// <summary>The next call for this host waits. Returns what completes when the call has begun.</summary>
        public Task Hold(string key)
        {
            lock (gate)
            {
                holds[key] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                armed.Add(key);
                entered[key] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return entered[key].Task;
            }
        }

        public void Release(string key)
        {
            lock (gate)
            {
                holds[key].TrySetResult();
            }
        }

        public int CallsFor(string key)
        {
            lock (gate)
            {
                return Calls.Count(c => c.Key == key);
            }
        }

        public async Task EnsureRemoteAsync(HostConfig host, CancellationToken cancellationToken)
        {
            TaskCompletionSource? hold = null;
            string? failure;
            lock (gate)
            {
                Calls.Add((host.Key, host.Hostname));
                if (armed.Remove(host.Key))
                {
                    hold = holds[host.Key];
                    entered[host.Key].TrySetResult();
                }

                failing.TryGetValue(host.Key, out failure);
            }

            if (hold is not null)
            {
                await hold.Task.WaitAsync(cancellationToken);
            }

            if (failure is not null)
            {
                throw new InvalidOperationException(failure);
            }
        }

        public Task EnsureAllRemotesAsync(BosunConfig config, CancellationToken cancellationToken) =>
            throw new NotSupportedException("The coordinator provisions host by host.");
    }

    [Fact]
    public async Task Everything_provisions_each_host_once_and_confirms_each()
    {
        var nas = HostFixtures.Persistent("nas");
        var media = HostFixtures.Persistent("media", drive: "Q:");
        using var rig = new Rig(nas, media);

        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);

        Assert.Equal(["nas", "media"], rig.Provisioner.Calls.Select(c => c.Key));
        Assert.True(rig.Confirmed(nas));
        Assert.True(rig.Confirmed(media));
        Assert.Empty(rig.Coordinator.Failures);
    }

    [Fact]
    public async Task One_failing_host_is_refused_with_its_reason_and_the_others_are_not()
    {
        var nas = HostFixtures.Persistent("nas");
        var media = HostFixtures.Persistent("media", drive: "Q:");
        using var rig = new Rig(nas, media);
        rig.Provisioner.Fail("nas", "config/create refused");

        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);

        Assert.Contains("config/create refused", rig.Ledger.RefusalFor("nas", RemoteDefinition.Of(nas)));
        Assert.Null(rig.Ledger.RefusalFor("media", RemoteDefinition.Of(media)));
        Assert.Equal("config/create refused", Assert.Single(rig.Coordinator.Failures).Value);
        Assert.Equal(["nas"], rig.FailureReports[^1].Keys);
    }

    [Fact]
    public async Task A_failed_host_is_retried_on_the_ladder_and_reopens_without_any_request()
    {
        var nas = HostFixtures.Persistent("nas");
        var media = HostFixtures.Persistent("media", drive: "Q:");
        using var rig = new Rig(nas, media);
        rig.Provisioner.Fail("nas", "unreachable");
        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        var mediaCalls = rig.Provisioner.CallsFor("media");

        // The default ladder is 5, 15, 30, 60, 300 seconds.
        rig.Time.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(1, rig.Provisioner.CallsFor("nas"));

        rig.Time.Advance(TimeSpan.FromSeconds(1));
        await rig.Coordinator.WhenIdleAsync();
        Assert.Equal(2, rig.Provisioner.CallsFor("nas"));
        Assert.Equal(mediaCalls, rig.Provisioner.CallsFor("media"));

        // The second failure waits the next rung: 15 seconds, not 5.
        rig.Time.Advance(TimeSpan.FromSeconds(14));
        Assert.Equal(2, rig.Provisioner.CallsFor("nas"));

        rig.Provisioner.Mend("nas");
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        await rig.Coordinator.WhenIdleAsync();

        Assert.Equal(3, rig.Provisioner.CallsFor("nas"));
        Assert.True(rig.Confirmed(nas));
        Assert.Empty(rig.Coordinator.Failures);
        Assert.Empty(rig.FailureReports[^1]);

        // Nothing is left to retry.
        rig.Time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(3, rig.Provisioner.CallsFor("nas"));
    }

    [Fact]
    public async Task The_ledger_event_fires_when_a_retry_confirms_a_host()
    {
        var nas = HostFixtures.Persistent("nas");
        using var rig = new Rig(nas);
        var opened = 0;
        rig.Ledger.Changed += () => opened++;
        rig.Provisioner.Fail("nas", "unreachable");
        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        Assert.Equal(0, opened);

        rig.Provisioner.Mend("nas");
        rig.Time.Advance(TimeSpan.FromSeconds(5));
        await rig.Coordinator.WhenIdleAsync();

        Assert.Equal(1, opened);
    }

    [Fact]
    public async Task A_new_request_runs_at_once_and_starts_the_ladder_again()
    {
        var nas = HostFixtures.Persistent("nas");
        using var rig = new Rig(nas);
        rig.Provisioner.Fail("nas", "unreachable");
        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        rig.Time.Advance(TimeSpan.FromSeconds(5));
        await rig.Coordinator.WhenIdleAsync();
        Assert.Equal(2, rig.Provisioner.CallsFor("nas"));

        // An rclone recovery, a resume or an edit does not wait out the 15 seconds the ladder is at.
        await rig.Coordinator.RequestAsync(ProvisioningScope.WhatIsMissing);
        Assert.Equal(3, rig.Provisioner.CallsFor("nas"));

        // And the ladder starts from the first rung again.
        rig.Time.Advance(TimeSpan.FromSeconds(5));
        await rig.Coordinator.WhenIdleAsync();
        Assert.Equal(4, rig.Provisioner.CallsFor("nas"));
    }

    [Fact]
    public async Task WhatIsMissing_leaves_a_confirmed_host_alone_and_Everything_asserts_it_again()
    {
        var nas = HostFixtures.Persistent("nas");
        var media = HostFixtures.Persistent("media", drive: "Q:");
        using var rig = new Rig(nas, media);
        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        rig.Provisioner.Fail("media", "unreachable");
        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        rig.Provisioner.Mend("media");
        var before = rig.Provisioner.Calls.Count;

        await rig.Coordinator.RequestAsync(ProvisioningScope.WhatIsMissing);

        Assert.Equal(["media"], rig.Provisioner.Calls.Skip(before).Select(c => c.Key));

        before = rig.Provisioner.Calls.Count;
        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        Assert.Equal(["nas", "media"], rig.Provisioner.Calls.Skip(before).Select(c => c.Key));
    }

    [Fact]
    public async Task An_edit_that_arrives_while_a_call_is_in_flight_wins_whatever_order_they_finish_in()
    {
        var old = HostFixtures.Persistent("nas") with { Hostname = "nas.a.example.com" };
        using var rig = new Rig(old);
        var began = rig.Provisioner.Hold("nas");
        var first = rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        await began;

        var edited = old with { Hostname = "nas.b.example.com" };
        rig.Store.Set(HostFixtures.Build(HostFixtures.Global(), edited));
        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        await first;

        // The old call was abandoned and never recorded; the newest definition is what the ledger confirms.
        Assert.Equal(["nas.a.example.com", "nas.b.example.com"], rig.Provisioner.Calls.Select(c => c.Hostname));
        Assert.True(rig.Confirmed(edited));
        Assert.False(rig.Confirmed(old));

        // Letting the abandoned call go changes nothing.
        rig.Provisioner.Release("nas");
        await rig.Coordinator.WhenIdleAsync();
        Assert.True(rig.Confirmed(edited));
    }

    [Fact]
    public async Task A_host_is_refused_while_its_call_is_in_flight_and_stays_refused_if_the_call_is_abandoned()
    {
        var nas = HostFixtures.Persistent("nas");
        using var rig = new Rig(nas);
        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        Assert.True(rig.Confirmed(nas));

        var began = rig.Provisioner.Hold("nas");
        var asking = rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        await began;

        // The confirmed host stays confirmed: asserting what is already there cannot make it wrong.
        Assert.True(rig.Confirmed(nas));

        // A definition that is not confirmed is refused for the whole call, not trusted until it fails.
        var moved = nas with { Hostname = "nas.moved.example.com" };
        Assert.NotNull(rig.Ledger.RefusalFor("nas", RemoteDefinition.Of(moved)));

        rig.Provisioner.Release("nas");
        await asking;
    }

    [Fact]
    public async Task A_call_that_fails_because_it_was_superseded_is_not_recorded_as_a_failure()
    {
        var old = HostFixtures.Persistent("nas") with { Hostname = "nas.a.example.com" };
        using var rig = new Rig(old);
        rig.Provisioner.Fail("nas", "connection reset");
        var began = rig.Provisioner.Hold("nas");
        var first = rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        await began;

        rig.Provisioner.Mend("nas");
        var edited = old with { Hostname = "nas.b.example.com" };
        rig.Store.Set(HostFixtures.Build(HostFixtures.Global(), edited));
        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        await first;

        Assert.Empty(rig.Coordinator.Failures);
        Assert.True(rig.Confirmed(edited));
        Assert.DoesNotContain(rig.FailureReports, r => r.Count > 0);
    }

    [Fact]
    public async Task Invalidate_forgets_every_host_and_stops_the_retries()
    {
        var nas = HostFixtures.Persistent("nas");
        var media = HostFixtures.Persistent("media", drive: "Q:");
        using var rig = new Rig(nas, media);
        rig.Provisioner.Fail("media", "unreachable");
        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        Assert.True(rig.Confirmed(nas));

        rig.Healthy = false;
        rig.Coordinator.Invalidate();

        Assert.False(rig.Confirmed(nas));
        var calls = rig.Provisioner.Calls.Count;
        rig.Time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(calls, rig.Provisioner.Calls.Count);
    }

    [Fact]
    public async Task An_rcd_that_is_replaced_during_a_call_gets_no_verdict_from_the_old_one()
    {
        var nas = HostFixtures.Persistent("nas");
        using var rig = new Rig(nas);
        var began = rig.Provisioner.Hold("nas");
        var asking = rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        await began;

        rig.Healthy = false;
        rig.Coordinator.Invalidate();
        rig.Healthy = true;
        rig.Provisioner.Release("nas");
        await asking;

        // The call went to the rcd that is gone: whatever it said is about a process that no longer exists.
        Assert.False(rig.Confirmed(nas));

        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        Assert.True(rig.Confirmed(nas));
    }

    [Fact]
    public async Task Nothing_is_provisioned_while_rcd_has_never_been_healthy_or_for_a_resume_while_it_is_down()
    {
        var nas = HostFixtures.Persistent("nas");
        using var rig = new Rig(nas);
        rig.Healthy = false;

        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        Assert.Empty(rig.Provisioner.Calls);

        rig.Healthy = true;
        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        Assert.Single(rig.Provisioner.Calls);

        rig.Healthy = false;
        rig.Coordinator.Invalidate();
        await rig.Coordinator.RequestAsync(ProvisioningScope.WhatIsMissing);
        Assert.Single(rig.Provisioner.Calls);
    }

    [Fact]
    public async Task A_host_removed_from_the_config_takes_its_entry_and_its_failure_with_it()
    {
        var nas = HostFixtures.Persistent("nas");
        var media = HostFixtures.Persistent("media", drive: "Q:");
        using var rig = new Rig(nas, media);
        rig.Provisioner.Fail("media", "unreachable");
        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        Assert.Single(rig.Coordinator.Failures);

        rig.Store.Set(HostFixtures.Build(HostFixtures.Global(), nas));
        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);

        Assert.Empty(rig.Coordinator.Failures);
        Assert.Empty(rig.FailureReports[^1]);
        Assert.NotNull(rig.Ledger.RefusalFor("media", RemoteDefinition.Of(media)));
    }

    [Fact]
    public async Task Disposed_it_provisions_nothing_more_and_its_timer_is_gone()
    {
        var nas = HostFixtures.Persistent("nas");
        using var rig = new Rig(nas);
        rig.Provisioner.Fail("nas", "unreachable");
        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);

        rig.Coordinator.Dispose();
        rig.Time.Advance(TimeSpan.FromHours(1));
        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);

        Assert.Equal(1, rig.Provisioner.CallsFor("nas"));
    }
}
