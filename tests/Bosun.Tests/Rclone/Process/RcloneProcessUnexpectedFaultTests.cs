using System.ComponentModel;
using Bosun.Rclone;
using Bosun.Rclone.Process;
using Bosun.Tests.Configuration.Fakes;
using Bosun.Tests.Rclone.Fakes;
using Bosun.Tests.Rclone.Process.Fakes;
using Microsoft.Extensions.Logging;

namespace Bosun.Tests.Rclone.Process;

/// <summary>
/// bs-qdry: <see cref="RcloneProcessService"/>'s supervise loop survives an unexpected error, cleans up the
/// process handles it drops, and says so when a process will not confirm its exit. No real process, no real HTTP, no real wait:
/// <see cref="FakeRcloneProcessLauncher"/>, <see cref="FakeRcloneClient"/> and <see cref="FakeTimeProvider"/>.
/// </summary>
/// <remarks>
/// RcloneProcessService's liveness check is switched off here (<c>LivenessCheckInterval = 0</c>): its 30 s
/// delay timer would otherwise be armed beside the restart-delay timer these tests wait for (bs-3awe).
/// </remarks>
public sealed class RcloneProcessUnexpectedFaultTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(2);

    // -- an unexpected error ends one pass, not the supervision ---------------------------------

    [Fact]
    public async Task An_unexpected_exception_in_a_start_attempt_is_logged_published_as_a_fault_and_supervision_continues()
    {
        await using var h = new Harness();
        var first = new FakeRcloneProcessHandle();
        var third = new FakeRcloneProcessHandle();
        h.Launcher.EnqueueSuccess(first);
        h.Launcher.EnqueueException(new InvalidOperationException("the launcher blew up"));
        h.Launcher.EnqueueSuccess(third);
        await h.Service.StartAsync(CancellationToken.None);
        Assert.Equal(RcloneProcessStatus.Healthy, h.Service.Status);

        first.SimulateExit(1);
        var faulted = h.NextChange(c => c.FaultKind == RcloneProcessFaultKind.SupervisionFailed);
        await h.AdvanceRestartDelayAsync();
        var fault = await faulted;

        // Published: a fault with its own kind and the cause, which closes the mounting gate.
        Assert.Equal(RcloneProcessStatus.Faulted, fault.Status);
        Assert.Contains("the launcher blew up", fault.Detail);
        Assert.Equal(RcloneProcessFaultKind.SupervisionFailed, h.Service.FaultKind);

        // Logged, with the exception.
        var error = Assert.Single(h.Log.Entries, e => e.Level == LogLevel.Error);
        Assert.IsType<InvalidOperationException>(error.Exception);

        // Supervision continued: the loop waits out the delay again and starts a process.
        var healthyAgain = h.NextChange(c => c.Status == RcloneProcessStatus.Healthy);
        await h.AdvanceRestartDelayAsync();
        await healthyAgain;
        Assert.Equal(3, h.Launcher.StartCalls.Count);
        Assert.Equal(RcloneProcessStatus.Healthy, h.Service.Status);
        Assert.Equal(RcloneProcessFaultKind.None, h.Service.FaultKind);
    }

    [Fact]
    public async Task An_unexpected_exception_in_the_first_start_does_not_leave_rcd_unsupervised()
    {
        await using var h = new Harness();
        h.Launcher.EnqueueException(new NotSupportedException("first start"));
        var handle = new FakeRcloneProcessHandle();
        h.Launcher.EnqueueSuccess(handle);

        await h.Service.StartAsync(CancellationToken.None);

        Assert.Equal(RcloneProcessStatus.Faulted, h.Service.Status);
        Assert.Equal(RcloneProcessFaultKind.SupervisionFailed, h.Service.FaultKind);

        var healthy = h.NextChange(c => c.Status == RcloneProcessStatus.Healthy);
        await h.AdvanceRestartDelayAsync();
        await healthy;
        Assert.Equal(RcloneProcessStatus.Healthy, h.Service.Status);
    }

    [Fact]
    public async Task An_error_that_repeats_waits_the_restart_delay_between_attempts_and_is_logged_once()
    {
        await using var h = new Harness();
        for (var i = 0; i < 4; i++)
        {
            h.Launcher.EnqueueException(new InvalidOperationException("same every time"));
        }

        await h.Service.StartAsync(CancellationToken.None);
        Assert.Single(h.Launcher.StartCalls);

        // Not a hot loop: nothing more happens until the delay has run out.
        h.Time.Advance(RestartDelay - TimeSpan.FromMilliseconds(1));
        await PumpAsync();
        Assert.Single(h.Launcher.StartCalls);

        for (var attempt = 2; attempt <= 4; attempt++)
        {
            var next = h.NextChange(c => c.FaultKind == RcloneProcessFaultKind.SupervisionFailed);
            await h.AdvanceRestartDelayAsync(attempt == 2 ? TimeSpan.FromMilliseconds(1) : RestartDelay);
            await next;
            Assert.Equal(attempt, h.Launcher.StartCalls.Count);
        }

        // One full report for the same fault, not one per attempt (bs-qcs).
        Assert.Single(h.Log.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task Restart_rclone_works_after_an_unexpected_error_in_the_loop()
    {
        await using var h = new Harness();
        var first = new FakeRcloneProcessHandle();
        h.Launcher.EnqueueSuccess(first);
        h.Launcher.EnqueueException(new InvalidOperationException("boom"));
        var restartedHandle = new FakeRcloneProcessHandle();
        h.Launcher.EnqueueSuccess(restartedHandle);
        await h.Service.StartAsync(CancellationToken.None);

        // The fault happens inside the supervise loop (a crash restart whose launch throws), not in the first start.
        first.SimulateExit(1);
        var faulted = h.NextChange(c => c.FaultKind == RcloneProcessFaultKind.SupervisionFailed);
        await h.AdvanceRestartDelayAsync();
        await faulted;

        var restarted = await h.Service.RestartAsync().WaitAsync(HangGuard);

        Assert.True(restarted);
        Assert.Equal(RcloneProcessStatus.Healthy, h.Service.Status);
        Assert.Equal(3, h.Launcher.StartCalls.Count);
    }

    [Fact]
    public async Task Restart_rclone_works_after_an_unexpected_error_in_the_first_start()
    {
        await using var h = new Harness();
        h.Launcher.EnqueueException(new InvalidOperationException("boom"));
        h.Launcher.EnqueueSuccess(new FakeRcloneProcessHandle());
        await h.Service.StartAsync(CancellationToken.None);
        Assert.Equal(RcloneProcessFaultKind.SupervisionFailed, h.Service.FaultKind);

        var restarted = await h.Service.RestartAsync().WaitAsync(HangGuard);

        Assert.True(restarted);
        Assert.Equal(RcloneProcessStatus.Healthy, h.Service.Status);
        Assert.Equal(2, h.Launcher.StartCalls.Count);
    }

    [Fact]
    public async Task Shutdown_completes_after_an_unexpected_error_in_the_loop()
    {
        await using var h = new Harness();
        var first = new FakeRcloneProcessHandle();
        h.Launcher.EnqueueSuccess(first);
        h.Launcher.EnqueueException(new InvalidOperationException("boom"));
        await h.Service.StartAsync(CancellationToken.None);
        first.SimulateExit(1);
        var faulted = h.NextChange(c => c.FaultKind == RcloneProcessFaultKind.SupervisionFailed);
        await h.AdvanceRestartDelayAsync();
        await faulted;

        await h.Service.StopAsync(CancellationToken.None).WaitAsync(HangGuard);

        Assert.Equal(RcloneProcessStatus.Stopped, h.Service.Status);
    }

    [Fact]
    public async Task A_stray_cancellation_that_is_not_the_shutdown_is_a_fault_not_the_end_of_supervision()
    {
        // ADR-020: a TaskCanceledException read as "shutting down" is what silently ended a loop before.
        await using var h = new Harness();
        h.Launcher.EnqueueException(new TaskCanceledException("an HttpClient timeout, say"));
        var handle = new FakeRcloneProcessHandle();
        h.Launcher.EnqueueSuccess(handle);

        await h.Service.StartAsync(CancellationToken.None);
        Assert.Equal(RcloneProcessFaultKind.SupervisionFailed, h.Service.FaultKind);

        var healthy = h.NextChange(c => c.Status == RcloneProcessStatus.Healthy);
        await h.AdvanceRestartDelayAsync();
        await healthy;
    }

    [Fact]
    public async Task A_status_subscriber_that_throws_neither_stops_the_others_nor_the_supervision()
    {
        await using var h = new Harness();
        var heard = new List<RcloneProcessStatus>();
        h.Service.StatusChanged += (_, e) => throw new InvalidOperationException("a bad subscriber");
        h.Service.StatusChanged += (_, e) => heard.Add(e.Status);
        var first = new FakeRcloneProcessHandle();
        var second = new FakeRcloneProcessHandle();
        h.Launcher.EnqueueSuccess(first);
        h.Launcher.EnqueueSuccess(second);

        await h.Service.StartAsync(CancellationToken.None);

        // The Healthy event is what makes the supervisor reconcile; the second subscriber still got it.
        Assert.Contains(RcloneProcessStatus.Healthy, heard);
        Assert.Equal(RcloneProcessStatus.Healthy, h.Service.Status);
        Assert.Equal(RcloneProcessFaultKind.None, h.Service.FaultKind);
        Assert.Contains(h.Log.Entries, e => e.Level == LogLevel.Error && e.Exception is InvalidOperationException);

        // And rcd is still supervised: a crash is still restarted.
        first.SimulateExit(1);
        await h.WhenRestartTimerArmedAsync();
        var healthyAgain = h.NextChange(c => c.Status == RcloneProcessStatus.Healthy);
        h.Time.Advance(RestartDelay);
        await healthyAgain;
        Assert.Equal(2, h.Launcher.StartCalls.Count);
    }

    // -- handles ------------------------------------------------------------------------------

    [Fact]
    public async Task A_process_that_never_became_healthy_is_killed_and_its_handle_released()
    {
        await using var h = new Harness(healthCheckTimeout: TimeSpan.FromMilliseconds(100), healthCheckPollInterval: TimeSpan.FromSeconds(1));
        var handle = new FakeRcloneProcessHandle();
        h.Launcher.EnqueueSuccess(handle);
        h.Client.EnqueueVersionFailure(new InvalidOperationException("not answering yet"));

        await h.Service.StartAsync(CancellationToken.None);

        Assert.Equal(RcloneProcessFaultKind.HealthCheckFailed, h.Service.FaultKind);
        Assert.Equal(1, handle.KillCallCount);
        Assert.True(handle.Disposed);
    }

    [Fact]
    public async Task A_process_that_exited_on_its_own_has_its_handle_released()
    {
        await using var h = new Harness();
        var first = new FakeRcloneProcessHandle();
        h.Launcher.EnqueueSuccess(first);
        await h.Service.StartAsync(CancellationToken.None);

        first.SimulateExit(3);
        await h.WhenRestartTimerArmedAsync();

        Assert.True(first.Disposed);
        Assert.Equal(0, first.KillCallCount);
    }

    [Fact]
    public async Task A_kill_that_throws_does_not_stop_the_shutdown_and_is_logged()
    {
        await using var h = new Harness(stopTimeout: TimeSpan.FromMilliseconds(50));
        var handle = new StubbornHandle { KillThrows = new Win32Exception(5, "Access is denied") };
        h.Launcher.EnqueueSuccess(handle);
        await h.Service.StartAsync(CancellationToken.None);

        var stop = h.Service.StopAsync(CancellationToken.None);
        await h.Time.AdvanceUntilCompleteAsync(stop, TimeSpan.FromMilliseconds(50));
        await stop.WaitAsync(HangGuard);

        Assert.Equal(RcloneProcessStatus.Stopped, h.Service.Status);
        Assert.Equal(1, handle.KillCalls);
        Assert.True(handle.Disposed);
        Assert.Contains(h.Log.Entries, e => e.Level == LogLevel.Warning && e.Exception is Win32Exception);
    }

    [Fact]
    public async Task A_process_that_does_not_confirm_its_exit_is_reported()
    {
        await using var h = new Harness(stopTimeout: TimeSpan.FromMilliseconds(50));
        var handle = new StubbornHandle();
        h.Launcher.EnqueueSuccess(handle);
        await h.Service.StartAsync(CancellationToken.None);

        var stop = h.Service.StopAsync(CancellationToken.None);
        await h.Time.AdvanceUntilCompleteAsync(stop, TimeSpan.FromMilliseconds(50));
        await stop.WaitAsync(HangGuard);

        Assert.Contains(
            h.Log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("did not confirm exit within", StringComparison.Ordinal));
        Assert.True(handle.Disposed);
    }

    [Fact]
    public async Task A_process_that_confirms_its_exit_is_not_reported_as_one_that_did_not()
    {
        await using var h = new Harness();
        h.Launcher.EnqueueSuccess(new FakeRcloneProcessHandle());
        await h.Service.StartAsync(CancellationToken.None);

        await h.Service.StopAsync(CancellationToken.None).WaitAsync(HangGuard);

        Assert.DoesNotContain(h.Log.Entries, e => e.Message.Contains("did not confirm exit", StringComparison.Ordinal));
    }

    // -- the restart delay stays fixed ------------------------------------------------------------

    [Fact]
    public async Task An_rcd_that_keeps_stopping_soon_after_it_becomes_healthy_is_restarted_after_the_same_delay_every_time()
    {
        // A delay that grows for a crash loop was considered (bs-qdry) and not added: the fixed delay is the documented
        // behaviour and the whole-application specs assume it. This pins that, so adding one is a deliberate change.
        await using var h = new Harness();
        var handles = Enumerable.Range(0, 7).Select(_ => new FakeRcloneProcessHandle()).ToList();
        handles.ForEach(h.Launcher.EnqueueSuccess);
        await h.Service.StartAsync(CancellationToken.None);

        for (var i = 0; i < 6; i++)
        {
            await h.CrashAndRestartAsync(handles[i], expectedDelay: RestartDelay);
        }
    }

    [Fact]
    public async Task A_start_that_never_became_healthy_keeps_the_fixed_delay()
    {
        await using var h = new Harness();
        for (var i = 0; i < 4; i++)
        {
            h.Launcher.EnqueueLaunchFailure();
        }

        await h.Service.StartAsync(CancellationToken.None);

        for (var attempt = 2; attempt <= 4; attempt++)
        {
            var failed = h.NextChange(c => c.FaultKind == RcloneProcessFaultKind.LaunchFailed);
            await h.WhenRestartTimerArmedAsync();
            h.Time.Advance(RestartDelay);
            await failed;
            Assert.Equal(attempt, h.Launcher.StartCalls.Count);
        }
    }

    // -- helpers --------------------------------------------------------------------------------

    /// <summary>Only for asserting that something did NOT happen: being too short can only let a regression
    /// through, never fail a correct run.</summary>
    private static async Task PumpAsync()
    {
        for (var i = 0; i < 64; i++)
        {
            await Task.Yield();
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly object _gate = new();
        private readonly List<RcloneProcessStatusChangedEventArgs> _changes = [];

        private readonly List<(Func<RcloneProcessStatusChangedEventArgs, bool> Predicate, TaskCompletionSource<RcloneProcessStatusChangedEventArgs> Tcs)> _waiters = [];

        public Harness(
            TimeSpan? healthCheckTimeout = null,
            TimeSpan? healthCheckPollInterval = null,
            TimeSpan? stopTimeout = null)
        {
            Launcher = new FakeRcloneProcessLauncher();
            Client = new FakeRcloneClient();
            Time = new FakeTimeProvider();
            Log = new CapturingLogger();
            Service = new RcloneProcessService(
                Launcher,
                Client,
                new RcloneProcessServiceOptions
                {
                    RcloneRcPort = 5572,
                    RcloneConfigPath = @"C:\fixture\rclone.conf",
                    RestartDelay = RestartDelay,
                    HealthCheckTimeout = healthCheckTimeout ?? TimeSpan.FromSeconds(10),
                    HealthCheckPollInterval = healthCheckPollInterval ?? TimeSpan.FromMilliseconds(100),
                    StopTimeout = stopTimeout ?? TimeSpan.FromSeconds(5),
                    LivenessCheckInterval = TimeSpan.Zero,
                },
                Time,
                Log,
                new RcloneRcCredential("bosun-test-user", "bosun-test-pass"),
                portGuard: null,
                executableResolver: null);
            Service.StatusChanged += OnStatusChanged;
        }

        public RcloneProcessService Service { get; }
        public FakeRcloneProcessLauncher Launcher { get; }
        public FakeRcloneClient Client { get; }
        public FakeTimeProvider Time { get; }
        public CapturingLogger Log { get; }

        public async ValueTask DisposeAsync()
        {
            await Service.StopAsync(CancellationToken.None).WaitAsync(HangGuard);
            await Service.DisposeAsync();
        }

        /// <summary>Completes when the supervise loop is waiting out a restart delay: a timer due within it
        /// exists. Not "any timer" (bs-3awe).</summary>
        public Task WhenRestartTimerArmedAsync()
        {
            var now = Time.GetUtcNow();
            return Time.WhenTimerDueWithinAsync(now, now + RestartDelay).WaitAsync(HangGuard);
        }

        /// <summary>Waits for the restart delay to be armed, then runs the clock out by <paramref name="by"/>
        /// (the configured restart delay by default).</summary>
        public async Task AdvanceRestartDelayAsync(TimeSpan? by = null)
        {
            await WhenRestartTimerArmedAsync();
            Time.Advance(by ?? RestartDelay);
        }

        /// <summary>Crashes <paramref name="handle"/>, checks the loop waits exactly <paramref name="expectedDelay"/>
        /// (one millisecond short is not enough), and returns once the next process is healthy.</summary>
        public async Task CrashAndRestartAsync(FakeRcloneProcessHandle handle, TimeSpan expectedDelay)
        {
            var startsBefore = Launcher.StartCalls.Count;
            handle.SimulateExit(1);
            await WhenRestartTimerArmedAsync();

            Time.Advance(expectedDelay - TimeSpan.FromMilliseconds(1));
            await PumpAsync();
            Assert.Equal(startsBefore, Launcher.StartCalls.Count);

            var healthyAgain = NextChange(c => c.Status == RcloneProcessStatus.Healthy);
            Time.Advance(TimeSpan.FromMilliseconds(1));
            await healthyAgain;
            Assert.Equal(startsBefore + 1, Launcher.StartCalls.Count);
        }

        /// <summary>Completes on the next status change matching <paramref name="predicate"/>. Call BEFORE causing it.</summary>
        public Task<RcloneProcessStatusChangedEventArgs> NextChange(Func<RcloneProcessStatusChangedEventArgs, bool> predicate)
        {
            var tcs = new TaskCompletionSource<RcloneProcessStatusChangedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                _waiters.Add((predicate, tcs));
            }

            return tcs.Task.WaitAsync(HangGuard);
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

            satisfied.ForEach(t => t.TrySetResult(e));
        }
    }

    /// <summary>A handle whose process never exits by itself, even after <see cref="Kill"/>; optionally its
    /// <see cref="Kill"/> throws, as <c>Process.Kill</c> can.</summary>
    private sealed class StubbornHandle : IRcloneProcessHandle
    {
        public Exception? KillThrows { get; init; }
        public int KillCalls { get; private set; }
        public bool Disposed { get; private set; }
        public bool HasExited => false;
        public int? ExitCode => null;
        public event EventHandler? Exited { add { } remove { } }

        public void Kill()
        {
            KillCalls++;
            if (KillThrows is not null)
            {
                throw KillThrows;
            }
        }

        public void Dispose() => Disposed = true;
    }

    internal sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);

    internal sealed class CapturingLogger : ILogger<RcloneProcessService>
    {
        private readonly object _gate = new();
        private readonly List<LogEntry> _entries = [];

        public IReadOnlyList<LogEntry> Entries
        {
            get
            {
                lock (_gate)
                {
                    return [.. _entries];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_gate)
            {
                _entries.Add(new LogEntry(logLevel, formatter(state, exception), exception));
            }
        }
    }
}
