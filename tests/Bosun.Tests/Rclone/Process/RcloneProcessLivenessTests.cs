using Bosun.Rclone;
using Bosun.Rclone.Process;
using Bosun.SystemEventIntegration;
using Bosun.Tests.Configuration.Fakes;
using Bosun.Tests.Rclone.Fakes;
using Bosun.Tests.Rclone.Process.Fakes;
using Bosun.Tests.SystemEventIntegration.Fakes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bosun.Tests.Rclone.Process;

/// <summary>
/// bs-u68d (ADR-020, "an rcd that stops answering is restarted"): while rcd is Healthy,
/// <see cref="RcloneProcessService"/> checks <c>rc/noopauth</c> every 30 s, and after 3 failures in a row
/// kills and restarts it by the crash path. Sleep never counts. No real process, no real HTTP, no real
/// wall-clock wait: <see cref="FakeRcloneProcessLauncher"/>, <see cref="FakeRcloneClient"/>,
/// <see cref="FakeSystemEventSource"/> and <see cref="FakeTimeProvider"/> back everything.
/// </summary>
/// <remarks>
/// Every wait here is for the thing itself (a timer armed for the next check, a call made, a status
/// raised), never a count of yields: the checks run on the thread pool, so how long they take to
/// reach their next await is not knowable. Only assertions that something did NOT happen yield a fixed
/// number of times, where being too short can only let a regression slip through, never fail a correct run.
/// </remarks>
public sealed class RcloneProcessLivenessTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    // -- the happy path -----------------------------------------------------------------------

    [Fact]
    public async Task A_healthy_rcd_that_answers_every_check_is_never_restarted()
    {
        await using var h = await Harness.StartedAsync();

        for (var i = 0; i < 10; i++)
        {
            await h.RunCheckAsync();
        }

        Assert.Equal(10, h.Client.NoopAuthCallCount);
        Assert.Single(h.Launcher.StartCalls);
        Assert.Equal(0, h.First.KillCallCount);
        Assert.Equal(RcloneProcessStatus.Healthy, h.Service.Status);
        Assert.DoesNotContain(h.Changes(), c => c.Status == RcloneProcessStatus.Faulted);

        // The endpoint is pinned: the liveness check is rc/noopauth. core/version was called once, by the start.
        Assert.Single(h.Client.GetVersionCalls);
    }

    [Fact]
    public async Task No_check_runs_before_the_first_interval_and_checks_are_one_interval_apart()
    {
        await using var h = await Harness.StartedAsync();

        h.Time.Advance(Harness.Interval - TimeSpan.FromMilliseconds(1));
        await PumpAsync();
        Assert.Equal(0, h.Client.NoopAuthCallCount);

        h.Time.Advance(TimeSpan.FromMilliseconds(1));
        await h.Client.WhenNoopAuthCallsAtLeastAsync(1).WaitAsync(HangGuard);
        await h.WhenNextCheckArmedAsync();

        h.Time.Advance(Harness.Interval - TimeSpan.FromSeconds(1));
        await PumpAsync();
        Assert.Equal(1, h.Client.NoopAuthCallCount);

        h.Time.Advance(TimeSpan.FromSeconds(1));
        await h.Client.WhenNoopAuthCallsAtLeastAsync(2).WaitAsync(HangGuard);
        Assert.Equal(2, h.Client.NoopAuthCallCount);
    }

    // -- counting -----------------------------------------------------------------------------

    [Fact]
    public async Task Failures_only_count_when_they_are_in_a_row()
    {
        await using var h = await Harness.StartedAsync();

        // fail, fail, ANSWER, fail, fail: the success resets the count, so four failures in five checks restart nothing.
        h.FailNext(2);
        h.AnswerNext();
        h.FailNext(2);
        for (var i = 0; i < 5; i++)
        {
            await h.RunCheckAsync();
        }

        Assert.Single(h.Launcher.StartCalls);
        Assert.DoesNotContain(h.Changes(), c => c.Status == RcloneProcessStatus.Faulted);

        // ... and one more failure makes the third in a row, which does.
        h.FailNext(1);
        var faulted = h.NextChange(c => c.Status == RcloneProcessStatus.Faulted);
        await h.AdvanceIntervalAsync();
        var change = await faulted;

        Assert.Equal(RcloneProcessFaultKind.StoppedAnswering, change.FaultKind);
    }

    [Fact]
    public async Task Three_failed_checks_in_a_row_kill_rcd_and_restart_it_by_the_crash_path()
    {
        await using var h = await Harness.StartedAsync();
        h.FailNext(3);

        await h.RunCheckAsync();
        await h.RunCheckAsync();
        var faulted = h.NextChange(c => c.Status == RcloneProcessStatus.Faulted);
        await h.AdvanceIntervalAsync();
        var change = await faulted;

        Assert.Equal(RcloneProcessFaultKind.StoppedAnswering, change.FaultKind);
        Assert.Contains("stopped answering", change.Detail);
        Assert.Contains("3 checks in a row", change.Detail);
        Assert.Contains("30 s apart", change.Detail);
        Assert.Contains("connection refused", change.Detail);
        Assert.Contains("restarting", change.Detail);

        // The old process is killed, and nothing is relaunched before RestartDelay.
        await h.WhenRestartDelayArmedAsync();
        Assert.Equal(1, h.First.KillCallCount);
        Assert.Single(h.Launcher.StartCalls);
        Assert.Equal(RcloneProcessStatus.Faulted, h.Service.Status);

        // After RestartDelay a new process is launched and, once healthy, the Healthy transition is raised again:
        // that transition is what makes StartupOrchestrator reconcile every host from scratch.
        await h.RestartAfterAsync();

        Assert.Equal(2, h.Launcher.StartCalls.Count);
        Assert.Equal(RcloneProcessStatus.Healthy, h.Service.Status);
        Assert.Equal(2, h.Changes().Count(c => c.Status == RcloneProcessStatus.Healthy));
        Assert.Equal(1, h.Changes().Count(c => c.Status == RcloneProcessStatus.Faulted));
    }

    [Fact]
    public async Task After_a_liveness_restart_the_count_starts_from_zero_for_the_new_process()
    {
        await using var h = await Harness.StartedAsync();
        h.FailNext(3);
        await h.RunCheckAsync();
        await h.RunCheckAsync();
        var faulted = h.NextChange(c => c.Status == RcloneProcessStatus.Faulted);
        await h.AdvanceIntervalAsync();
        await faulted;
        await h.WhenRestartDelayArmedAsync();
        await h.RestartAfterAsync();

        // Two failures on the new process: had the old count survived, the first of them would restart it.
        h.FailNext(2);
        await h.RunCheckAsync();
        await h.RunCheckAsync();

        Assert.Equal(2, h.Launcher.StartCalls.Count);
        Assert.Equal(1, h.Changes().Count(c => c.Status == RcloneProcessStatus.Faulted));

        // A third in a row on the new process does restart it.
        h.FailNext(1);
        var again = h.NextChange(c => c.Status == RcloneProcessStatus.Faulted);
        await h.AdvanceIntervalAsync();
        Assert.Equal(RcloneProcessFaultKind.StoppedAnswering, (await again).FaultKind);
    }

    // -- timeouts -----------------------------------------------------------------------------

    [Fact]
    public async Task A_check_that_times_out_counts_as_a_failure()
    {
        await using var h = await Harness.StartedAsync();
        h.HangNext(3);

        await h.RunHangingCheckAsync();
        await h.WhenNextCheckArmedAsync();
        await h.RunHangingCheckAsync();
        await h.WhenNextCheckArmedAsync();
        Assert.DoesNotContain(h.Changes(), c => c.Status == RcloneProcessStatus.Faulted);

        var faulted = h.NextChange(c => c.Status == RcloneProcessStatus.Faulted);
        await h.RunHangingCheckAsync();
        var change = await faulted;

        Assert.Equal(RcloneProcessFaultKind.StoppedAnswering, change.FaultKind);
        Assert.Contains("no response within 10 s", change.Detail);
    }

    [Fact]
    public async Task A_slow_check_that_answers_inside_the_timeout_is_a_success()
    {
        await using var h = await Harness.StartedAsync();
        h.FailNext(2);
        await h.RunCheckAsync();
        await h.RunCheckAsync();

        // The third check takes 9 s of the 10 s allowed, then answers.
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Client.EnqueueNoopAuthScript(_ => answer.Task);
        var calls = h.Client.NoopAuthCallCount + 1;
        await h.WhenNextCheckArmedAsync();
        h.Time.Advance(Harness.Interval);
        await h.Client.WhenNoopAuthCallsAtLeastAsync(calls).WaitAsync(HangGuard);
        h.Time.Advance(TimeSpan.FromSeconds(9));
        answer.SetResult();
        await h.WhenNextCheckArmedAsync();

        // It reset the count: two more failures after it restart nothing.
        h.FailNext(2);
        await h.RunCheckAsync();
        await h.RunCheckAsync();

        Assert.DoesNotContain(h.Changes(), c => c.Status == RcloneProcessStatus.Faulted);
        Assert.Single(h.Launcher.StartCalls);
    }

    // -- sleep never counts -------------------------------------------------------------------

    [Fact]
    public async Task No_check_runs_while_the_machine_is_suspended_and_the_first_one_after_a_resume_is_a_full_interval_later()
    {
        await using var h = await Harness.StartedAsync();

        h.Events.RaiseSuspend();
        h.Time.Advance(TimeSpan.FromHours(1));
        await PumpAsync();
        Assert.Equal(0, h.Client.NoopAuthCallCount);

        h.Events.RaiseResume();
        await h.WhenNextCheckArmedAsync();
        h.Time.Advance(Harness.Interval - TimeSpan.FromSeconds(1));
        await PumpAsync();
        Assert.Equal(0, h.Client.NoopAuthCallCount);

        h.Time.Advance(TimeSpan.FromSeconds(1));
        await h.Client.WhenNoopAuthCallsAtLeastAsync(1).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_resume_starts_the_interval_again_even_without_a_suspend_before_it()
    {
        await using var h = await Harness.StartedAsync();

        // 20 s into the first interval: the check would have run 10 s from now.
        h.Time.Advance(TimeSpan.FromSeconds(20));
        h.Events.RaiseResume();
        await h.WhenNextCheckArmedAsync();

        h.Time.Advance(Harness.Interval - TimeSpan.FromSeconds(1));
        await PumpAsync();
        Assert.Equal(0, h.Client.NoopAuthCallCount);

        h.Time.Advance(TimeSpan.FromSeconds(1));
        await h.Client.WhenNoopAuthCallsAtLeastAsync(1).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task Failures_before_a_suspend_do_not_carry_over_to_after_the_resume()
    {
        await using var h = await Harness.StartedAsync();
        h.FailNext(2);
        await h.RunCheckAsync();
        await h.RunCheckAsync();

        h.Events.RaiseSuspend();
        h.Events.RaiseResume();
        await h.WhenNextCheckArmedAsync();

        // Two more failures: four in all, but never three in a row since the resume.
        h.FailNext(2);
        await h.RunCheckAsync();
        await h.RunCheckAsync();

        Assert.Single(h.Launcher.StartCalls);
        Assert.Equal(0, h.First.KillCallCount);
        Assert.DoesNotContain(h.Changes(), c => c.Status == RcloneProcessStatus.Faulted);
    }

    [Fact]
    public async Task A_check_cancelled_by_a_suspend_is_not_a_failure()
    {
        await using var h = await Harness.StartedAsync();
        h.FailNext(2);
        await h.RunCheckAsync();
        await h.RunCheckAsync();

        // The third check hangs, then the suspend arrives while it is in flight.
        h.HangNext(1);
        var calls = h.Client.NoopAuthCallCount + 1;
        await h.WhenNextCheckArmedAsync();
        h.Time.Advance(Harness.Interval);
        await h.Client.WhenNoopAuthCallsAtLeastAsync(calls).WaitAsync(HangGuard);
        h.Events.RaiseSuspend();
        h.Events.RaiseResume();
        await h.WhenNextCheckArmedAsync();

        h.FailNext(2);
        await h.RunCheckAsync();
        await h.RunCheckAsync();

        Assert.DoesNotContain(h.Changes(), c => c.Status == RcloneProcessStatus.Faulted);
        Assert.Single(h.Launcher.StartCalls);
    }

    [Fact]
    public async Task A_check_in_flight_when_the_suspend_arrives_does_not_count_even_if_it_then_fails()
    {
        await using var h = await Harness.StartedAsync();
        h.FailNext(2);
        await h.RunCheckAsync();
        await h.RunCheckAsync();

        // A call that ignores its token and fails only after the suspend: the third failure in a row, were it counted.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Client.EnqueueNoopAuthScript(async _ =>
        {
            started.SetResult();
            await release.Task;
            throw new HttpRequestException("connection refused");
        });
        await h.WhenNextCheckArmedAsync();
        h.Time.Advance(Harness.Interval);
        await started.Task.WaitAsync(HangGuard);

        h.Events.RaiseSuspend();
        release.SetResult();
        await PumpAsync();
        Assert.DoesNotContain(h.Changes(), c => c.Status == RcloneProcessStatus.Faulted);
        Assert.Equal(0, h.First.KillCallCount);

        h.Events.RaiseResume();
        await h.WhenNextCheckArmedAsync();
        Assert.DoesNotContain(h.Changes(), c => c.Status == RcloneProcessStatus.Faulted);
        Assert.Single(h.Launcher.StartCalls);
    }

    // -- the loop's own cancellation ----------------------------------------------------------

    [Fact]
    public async Task RestartAsync_during_a_check_in_flight_counts_no_failure_and_starts_the_new_process_at_zero()
    {
        await using var h = await Harness.StartedAsync();
        h.FailNext(2);
        await h.RunCheckAsync();
        await h.RunCheckAsync();
        h.HangNext(1);
        var calls = h.Client.NoopAuthCallCount + 1;
        await h.WhenNextCheckArmedAsync();
        h.Time.Advance(Harness.Interval);
        await h.Client.WhenNoopAuthCallsAtLeastAsync(calls).WaitAsync(HangGuard);

        var restarted = await h.Service.RestartAsync().WaitAsync(HangGuard);

        Assert.True(restarted);
        Assert.Equal(2, h.Launcher.StartCalls.Count);
        Assert.Equal(1, h.First.KillCallCount);
        Assert.DoesNotContain(h.Changes(), c => c.FaultKind == RcloneProcessFaultKind.StoppedAnswering);
        Assert.DoesNotContain(h.Changes(), c => c.Status == RcloneProcessStatus.Faulted);

        // Two failures on the new process do not restart it: the count was not carried over.
        await h.WhenNextCheckArmedAsync();
        h.FailNext(2);
        await h.RunCheckAsync();
        await h.RunCheckAsync();
        Assert.DoesNotContain(h.Changes(), c => c.Status == RcloneProcessStatus.Faulted);
        Assert.Equal(2, h.Launcher.StartCalls.Count);
    }

    [Fact]
    public async Task StopAsync_during_a_check_in_flight_counts_no_failure_and_restarts_nothing()
    {
        await using var h = await Harness.StartedAsync();
        h.FailNext(2);
        await h.RunCheckAsync();
        await h.RunCheckAsync();
        h.HangNext(1);
        var calls = h.Client.NoopAuthCallCount + 1;
        await h.WhenNextCheckArmedAsync();
        h.Time.Advance(Harness.Interval);
        await h.Client.WhenNoopAuthCallsAtLeastAsync(calls).WaitAsync(HangGuard);

        await h.Service.StopAsync(CancellationToken.None).WaitAsync(HangGuard);

        Assert.Equal(RcloneProcessStatus.Stopped, h.Service.Status);
        Assert.Equal(1, h.First.KillCallCount);
        Assert.DoesNotContain(h.Changes(), c => c.Status == RcloneProcessStatus.Faulted);

        h.Time.Advance(TimeSpan.FromHours(1));
        await PumpAsync();
        Assert.Single(h.Launcher.StartCalls);
        Assert.Equal(calls, h.Client.NoopAuthCallCount);
    }

    // -- the process exits during a check -----------------------------------------------------

    [Fact]
    public async Task A_process_that_exits_during_a_check_in_flight_is_restarted_exactly_once_as_a_crash()
    {
        await using var h = await Harness.StartedAsync();
        h.FailNext(2);
        await h.RunCheckAsync();
        await h.RunCheckAsync();
        h.HangNext(1);
        var calls = h.Client.NoopAuthCallCount + 1;
        await h.WhenNextCheckArmedAsync();
        h.Time.Advance(Harness.Interval);
        await h.Client.WhenNoopAuthCallsAtLeastAsync(calls).WaitAsync(HangGuard);

        h.First.SimulateExit(1);
        await h.WhenRestartDelayArmedAsync();
        await h.RestartAfterAsync();

        Assert.Equal(2, h.Launcher.StartCalls.Count);
        var faults = h.Changes().Where(c => c.Status == RcloneProcessStatus.Faulted).ToList();
        var fault = Assert.Single(faults);
        Assert.Equal(RcloneProcessFaultKind.ProcessExitedUnexpectedly, fault.FaultKind);
    }

    [Fact]
    public async Task A_check_that_fails_only_after_the_process_exited_is_the_exit_not_a_third_failure()
    {
        await using var h = await Harness.StartedAsync();
        h.FailNext(2);
        await h.RunCheckAsync();
        await h.RunCheckAsync();

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Client.EnqueueNoopAuthScript(async _ =>
        {
            started.SetResult();
            await release.Task;
            throw new HttpRequestException("connection refused");
        });
        await h.WhenNextCheckArmedAsync();
        h.Time.Advance(Harness.Interval);
        await started.Task.WaitAsync(HangGuard);

        h.First.SimulateExit(1);
        release.SetResult();
        await h.WhenRestartDelayArmedAsync();
        await h.RestartAfterAsync();

        Assert.Equal(2, h.Launcher.StartCalls.Count);
        var fault = Assert.Single(h.Changes(), c => c.Status == RcloneProcessStatus.Faulted);
        Assert.Equal(RcloneProcessFaultKind.ProcessExitedUnexpectedly, fault.FaultKind);
    }

    // -- helpers ------------------------------------------------------------------------------

    /// <summary>Yields a fixed number of times. Only for asserting that something did NOT happen.</summary>
    private static async Task PumpAsync()
    {
        for (var i = 0; i < 200; i++)
        {
            await Task.Yield();
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
        public static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(10);
        public static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(2);

        private readonly object _gate = new();
        private readonly List<RcloneProcessStatusChangedEventArgs> _changes = [];
        private readonly List<(Func<RcloneProcessStatusChangedEventArgs, bool> Predicate, TaskCompletionSource<RcloneProcessStatusChangedEventArgs> Tcs)> _waiters = [];

        public required RcloneProcessService Service { get; init; }
        public required FakeRcloneProcessLauncher Launcher { get; init; }
        public required FakeRcloneClient Client { get; init; }
        public required FakeTimeProvider Time { get; init; }
        public required FakeSystemEventSource Events { get; init; }
        public required FakeRcloneProcessHandle First { get; init; }
        public required FakeRcloneProcessHandle Second { get; init; }

        public static async Task<Harness> StartedAsync()
        {
            var launcher = new FakeRcloneProcessLauncher();
            var first = new FakeRcloneProcessHandle();
            var second = new FakeRcloneProcessHandle();
            launcher.EnqueueSuccess(first);
            launcher.EnqueueSuccess(second);
            var client = new FakeRcloneClient();
            var time = new FakeTimeProvider();
            var events = new FakeSystemEventSource();
            var service = new RcloneProcessService(
                launcher,
                client,
                new RcloneProcessServiceOptions
                {
                    RcloneRcPort = 5572,
                    RcloneConfigPath = @"C:\fixture\rclone.conf",
                    RestartDelay = RestartDelay,
                    HealthCheckTimeout = TimeSpan.FromSeconds(10),
                    HealthCheckPollInterval = TimeSpan.FromMilliseconds(100),
                    StopTimeout = TimeSpan.FromSeconds(5),
                    LivenessCheckInterval = Interval,
                    LivenessCheckTimeout = CheckTimeout,
                    LivenessFailuresBeforeRestart = 3,
                },
                time,
                NullLogger<RcloneProcessService>.Instance,
                new RcloneRcCredential("bosun-test-user", "bosun-test-pass"),
                portGuard: null,
                executableResolver: null,
                systemEvents: events);

            var harness = new Harness
            {
                Service = service, Launcher = launcher, Client = client, Time = time, Events = events, First = first, Second = second,
            };
            service.StatusChanged += harness.OnStatusChanged;

            await service.StartAsync(CancellationToken.None);
            Assert.Equal(RcloneProcessStatus.Healthy, service.Status);
            await harness.WhenNextCheckArmedAsync();
            return harness;
        }

        public async ValueTask DisposeAsync()
        {
            await Service.StopAsync(CancellationToken.None).WaitAsync(HangGuard);
            await Service.DisposeAsync();
        }

        public List<RcloneProcessStatusChangedEventArgs> Changes()
        {
            lock (_gate)
            {
                return [.. _changes];
            }
        }

        private void OnStatusChanged(object? sender, RcloneProcessStatusChangedEventArgs e)
        {
            List<TaskCompletionSource<RcloneProcessStatusChangedEventArgs>> satisfied = [];
            lock (_gate)
            {
                _changes.Add(e);
                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (_waiters[i].Predicate(e))
                    {
                        satisfied.Add(_waiters[i].Tcs);
                        _waiters.RemoveAt(i);
                    }
                }
            }

            foreach (var tcs in satisfied)
            {
                tcs.TrySetResult(e);
            }
        }

        /// <summary>Completes with the next status change that satisfies <paramref name="predicate"/>. Call BEFORE causing it.</summary>
        public Task<RcloneProcessStatusChangedEventArgs> NextChange(Func<RcloneProcessStatusChangedEventArgs, bool> predicate)
        {
            var tcs = new TaskCompletionSource<RcloneProcessStatusChangedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                _waiters.Add((predicate, tcs));
            }

            return tcs.Task.WaitAsync(HangGuard);
        }

        public void FailNext(int count)
        {
            for (var i = 0; i < count; i++)
            {
                Client.EnqueueNoopAuthFailure(new HttpRequestException("connection refused"));
            }
        }

        public void AnswerNext() => Client.EnqueueNoopAuthScript(_ => Task.CompletedTask);

        /// <summary>The next <paramref name="count"/> checks never answer on their own; only the check's own token ends them.</summary>
        public void HangNext(int count)
        {
            for (var i = 0; i < count; i++)
            {
                Client.EnqueueNoopAuthScript(ct => Task.Delay(Timeout.Infinite, ct));
            }
        }

        /// <summary>Completes once the loop has armed the delay for its next check, one interval from now. A check in
        /// flight has a timer of its own (the 10 s timeout), which this window does not match.</summary>
        public Task WhenNextCheckArmedAsync()
        {
            var now = Time.GetUtcNow();
            return Time.WhenTimerDueWithinAsync(now + Interval - TimeSpan.FromMilliseconds(1), now + Interval).WaitAsync(HangGuard);
        }

        public Task WhenRestartDelayArmedAsync()
        {
            var now = Time.GetUtcNow();
            return Time.WhenTimerDueWithinAsync(now + RestartDelay - TimeSpan.FromMilliseconds(1), now + RestartDelay).WaitAsync(HangGuard);
        }

        /// <summary>Lets the pending delay run out, so the check starts.</summary>
        public async Task AdvanceIntervalAsync()
        {
            await WhenNextCheckArmedAsync();
            Time.Advance(Interval);
        }

        /// <summary>One check that answers or fails at once: advances to it, waits for the call, then for the loop to arm the next.</summary>
        public async Task RunCheckAsync()
        {
            var calls = Client.NoopAuthCallCount + 1;
            await AdvanceIntervalAsync();
            await Client.WhenNoopAuthCallsAtLeastAsync(calls).WaitAsync(HangGuard);
            await WhenNextCheckArmedAsync();
        }

        /// <summary>One check that hangs until its 10 s timeout: advances to it, waits for the call, then runs out the timeout.</summary>
        public async Task RunHangingCheckAsync()
        {
            var calls = Client.NoopAuthCallCount + 1;
            await AdvanceIntervalAsync();
            await Client.WhenNoopAuthCallsAtLeastAsync(calls).WaitAsync(HangGuard);
            Time.Advance(CheckTimeout);
        }

        /// <summary>From "waiting out RestartDelay" to "relaunched, Healthy, and the next check armed".</summary>
        public async Task RestartAfterAsync()
        {
            var healthy = NextChange(c => c.Status == RcloneProcessStatus.Healthy);
            Time.Advance(RestartDelay);
            await healthy;
            await WhenNextCheckArmedAsync();
        }
    }
}
