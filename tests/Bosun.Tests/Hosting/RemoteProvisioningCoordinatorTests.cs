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
            Ledger = new RemoteLedger();
            Provisioner = new ScriptedProvisioner();
            Coordinator = new RemoteProvisioningCoordinator(
                Store,
                () => Provisioner,
                Ledger,
                () => Healthy,
                f =>
                {
                    FailureReports.Add(f);
                    if (ThrowOnReport)
                    {
                        throw new InvalidOperationException("a subscriber threw");
                    }
                },
                Time,
                NullLogger.Instance);
        }

        public bool ThrowOnReport { get; set; }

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
        private readonly Dictionary<string, Exception> failing = new(StringComparer.Ordinal);
        private readonly Dictionary<string, TaskCompletionSource> holds = new(StringComparer.Ordinal);
        private readonly List<(int Count, TaskCompletionSource Waiter)> callWaiters = [];
        private readonly HashSet<string> armed = new(StringComparer.Ordinal);
        private readonly Dictionary<string, TaskCompletionSource> entered = new(StringComparer.Ordinal);

        public List<(string Key, string Hostname)> Calls { get; } = [];

        /// <summary>Where each remote points in the "rcd" these calls reach: written when a call RETURNS, which is
        /// when a held call lands, so a call that was abandoned by the coordinator still lands when it is let go.</summary>
        public Dictionary<string, string> Remote { get; } = new(StringComparer.Ordinal);

        public void Fail(string key, string reason) => FailWith(key, new InvalidOperationException(reason));

        public void FailWith(string key, Exception exception)
        {
            lock (gate)
            {
                failing[key] = exception;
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
                holds[key] = new TaskCompletionSource();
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

        /// <summary>Completes when at least <paramref name="count"/> calls have been made in all.</summary>
        public Task WhenCalls(int count)
        {
            lock (gate)
            {
                if (Calls.Count >= count)
                {
                    return Task.CompletedTask;
                }

                var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                callWaiters.Add((count, waiter));
                return waiter.Task;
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
            Exception? failure;
            lock (gate)
            {
                Calls.Add((host.Key, host.Hostname));
                foreach (var waiter in callWaiters.Where(w => Calls.Count >= w.Count).ToList())
                {
                    waiter.Waiter.TrySetResult();
                    callWaiters.Remove(waiter);
                }

                if (armed.Remove(host.Key))
                {
                    hold = holds[host.Key];
                    entered[host.Key].TrySetResult();
                }

                failing.TryGetValue(host.Key, out failure);
            }

            if (hold is not null)
            {
                // The way an rc call behaves: our giving up does not stop rcd, so only shutdown ends the wait.
                await hold.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            if (failure is not null)
            {
                throw failure;
            }

            lock (gate)
            {
                Remote[host.Key] = host.Hostname;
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
    public async Task A_write_that_lands_after_a_newer_one_was_sent_is_repaired_before_the_host_is_confirmed()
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

        // The newer write was sent while the older was in flight (nothing waits for the older). rcd has not
        // heard the end of the older one, which can still land after the newer: not known to match yet.
        Assert.Equal(["nas.a.example.com", "nas.b.example.com"], rig.Provisioner.Calls.Select(c => c.Hostname));
        Assert.Equal("nas.b.example.com", rig.Provisioner.Remote["nas"]);
        Assert.False(rig.Confirmed(edited));
        Assert.NotNull(rig.Ledger.RefusalFor("nas", RemoteDefinition.Of(edited)));

        // The older one lands, as an rc call can after its caller stopped waiting, and puts the old address back.
        var repair = rig.Provisioner.WhenCalls(3);
        rig.Provisioner.Release("nas");
        await repair;
        await rig.Coordinator.WhenIdleAsync();

        // Now that nothing can land, the remote is read back and rewritten, and only then confirmed.
        Assert.Equal(["nas.a.example.com", "nas.b.example.com", "nas.b.example.com"], rig.Provisioner.Calls.Select(c => c.Hostname));
        Assert.Equal("nas.b.example.com", rig.Provisioner.Remote["nas"]);
        Assert.True(rig.Confirmed(edited));
        Assert.False(rig.Confirmed(old));
    }

    [Fact]
    public async Task Two_overlapping_calls_that_write_the_same_thing_confirm_the_host_without_a_read_back()
    {
        var nas = HostFixtures.Persistent("nas");
        using var rig = new Rig(nas);
        var began = rig.Provisioner.Hold("nas");
        var first = rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        await began;

        // Asked again while the first is out: the same definition, so the order they land in cannot matter.
        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        Assert.True(rig.Confirmed(nas));

        rig.Provisioner.Release("nas");
        await first;
        await rig.Coordinator.WhenCallsSettledAsync();

        Assert.Equal(2, rig.Provisioner.CallsFor("nas"));
        Assert.True(rig.Confirmed(nas));
    }

    [Fact]
    public async Task A_round_is_complete_when_its_own_calls_have_returned_whatever_an_older_call_still_has_out()
    {
        var old = HostFixtures.Persistent("nas") with { Hostname = "nas.a.example.com" };
        using var rig = new Rig(old);
        var began = rig.Provisioner.Hold("nas");
        _ = rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        await began;

        rig.Store.Set(HostFixtures.Build(HostFixtures.Global(), old with { Hostname = "nas.b.example.com" }));
        var round = rig.Coordinator.RequestRoundAsync(ProvisioningScope.Everything);
        await round.WaitAsync(TimeSpan.FromSeconds(30));

        // The first call is still held, and the round did not wait for it.
        Assert.Equal(2, rig.Provisioner.CallsFor("nas"));
        Assert.Equal("nas.b.example.com", rig.Provisioner.Remote["nas"]);

        rig.Provisioner.Release("nas");
        await rig.Coordinator.WhenIdleAsync();
    }

    [Fact]
    public async Task A_superseded_call_that_then_fails_is_not_recorded_as_a_failure_and_the_host_is_confirmed_afterwards()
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
        var repair = rig.Provisioner.WhenCalls(3);
        rig.Provisioner.Release("nas");
        await repair;
        await rig.Coordinator.WhenIdleAsync();

        Assert.Empty(rig.Coordinator.Failures);
        Assert.DoesNotContain(rig.FailureReports, r => r.Count > 0);
        Assert.True(rig.Confirmed(edited));
    }

    [Fact]
    public async Task One_slow_host_does_not_hold_up_the_others()
    {
        var nas = HostFixtures.Persistent("nas");
        var media = HostFixtures.Persistent("media", drive: "Q:");
        var archive = HostFixtures.Persistent("archive", drive: "R:");
        using var rig = new Rig(nas, media, archive);
        var began = rig.Provisioner.Hold("nas");

        var asking = rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        await began;

        // The hosts after the slow one are written and confirmed while it is still out.
        Assert.False(rig.Confirmed(nas));
        Assert.True(rig.Confirmed(media));
        Assert.True(rig.Confirmed(archive));

        rig.Provisioner.Release("nas");
        await asking;
        Assert.True(rig.Confirmed(nas));
    }

    [Fact]
    public async Task A_write_that_timed_out_keeps_the_host_refused_until_it_can_no_longer_land_even_if_a_retry_would_succeed()
    {
        var nas = HostFixtures.Persistent("nas");
        using var rig = new Rig(nas);
        rig.Provisioner.FailWith("nas", new RcloneRcTimeoutException("config/create", TimeSpan.FromSeconds(10)));
        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        Assert.NotNull(rig.Ledger.RefusalFor("nas", RemoteDefinition.Of(nas)));

        // rcd may still apply the request that timed out. A retry now would read the remote back, find it right,
        // confirm it, and be overtaken. So there is no retry until the window has passed.
        rig.Provisioner.Mend("nas");
        rig.Time.Advance(TimeSpan.FromSeconds(5));
        rig.Time.Advance(TimeSpan.FromSeconds(24));
        await rig.Coordinator.WhenIdleAsync();
        Assert.Equal(1, rig.Provisioner.CallsFor("nas"));
        Assert.False(rig.Confirmed(nas));

        rig.Time.Advance(TimeSpan.FromSeconds(1));
        await rig.Coordinator.WhenIdleAsync();

        Assert.Equal(2, rig.Provisioner.CallsFor("nas"));
        Assert.True(rig.Confirmed(nas));
        Assert.Empty(rig.Coordinator.Failures);
    }

    [Fact]
    public async Task A_request_during_the_window_makes_no_call_and_says_why()
    {
        var nas = HostFixtures.Persistent("nas");
        using var rig = new Rig(nas);
        rig.Provisioner.FailWith("nas", new RcloneRcTimeoutException("config/create", TimeSpan.FromSeconds(10)));
        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        rig.Provisioner.Mend("nas");

        // An edit or a resume does not shorten it.
        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);

        Assert.Equal(1, rig.Provisioner.CallsFor("nas"));
        Assert.NotNull(rig.Ledger.RefusalFor("nas", RemoteDefinition.Of(nas)));
        Assert.Contains("timed out", Assert.Single(rig.Coordinator.Failures).Value, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_rejection_rcd_itself_answered_with_does_not_open_a_window()
    {
        var nas = HostFixtures.Persistent("nas");
        using var rig = new Rig(nas);
        rig.Provisioner.FailWith("nas", new RcloneRcException("config/create", 500, "bad parameters"));
        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);

        rig.Provisioner.Mend("nas");
        rig.Time.Advance(TimeSpan.FromSeconds(5));
        await rig.Coordinator.WhenIdleAsync();

        Assert.True(rig.Confirmed(nas));
    }

    [Fact]
    public async Task A_replaced_rcd_ends_the_window_because_its_pending_requests_died_with_it()
    {
        var nas = HostFixtures.Persistent("nas");
        using var rig = new Rig(nas);
        rig.Provisioner.FailWith("nas", new RcloneRcTimeoutException("config/create", TimeSpan.FromSeconds(10)));
        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);

        rig.Healthy = false;
        rig.Coordinator.Invalidate();
        rig.Healthy = true;
        rig.Provisioner.Mend("nas");
        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);

        Assert.True(rig.Confirmed(nas));
    }

    [Fact]
    public async Task A_call_to_the_replaced_rcd_that_times_out_after_the_replacement_still_opens_the_window()
    {
        // A call still connecting when rcd was replaced can be served by the new rcd, so that its timeout says as
        // little about the remote as any other timeout: the generation it was sent to does not matter.
        var old = HostFixtures.Persistent("nas") with { Hostname = "nas.a.example.com" };
        using var rig = new Rig(old);
        rig.Provisioner.FailWith("nas", new RcloneRcTimeoutException("config/create", TimeSpan.FromSeconds(10)));
        var began = rig.Provisioner.Hold("nas");
        _ = rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        await began;
        rig.Provisioner.Mend("nas");

        rig.Healthy = false;
        rig.Coordinator.Invalidate();
        rig.Healthy = true;
        var edited = old with { Hostname = "nas.b.example.com" };
        rig.Store.Set(HostFixtures.Build(HostFixtures.Global(), edited));
        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        Assert.Equal(2, rig.Provisioner.CallsFor("nas"));
        Assert.False(rig.Confirmed(edited));

        rig.Provisioner.Release("nas");
        await rig.Coordinator.WhenCallsSettledAsync();

        // No read-back while the old request could still land.
        Assert.Equal(2, rig.Provisioner.CallsFor("nas"));
        Assert.False(rig.Confirmed(edited));

        rig.Time.Advance(TimeSpan.FromSeconds(30));
        await rig.Coordinator.WhenCallsSettledAsync();
        await rig.Coordinator.WhenIdleAsync();
        Assert.Equal(3, rig.Provisioner.CallsFor("nas"));
        Assert.True(rig.Confirmed(edited));
    }

    [Theory]
    [InlineData(false, HttpRequestError.Unknown, false)] // sent to an rcd still starting: it may be alive and hold the request
    [InlineData(false, HttpRequestError.ConnectionError, true)] // refused: nothing was ever sent
    [InlineData(true, HttpRequestError.Unknown, true)] // sent to a healthy rcd that then went away: its requests died with it
    public async Task A_broken_connection_opens_the_window_unless_the_request_cannot_still_be_applied(
        bool healthyWhenSent, HttpRequestError error, bool confirmedAtOnce)
    {
        var old = HostFixtures.Persistent("nas") with { Hostname = "nas.a.example.com" };
        using var rig = new Rig(old);
        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        Assert.True(rig.Confirmed(old));

        rig.Healthy = healthyWhenSent;
        rig.Provisioner.FailWith("nas", new HttpRequestException(error, "the connection broke"));
        var began = rig.Provisioner.Hold("nas");
        _ = rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        await began;
        rig.Healthy = false;
        rig.Provisioner.Release("nas");
        await rig.Coordinator.WhenCallsSettledAsync();

        rig.Provisioner.Mend("nas");
        rig.Healthy = true;
        var edited = old with { Hostname = "nas.b.example.com" };
        rig.Store.Set(HostFixtures.Build(HostFixtures.Global(), edited));
        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        Assert.Equal(confirmedAtOnce, rig.Confirmed(edited));

        rig.Time.Advance(TimeSpan.FromSeconds(30));
        await rig.Coordinator.WhenCallsSettledAsync();
        await rig.Coordinator.WhenIdleAsync();
        Assert.True(rig.Confirmed(edited));
    }

    [Fact]
    public async Task A_subscriber_that_throws_does_not_end_the_pass_or_skip_the_retry()
    {
        var nas = HostFixtures.Persistent("nas");
        using var rig = new Rig(nas);
        rig.ThrowOnReport = true;
        rig.Provisioner.Fail("nas", "unreachable");

        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);

        // The failure is recorded and the retry is armed although the report threw.
        Assert.Equal("unreachable", Assert.Single(rig.Coordinator.Failures).Value);
        rig.Provisioner.Mend("nas");
        rig.Time.Advance(TimeSpan.FromSeconds(5));
        await rig.Coordinator.WhenIdleAsync();
        Assert.True(rig.Confirmed(nas));

        // And the loop is not left marked as running.
        await rig.Coordinator.RequestAsync(ProvisioningScope.Everything);
        Assert.Equal(3, rig.Provisioner.CallsFor("nas"));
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

        // The call went to the rcd that is gone: whatever it said is about a process that no longer exists. It ran
        // alone, so nothing needs reading back; the recovery's own request does that.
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
