using System.Net.Http;
using Bosun.Logging;
using Bosun.Rclone;
using Bosun.SystemEventIntegration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Bosun.Rclone.Process;

/// <summary>
/// Owns the one long-lived <c>rclone rcd</c> child process (bs-5mt; docs/ARCHITECTURE.md §2,
/// §6). Starts it at launch, health-checks via <c>core/version</c>, restarts it if it dies, and
/// stops it cleanly at exit -- never orphaning it. Restarts it when it dies AND when it stays alive
/// but stops answering (bs-u68d).
/// </summary>
/// <remarks>
/// <para>
/// <b>"Restart on death" without "reconcile mounts from scratch" is worse than not restarting</b>
/// (E3 brief): a freshly restarted <c>rclone rcd</c> knows nothing about any mount Bosun
/// believes is up (<c>mount/listmounts</c> on a new process returns empty), so if nothing
/// reconciles against that fact, in-memory state and reality diverge silently -- exactly the
/// kind of drift Invariant I2 exists to prevent. This class does not itself own mount state
/// (that is E5's <c>IMountSupervisor</c>), so it cannot perform the reconciliation
/// itself. What it DOES do is make "a fresh process just became healthy" an unmissable, typed
/// signal: every transition to <see cref="RcloneProcessStatus.Healthy"/> -- the very first start
/// AND every restart -- raises <see cref="StatusChanged"/>. The supervisor's owner reacts to every
/// such event by reconciling every host from scratch. See the remarks on
/// <see cref="RcloneProcessStatus.Healthy"/>.
/// </para>
/// <para>
/// <b>Retry policy.</b> <see cref="RcloneProcessFaultKind.ExecutableNotFound"/> does not retry:
/// rclone missing (from PATH and from the usual install locations -- see
/// <see cref="RcloneExecutableResolver"/>, bs-64k) will not fix itself, and a tight retry loop
/// against a guaranteed failure would just spam the log without helping anyone -- the actionable
/// message (<see cref="RcloneExecutableNotFoundException"/>, which lists where Bosun looked) is
/// the whole point. Every other fault kind
/// (<see cref="RcloneProcessFaultKind.LaunchFailed"/>, <see cref="RcloneProcessFaultKind.HealthCheckFailed"/>,
/// <see cref="RcloneProcessFaultKind.HealthCheckUnauthorized"/>,
/// <see cref="RcloneProcessFaultKind.ProcessExitedBeforeHealthy"/>,
/// <see cref="RcloneProcessFaultKind.PortHeldByOtherProcess"/>,
/// <see cref="RcloneProcessFaultKind.ProcessExitedUnexpectedly"/>,
/// <see cref="RcloneProcessFaultKind.SupervisionFailed"/>) retries indefinitely until
/// <see cref="StopAsync"/> is called -- these are plausibly transient (antivirus killed it, a
/// momentary port conflict, a slow machine on resume from sleep). The wait before each attempt is always
/// <see cref="RcloneProcessServiceOptions.RestartDelay"/>: a delay that grows for an rcd that keeps crashing was
/// considered (bs-qdry) and not added, because the fixed delay is the documented behaviour and the
/// whole-application specs assume it (ADR-020's bs-qdry amendment).
/// </para>
/// <para>
/// <b>An unexpected error ends one pass, not the supervision (bs-qdry).</b> Any exception other than
/// the loop's own cancellation -- from the launcher, the port guard, a status subscriber, the kill
/// -- is logged, published as <see cref="RcloneProcessFaultKind.SupervisionFailed"/>, and the process
/// that may be running is stopped (I1/I2: <see cref="StatusChanged"/> subscribers learn that rcd is no
/// longer to be trusted, and the mounting gate closes). The loop then waits and tries again, exactly as
/// after a crash. Before this, the first such exception faulted the loop task for good: nothing restarted
/// rcd again, and <see cref="RestartAsync"/> and <see cref="StopAsync"/> rethrew it when they awaited the task.
/// </para>
/// <para>
/// <b>An rcd that stops answering is restarted (bs-u68d; ADR-020, "an rcd that stops answering is
/// restarted").</b> While the status is <see cref="RcloneProcessStatus.Healthy"/>, the supervise loop
/// also asks rcd <c>rc/noopauth</c> every <see cref="RcloneProcessServiceOptions.LivenessCheckInterval"/>
/// (30 s), each check bounded by <see cref="RcloneProcessServiceOptions.LivenessCheckTimeout"/> (10 s). Any
/// failure counts (timeout, refused, HTTP error, 401); one success resets the count; after
/// <see cref="RcloneProcessServiceOptions.LivenessFailuresBeforeRestart"/> (3) in a row the status goes
/// to <see cref="RcloneProcessStatus.Faulted"/> with <see cref="RcloneProcessFaultKind.StoppedAnswering"/>,
/// the process is killed and its exit confirmed, and the loop falls through to the SAME restart path a
/// crash takes (<see cref="RcloneProcessServiceOptions.RestartDelay"/>, then <c>AttemptStartAsync</c>),
/// so the port guard, the Job Object and the <see cref="RcloneProcessStatus.Healthy"/> transition that
/// triggers the reconcile all apply. A restart drops every mount rcd held; I1 still holds, because
/// nothing remounts without a fresh probe. Sleep never counts: with an <see cref="ISystemEventSource"/>
/// the checks stop on a suspend, the count is reset on a suspend and on a resume, and the first check
/// after a resume is one full interval later; a check in flight when either arrives is cancelled and
/// not counted. The check is never made from <see cref="RestartAsync"/> or <see cref="StopAsync"/>:
/// both cancel the loop, which cancels any check in flight without counting it.
/// </para>
/// <para>
/// <b>Lifetime and the rc port (ADR-020 §1-2, bs-772, bs-o5x).</b> The OS ties the child to
/// Bosun's lifetime through a Job Object assigned in <see cref="Win32RcloneProcessLauncher"/>.
/// Before every launch, <see cref="IRcPortGuard"/> checks the rc port: a stale rcd of Bosun's own
/// is killed, anything else holding the port faults with
/// <see cref="RcloneProcessFaultKind.PortHeldByOtherProcess"/>. Every fault message names the
/// REAL cause (HTTP 401 from another process, child exited with code N, port held by PID X, no
/// response); a generic "did not respond" is never used when something better is known.
/// </para>
/// </remarks>
public sealed class RcloneProcessService(
    IRcloneProcessLauncher launcher,
    IRcloneClient client,
    RcloneProcessServiceOptions options,
    TimeProvider timeProvider,
    ILogger<RcloneProcessService> logger,
    RcloneRcCredential credential,
    IRcPortGuard? portGuard = null,
    IRcloneExecutableResolver? executableResolver = null,
    ISystemEventSource? systemEvents = null,
    Func<System.Collections.IDictionary>? environmentVariables = null) : IHostedService, IAsyncDisposable, IRcloneProcessRestarter
{
    private readonly object _gate = new();

    // Serialises RestartAsync callers with each other and with StopAsync, so a restart can never
    // be half-way through launching a process while shutdown is tearing the previous one down.
    private readonly SemaphoreSlim _restartGate = new(1, 1);
    private IRcloneProcessHandle? _handle;
    private CancellationTokenSource? _lifetimeCts;

    // One per supervise loop, linked to _lifetimeCts. RestartAsync cancels just the loop (to stop it
    // racing the restart it is performing) without ending the service's lifetime.
    private CancellationTokenSource? _loopCts;
    private Task? _superviseLoopTask;

    // bs-u68d: sleep must never count against rcd. Suspend and Resume both replace _livenessReset with a
    // fresh source and cancel the old one, which ends the liveness wait or check in flight (not as a
    // failure); _asleep says whether the next wait may start. Both change together under the lock, so the
    // decision to restart rcd (which reads them under the same lock) can never straddle a suspend.
    private readonly object _livenessGate = new();
    private CancellationTokenSource _livenessReset = new();
    private bool _asleep;
    private bool _subscribedToSystemEvents;

    // bs-qcs: the supervise loop retries every RestartDelay forever, so one persistent fault would
    // otherwise write the same Error every few seconds. Faults are logged once, then as a reminder.
    private const string AttemptFaultSource = "rclone rcd start";
    private const string SuperviseFaultSource = "rclone supervision";
    private readonly RepeatingFaultLogger _attemptFaults = new(timeProvider, options.FaultReminderInterval);

    public RcloneProcessStatus Status { get; private set; } = RcloneProcessStatus.Stopped;
    public RcloneProcessFaultKind FaultKind { get; private set; } = RcloneProcessFaultKind.None;
    public string? LastFaultMessage { get; private set; }

    /// <summary>Raised on every status transition, including every <see cref="RcloneProcessStatus.Healthy"/>
    /// transition -- see the class remarks on why that specific transition matters to E5.</summary>
    public event EventHandler<RcloneProcessStatusChangedEventArgs>? StatusChanged;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _lifetimeCts = new CancellationTokenSource();

        // Before the first start, so that this handler runs ahead of SystemEventSupervisorAdapter's (a
        // multicast event runs its handlers in subscription order on one thread, and the adapter subscribes
        // at the end of StartupOrchestrator's sequence). On a suspend the liveness check has then already
        // stopped when the supervisor's drain begins.
        SubscribeToSystemEvents();

        // An unexpected error here must not leave rcd unsupervised: the first start is only the first pass.
        var firstAttemptSucceeded = await AttemptStartGuardedAsync(cancellationToken, announceStarting: true).ConfigureAwait(false);

        // ExecutableNotFound is terminal (see class remarks) -- no supervise loop in that case.
        if (!firstAttemptSucceeded && FaultKind == RcloneProcessFaultKind.ExecutableNotFound)
        {
            return;
        }

        // Everything else -- success, or a retriable fault -- hands off to the background loop,
        // which either waits for the healthy process to exit, or keeps retrying. StartAsync
        // itself must return promptly rather than block host startup on indefinite retries.
        StartSuperviseLoop();
    }

    private void StartSuperviseLoop()
    {
        _loopCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts!.Token);
        _superviseLoopTask = SuperviseAsync(_loopCts.Token);
    }

    /// <summary>
    /// Stops the current <c>rclone rcd</c> and starts a fresh one, on request (bs-aoz, ADR-020
    /// Decision 5 "Restart rclone"). Returns <see langword="true"/> if the new process answered
    /// <c>core/version</c>; <see langword="false"/> if it did not (the fault is on
    /// <see cref="Status"/>/<see cref="FaultKind"/> and the supervise loop keeps retrying a
    /// retriable one, exactly as after a crash) or if the service is not running or is stopping.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>One launch path.</b> The new process comes from <see cref="AttemptStartAsync"/> -- the
    /// same method the first start and every crash restart use -- so the port guard, the Job
    /// Object assignment and the accurate fault messages all apply, and a successful restart ends in
    /// the same <see cref="RcloneProcessStatus.Healthy"/> transition. That transition is what makes
    /// <c>StartupOrchestrator</c> reconcile every host from scratch
    /// (<c>IMountSupervisor.OnRcloneRestartedAsync</c>); this method never tells the supervisor
    /// anything itself, and never mounts or unmounts. The mounts rcd held die with it. Bosun learns
    /// that through the reconciliation against <c>mount/listmounts</c>, not by assuming.
    /// </para>
    /// <para>
    /// <b>Order.</b> (1) the status goes to <see cref="RcloneProcessStatus.Starting"/> first, which
    /// closes the mounting gate before the old process is touched; (2) the supervise loop is
    /// stopped, so it cannot see the kill as an unexpected death and launch a second process;
    /// (3) the old process is killed and its exit confirmed (bounded by
    /// <see cref="RcloneProcessServiceOptions.StopTimeout"/>); (4) only then is the new process
    /// started. A second concurrent call waits for the first.
    /// </para>
    /// </remarks>
    public async Task<bool> RestartAsync(CancellationToken cancellationToken = default)
    {
        var lifetime = _lifetimeCts;
        if (lifetime is null || lifetime.IsCancellationRequested)
        {
            logger.LogWarning("rclone rcd restart requested but the service is not running (or is stopping); ignoring");
            return false;
        }

        await _restartGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (lifetime.IsCancellationRequested)
            {
                logger.LogWarning("rclone rcd restart requested but the service is stopping; ignoring");
                return false;
            }

            logger.LogInformation("Restarting rclone rcd on request (current status {Status})", Status);

            // 1. Close the mounting gate before the old process is touched.
            SetStatus(RcloneProcessStatus.Starting, RcloneProcessFaultKind.None, null);

            // 2. The loop must not observe the kill below as the process dying on its own.
            _loopCts?.Cancel();
            await AwaitSuperviseLoopAsync().ConfigureAwait(false);

            _loopCts?.Dispose();
            _loopCts = null;

            var succeeded = false;
            try
            {
                // 3. The old process, if any, is gone before the new one exists.
                await KillAndConfirmExitAsync(cancellationToken).ConfigureAwait(false);

                // 4. The one launch path. Linked so shutdown (the lifetime) and the caller can both stop it.
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
                succeeded = await AttemptStartGuardedAsync(attemptCts.Token, announceStarting: false).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Shutdown or the caller gave up; the finally block decides about the loop.
                logger.LogInformation("rclone rcd restart was cancelled");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Not the attempt itself (AttemptStartGuardedAsync reports that): the kill or the wait before
                // it. The loop still comes back below, so rcd is not left unsupervised.
                RecordUnexpectedFault(ex, "a requested restart");
            }
            finally
            {
                // The loop is what keeps retrying a retriable fault and what notices a later
                // crash, so it always comes back -- except when the fault is terminal
                // (ExecutableNotFound: retrying cannot help) or the service is shutting down.
                var terminal = !succeeded && FaultKind == RcloneProcessFaultKind.ExecutableNotFound;
                if (!terminal && !lifetime.IsCancellationRequested)
                {
                    StartSuperviseLoop();
                }
            }

            if (succeeded)
            {
                logger.LogInformation("rclone rcd restarted and is healthy");
            }
            else
            {
                logger.LogWarning(
                    "rclone rcd restart did not produce a healthy process: {Kind}: {Message}", FaultKind, LastFaultMessage);
            }

            return succeeded;
        }
        finally
        {
            _restartGate.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _lifetimeCts?.Cancel();

        // A restart in flight sees the cancelled lifetime and unwinds; wait for it, so the process
        // it may have just launched is the one KillAndConfirmExitAsync below stops.
        await _restartGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        _restartGate.Release();

        UnsubscribeFromSystemEvents();

        // Deliberately a plain await, not Task.WaitAsync(cancellationToken): empirically,
        // Task.WaitAsync's continuation is not guaranteed to run inline on the thread that
        // completes the antecedent (observed as a genuine, load-dependent race against
        // FakeTimeProvider.Advance() in RcloneProcessServiceTests -- passed in isolation, failed
        // intermittently under full-suite parallel execution), which breaks the deterministic,
        // synchronous-continuation testing style this class and HostProbe both rely on. The loop
        // is expected to unwind quickly once _lifetimeCts is cancelled (WaitForUnexpectedExitAsync
        // reacts to the same token); KillAndConfirmExitAsync below still has its own bounded
        // TimeProvider-driven timeout for the one wait that is genuinely open-ended (the child
        // process confirming exit), so an unbounded wait here does not risk StopAsync hanging.
        await AwaitSuperviseLoopAsync().ConfigureAwait(false);

        await KillAndConfirmExitAsync(cancellationToken).ConfigureAwait(false);
        SetStatus(RcloneProcessStatus.Stopped, RcloneProcessFaultKind.None, null);
    }

    public async ValueTask DisposeAsync()
    {
        UnsubscribeFromSystemEvents();
        _lifetimeCts?.Cancel();
        _lifetimeCts?.Dispose();
        _loopCts?.Dispose();

        IRcloneProcessHandle? handle;
        lock (_gate)
        {
            handle = _handle;
            _handle = null;
        }

        handle?.Dispose();
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>The ongoing supervise loop: while a process is healthy, wait for it to exit
    /// unexpectedly; whenever there is no healthy process, keep retrying (unless the last
    /// attempt was terminal). Runs until <paramref name="cancellationToken"/> fires (from
    /// <see cref="StopAsync"/>). An unexpected exception ends one pass, never the loop (bs-qdry).</summary>
    private async Task SuperviseAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    if (!await SuperviseOnceAsync(cancellationToken).ConfigureAwait(false))
                    {
                        return;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Includes an OperationCanceledException that is NOT ours: that is a bug or a stray
                    // timeout, and reading it as "shutting down" is how ADR-020's incident ended a loop.
                    // The next pass is not Healthy, so it waits the restart delay and tries again.
                    RecordUnexpectedFault(ex, "the supervise loop");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown path.
        }
    }

    /// <summary>One pass of the supervise loop. Returns <see langword="false"/> when supervision must end
    /// (the last attempt was terminal).</summary>
    private async Task<bool> SuperviseOnceAsync(CancellationToken cancellationToken)
    {
        if (Status == RcloneProcessStatus.Healthy)
        {
            var handle = _handle;
            if (handle is null)
            {
                // Should not happen (Healthy implies _handle is set), but fail safe
                // rather than spin.
                await Task.Delay(options.RestartDelay, timeProvider, cancellationToken).ConfigureAwait(false);
                return true;
            }

            var unresponsive = await WaitWhileHealthyAsync(handle, cancellationToken).ConfigureAwait(false);

            if (cancellationToken.IsCancellationRequested)
            {
                return true;
            }

            if (unresponsive is not null)
            {
                // bs-u68d: alive but not answering. Same path as a crash from here: mark it
                // Faulted (which closes the mounting gate), make sure the process is gone, and
                // let the code below wait RestartDelay and call AttemptStartAsync. Never
                // RestartAsync: it awaits this very task.
                var message =
                    $"rclone rcd stopped answering ({options.LivenessFailuresBeforeRestart} checks in a row, " +
                    $"{options.LivenessCheckInterval.TotalSeconds:0.##} s apart; last: {DescribeLivenessFailure(unresponsive)}); restarting";
                logger.LogWarning("{Message}", message);
                SetStatus(RcloneProcessStatus.Faulted, RcloneProcessFaultKind.StoppedAnswering, message);
                await KillAndConfirmExitAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                logger.LogWarning(
                    "rclone rcd exited unexpectedly (exit code {ExitCode}); restarting", handle.ExitCode);
                SetStatus(
                    RcloneProcessStatus.Faulted,
                    RcloneProcessFaultKind.ProcessExitedUnexpectedly,
                    $"rclone rcd exited unexpectedly (exit code {handle.ExitCode}).");

                // The process is gone; its handle (and the output pump behind it) is not, until it is disposed.
                ReleaseHandle(handle);
            }
        }

        await Task.Delay(options.RestartDelay, timeProvider, cancellationToken).ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested)
        {
            return true;
        }

        var succeeded = await AttemptStartAsync(cancellationToken).ConfigureAwait(false);

        // ExecutableNotFound became terminal mid-loop (e.g. rclone was uninstalled between restarts).
        return succeeded || FaultKind != RcloneProcessFaultKind.ExecutableNotFound;
    }

    /// <summary>Waits for the supervise loop to end. It no longer faults (bs-qdry), but a stop or a restart
    /// must complete even if some future change lets one through, so a fault here is logged, never rethrown.</summary>
    private async Task AwaitSuperviseLoopAsync()
    {
        if (_superviseLoopTask is null)
        {
            return;
        }

        try
        {
            await _superviseLoopTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogError(ex, "The rclone supervise loop had ended with an error");
        }
    }

    /// <summary>
    /// One start attempt that cannot throw an unexpected error (bs-qdry): it is logged, rcd is left stopped, and
    /// <see cref="RcloneProcessFaultKind.SupervisionFailed"/> is published, so the caller carries on to its
    /// supervise loop. Cancellation still propagates.
    /// </summary>
    private async Task<bool> AttemptStartGuardedAsync(CancellationToken cancellationToken, bool announceStarting)
    {
        try
        {
            return await AttemptStartAsync(cancellationToken, announceStarting).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RecordUnexpectedFault(ex, "a start attempt");
            return false;
        }
    }

    /// <summary>
    /// Logs an unexpected error, stops whatever process may be running, and publishes
    /// <see cref="RcloneProcessFaultKind.SupervisionFailed"/>. Must not throw: it runs in the one place that
    /// keeps the supervision alive.
    /// </summary>
    private void RecordUnexpectedFault(Exception ex, string where)
    {
        try
        {
            var cause = $"{ex.GetType().Name}: {ex.Message}";
            var message =
                $"rclone supervision hit an unexpected error in {where} ({cause}); " +
                "Bosun stops rclone rcd if it is running and tries again";
            logger.LogRepeatingFault(
                _attemptFaults, SuperviseFaultSource, ex.GetType().FullName ?? ex.GetType().Name, LogLevel.Error, ex,
                message, "rclone supervision", cause, "faults");

            // Whatever was running is of unknown state: not trusted, so not left running (I2's spirit).
            IRcloneProcessHandle? handle;
            lock (_gate)
            {
                handle = _handle;
                _handle = null;
            }

            if (handle is not null)
            {
                KillQuietly(handle);
                DisposeQuietly(handle);
            }

            SetStatus(RcloneProcessStatus.Faulted, RcloneProcessFaultKind.SupervisionFailed, message);
        }
        catch (Exception inner) when (inner is not OutOfMemoryException)
        {
            logger.LogError(inner, "Could not record an unexpected rclone supervision error ({Error})", ex.Message);
        }
    }

    private void KillQuietly(IRcloneProcessHandle handle)
    {
        try
        {
            handle.Kill();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Documented to throw for more than "already exited" (access denied, a descendant that cannot be
            // killed). What matters is whether it exits, which the caller waits for where it matters.
            logger.LogWarning(ex, "Killing rclone rcd failed; it may still be running");
        }
    }

    private void DisposeQuietly(IRcloneProcessHandle handle)
    {
        try
        {
            handle.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogWarning(ex, "Releasing the rclone rcd process handle failed");
        }
    }

    /// <summary>Forgets <paramref name="handle"/> (if it is still the current one) and disposes it. For a
    /// process that has already exited or has just been told to.</summary>
    private void ReleaseHandle(IRcloneProcessHandle handle)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_handle, handle))
            {
                _handle = null;
            }
        }

        DisposeQuietly(handle);
    }

    /// <summary>
    /// While rcd is healthy: waits for it to exit, and meanwhile checks that it still answers
    /// (bs-u68d). Returns <see langword="null"/> when the process exited or <paramref name="cancellationToken"/>
    /// fired (the caller tells them apart by the token and <paramref name="handle"/>), or the last failure
    /// when <see cref="RcloneProcessServiceOptions.LivenessFailuresBeforeRestart"/> checks in a row failed.
    /// </summary>
    /// <remarks>
    /// The exit is signalled the way <see cref="WaitForUnexpectedExitAsync"/> signals it: a
    /// <see cref="TaskCompletionSource"/> completed from <see cref="IRcloneProcessHandle.Exited"/> and
    /// deliberately NOT <c>RunContinuationsAsynchronously</c>, so the loop's resumption stays on the call
    /// stack of whatever raised <c>Exited</c> and a test that calls <c>SimulateExit()</c> sees the loop
    /// already at its restart delay when that call returns. (<c>Task.Delay</c>'s own cancellation does not
    /// give that: its task completes asynchronously, which is why the wait races the delay against this
    /// signal instead of relying on cancelling it.) Only after that does the handler cancel the token that
    /// ends a check in flight. A process that exits while a check is in flight therefore cancels the check,
    /// which is not a failure; the caller then handles the exit, once.
    /// </remarks>
    private async Task<Exception?> WaitWhileHealthyAsync(IRcloneProcessHandle handle, CancellationToken cancellationToken)
    {
        if (handle.HasExited)
        {
            return null;
        }

        var stopped = new TaskCompletionSource();
        using var exitSignal = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        void OnExited(object? sender, EventArgs e)
        {
            stopped.TrySetResult();
            try
            {
                exitSignal.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Wait already over.
            }
        }

        handle.Exited += OnExited;
        try
        {
            if (handle.HasExited)
            {
                return null;
            }

            // Shutdown or a restart: the same signal, so the wait ends without an exception.
            await using var registration = cancellationToken.Register(
                static state => ((TaskCompletionSource)state!).TrySetResult(), stopped);

            if (options.LivenessCheckInterval <= TimeSpan.Zero)
            {
                // Liveness checking switched off: only the process's exit (or shutdown) ends the wait.
                await stopped.Task.ConfigureAwait(false);
                return null;
            }

            var lastFailure = await RunLivenessChecksAsync(stopped.Task, exitSignal.Token).ConfigureAwait(false);

            // A failure that arrives while the process is exiting is the exit, not an unresponsive rcd.
            return lastFailure is not null && !handle.HasExited && !cancellationToken.IsCancellationRequested
                ? lastFailure
                : null;
        }
        finally
        {
            handle.Exited -= OnExited;
        }
    }

    /// <summary>
    /// The liveness loop. Returns the last failure once
    /// <see cref="RcloneProcessServiceOptions.LivenessFailuresBeforeRestart"/> checks in a row have failed
    /// and nothing (a suspend, a resume) interrupted them, or <see langword="null"/> when
    /// <paramref name="stopped"/> completed (the process exited, a restart or the shutdown).
    /// <paramref name="stopToken"/> is cancelled just after that, and ends a check in flight.
    /// </summary>
    private async Task<Exception?> RunLivenessChecksAsync(Task stopped, CancellationToken stopToken)
    {
        var failures = 0;
        Exception? lastFailure = null;
        var threshold = Math.Max(1, options.LivenessFailuresBeforeRestart);

        while (!stopped.IsCompleted)
        {
            CancellationTokenSource reset;
            bool asleep;
            lock (_livenessGate)
            {
                reset = _livenessReset;
                asleep = _asleep;
            }

            // Ends when Suspend or Resume replaces `reset`, or when the caller stops the loop.
            using var epoch = CancellationTokenSource.CreateLinkedTokenSource(stopToken, reset.Token);

            // Asleep: no timer, nothing is checked until the resume cancels this epoch.
            var wait = asleep
                ? Task.Delay(Timeout.Infinite, epoch.Token)
                : Task.Delay(options.LivenessCheckInterval, timeProvider, epoch.Token);
            await Task.WhenAny(wait, stopped).ConfigureAwait(false);

            if (stopped.IsCompleted)
            {
                // Takes the pending delay (and its timer) with it.
                CancelQuietly(epoch);
                return null;
            }

            if (epoch.IsCancellationRequested)
            {
                // A suspend or a resume replaced this epoch: sleep never counts, and the count starts
                // again from zero with a full interval before the next check.
                failures = 0;
                lastFailure = null;
                continue;
            }

            try
            {
                var failure = await CheckLivenessOnceAsync(epoch.Token).ConfigureAwait(false);
                if (failure is null)
                {
                    failures = 0;
                    lastFailure = null;
                    continue;
                }

                failures++;
                lastFailure = failure;
                logger.LogDebug(
                    "rc/noopauth liveness check failed ({Failures} of {Threshold} in a row): {Cause}",
                    failures, threshold, DescribeLivenessFailure(failure));

                if (failures < threshold)
                {
                    continue;
                }

                // The decision to restart rcd: made only if no suspend or resume has arrived since this
                // epoch began (both change these fields under this lock), so a restart can never begin
                // after the machine started to suspend.
                lock (_livenessGate)
                {
                    if (!_asleep && ReferenceEquals(reset, _livenessReset))
                    {
                        return lastFailure;
                    }
                }

                failures = 0;
                lastFailure = null;
            }
            catch (OperationCanceledException)
            {
                if (stopped.IsCompleted || stopToken.IsCancellationRequested)
                {
                    // The process exited, or a restart or the shutdown stopped the loop: not a failure.
                    return null;
                }

                // A suspend or a resume cancelled the check in flight: not a failure either.
                failures = 0;
                lastFailure = null;
            }
        }

        return null;
    }

    private static void CancelQuietly(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already gone.
        }
    }

    /// <summary>One <c>rc/noopauth</c> call, bounded by <see cref="RcloneProcessServiceOptions.LivenessCheckTimeout"/>.
    /// Returns <see langword="null"/> when rcd answered, otherwise the failure. Throws
    /// <see cref="OperationCanceledException"/> only when <paramref name="epochToken"/> was cancelled (a suspend,
    /// a resume, the process exiting, a restart or the shutdown): whatever the call threw by then, it is not a
    /// failure of rcd.</summary>
    private async Task<Exception?> CheckLivenessOnceAsync(CancellationToken epochToken)
    {
        // Same TimeProvider-driven-timeout-source-linked-to-the-caller's-token shape as KillAndConfirmExitAsync
        // and RcloneClient.PostAsync, so the timeout runs on the injected clock. The source-with-a-delay
        // constructor, not a hand-made timer that calls Cancel(): a timer callback already in flight when the
        // source is disposed would call Cancel() on a disposed source and throw on a thread-pool thread
        // (bs-qdry).
        using var timeoutSource = new CancellationTokenSource(options.LivenessCheckTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(epochToken, timeoutSource.Token);

        try
        {
            await client.NoopAuthAsync(linked.Token).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            epochToken.ThrowIfCancellationRequested();

            return ex is OperationCanceledException && timeoutSource.IsCancellationRequested
                ? new RcloneRcTimeoutException("rc/noopauth", options.LivenessCheckTimeout, ex)
                : ex;
        }
    }

    private void SubscribeToSystemEvents()
    {
        if (systemEvents is null || _subscribedToSystemEvents)
        {
            return;
        }

        _subscribedToSystemEvents = true;
        systemEvents.Suspend += OnSystemSuspend;
        systemEvents.Resume += OnSystemResume;
    }

    private void UnsubscribeFromSystemEvents()
    {
        if (systemEvents is null || !_subscribedToSystemEvents)
        {
            return;
        }

        _subscribedToSystemEvents = false;
        systemEvents.Suspend -= OnSystemSuspend;
        systemEvents.Resume -= OnSystemResume;
    }

    private void OnSystemSuspend(object? sender, EventArgs e) => InterruptLiveness(asleep: true);

    private void OnSystemResume(object? sender, EventArgs e) => InterruptLiveness(asleep: false);

    /// <summary>Ends the liveness wait or check in flight and sets whether the next one may start. Runs on
    /// the system-event thread, so it only flips the state and cancels (the cancelled wait unwinds without
    /// blocking); it must not wait for anything.</summary>
    private void InterruptLiveness(bool asleep)
    {
        CancellationTokenSource previous;
        lock (_livenessGate)
        {
            _asleep = asleep;
            previous = _livenessReset;
            _livenessReset = new CancellationTokenSource();
        }

        logger.LogDebug(
            asleep
                ? "System suspend: rclone rcd liveness checks stop and the failure count is reset"
                : "System resume: rclone rcd liveness checks restart after a full interval, with the count at zero");
        previous.Cancel();
    }

    /// <summary>Completes when <paramref name="handle"/> exits for any reason. Returns
    /// <see langword="true"/> when it did and <see langword="false"/> when <paramref name="cancellationToken"/>
    /// ended the wait first (a timeout or a shutdown); the caller says which.</summary>
    private static async Task<bool> WaitForExitAsync(IRcloneProcessHandle handle, CancellationToken cancellationToken)
    {
        if (handle.HasExited)
        {
            return true;
        }

        // Deliberately NOT RunContinuationsAsynchronously: this keeps the supervise loop's
        // resumption on the same call stack as whatever raised Exited, matching the synchronous,
        // no-thread-pool-hop style FakeTcpProbeTransport/HostProbe already rely on for
        // deterministic FakeTimeProvider-driven tests (a test can call
        // FakeRcloneProcessHandle.SimulateExit() and know the loop has already reached its next
        // await point by the time that call returns, with no polling or real wait needed).
        var exitedTcs = new TaskCompletionSource();
        void OnExited(object? sender, EventArgs e) => exitedTcs.TrySetResult();

        handle.Exited += OnExited;
        try
        {
            if (handle.HasExited)
            {
                return true;
            }

            await using var registration = cancellationToken.Register(() => exitedTcs.TrySetCanceled(cancellationToken));
            await exitedTcs.Task.ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            // Cancellation means a timeout or shutdown, not an unexpected exit -- the caller checks the token.
            return false;
        }
        finally
        {
            handle.Exited -= OnExited;
        }
    }

    /// <summary>One attempt: launch the process, then wait for it to become healthy. Updates
    /// <see cref="Status"/>/<see cref="FaultKind"/> and raises <see cref="StatusChanged"/>
    /// exactly once for the outcome. Returns <see langword="true"/> only on a confirmed-healthy
    /// process.</summary>
    private async Task<bool> AttemptStartAsync(CancellationToken cancellationToken, bool announceStarting = true)
    {
        if (announceStarting)
        {
            SetStatus(RcloneProcessStatus.Starting, RcloneProcessFaultKind.None, null);
        }

        // ADR-020 §2: never launch into a held port. A stale rcd of Bosun's own is killed; any
        // other holder is reported by PID and image path, and the caller's RestartDelay loop
        // retries (the holder may go away) rather than this method retrying tightly.
        if (portGuard is not null)
        {
            var check = await portGuard.EnsureFreeAsync(cancellationToken).ConfigureAwait(false);
            if (check.Outcome == RcPortCheckOutcome.HeldByOtherProcess)
            {
                // Once per distinct message, then a reminder; the 5 s retry would otherwise repeat
                // the same line forever.
                var heldMessage = check.Message ?? $"rc port {options.RcloneRcPort} is held by another process";
                logger.LogRepeatingFault(
                    _attemptFaults, AttemptFaultSource, heldMessage, LogLevel.Warning, null, heldMessage,
                    "rclone rcd start", heldMessage, "attempts");
                SetStatus(RcloneProcessStatus.Faulted, RcloneProcessFaultKind.PortHeldByOtherProcess, check.Message);
                return false;
            }
        }

        IRcloneProcessHandle handle;
        try
        {
            var startInfo = BuildStartInfo(ResolveExecutable());
            WarnAboutInheritedRcloneVariables(startInfo);
            handle = launcher.Start(startInfo);
        }
        catch (RcloneExecutableNotFoundException ex)
        {
            logger.LogError(ex, "rclone executable not found");
            SetStatus(RcloneProcessStatus.Faulted, RcloneProcessFaultKind.ExecutableNotFound, ex.Message);
            return false;
        }
        catch (RcloneProcessLaunchException ex)
        {
            logger.LogRepeatingFault(
                _attemptFaults, AttemptFaultSource, "launch failed: " + ex.Message, LogLevel.Error, ex,
                "rclone rcd failed to start", "rclone rcd start", "launch failed: " + ex.Message, "attempts");
            SetStatus(RcloneProcessStatus.Faulted, RcloneProcessFaultKind.LaunchFailed, ex.Message);
            return false;
        }

        IRcloneProcessHandle? previous;
        lock (_gate)
        {
            previous = _handle;
            _handle = handle;
        }

        // Every path that drops a handle disposes it, so there should be none; if one is left, do not leak it.
        if (previous is not null && !ReferenceEquals(previous, handle))
        {
            KillQuietly(previous);
            DisposeQuietly(previous);
        }

        // If this throws (shutdown, a restart, or something unexpected) the process is in _handle, which is where
        // KillAndConfirmExitAsync and RecordUnexpectedFault look for it.
        var health = await WaitUntilHealthyAsync(handle, cancellationToken).ConfigureAwait(false);
        if (!health.Healthy)
        {
            logger.LogRepeatingFault(
                _attemptFaults, AttemptFaultSource, health.Message!, LogLevel.Error, null, health.Message!,
                "rclone rcd start", health.Message!, "attempts");

            // Killed and released, not just killed: the Process object and its output pump are not freed otherwise.
            KillQuietly(handle);
            ReleaseHandle(handle);

            SetStatus(RcloneProcessStatus.Faulted, health.FaultKind, health.Message);
            return false;
        }

        logger.LogFaultRecovered(_attemptFaults, AttemptFaultSource, "rclone rcd start", "attempts");
        logger.LogFaultRecovered(_attemptFaults, SuperviseFaultSource, "rclone supervision", "faults");
        logger.LogInformation("rclone rcd is healthy on loopback port {Port}", options.RcloneRcPort);
        SetStatus(RcloneProcessStatus.Healthy, RcloneProcessFaultKind.None, null);
        return true;
    }

    /// <summary>Polls <c>core/version</c> at <see cref="RcloneProcessServiceOptions.HealthCheckPollInterval"/>
    /// until it succeeds, our own child exits, or <see cref="RcloneProcessServiceOptions.HealthCheckTimeout"/>
    /// elapses. Keeps the last failure so the fault message can name the real cause (bs-o5x), and
    /// stops waiting the moment the child has exited: a process that died on a bind failure will
    /// never answer, and waiting out the timeout would only delay (and blur) the diagnosis.
    /// All delays go through the injected <see cref="TimeProvider"/> -- no real wall-clock wait
    /// (CLAUDE.md worktree-safety rules).</summary>
    private async Task<HealthWaitResult> WaitUntilHealthyAsync(IRcloneProcessHandle handle, CancellationToken cancellationToken)
    {
        var deadline = timeProvider.GetUtcNow() + options.HealthCheckTimeout;
        Exception? lastFailure = null;
        string? lastLoggedKind = null;

        // Cancelled when the child exits, to cut short both an in-flight poll and the delay.
        using var exitSignal = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        void OnExited(object? sender, EventArgs e)
        {
            try
            {
                exitSignal.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Wait already over.
            }
        }

        handle.Exited += OnExited;
        try
        {
            while (true)
            {
                if (handle.HasExited)
                {
                    return ExitedBeforeHealthy(handle, lastFailure);
                }

                try
                {
                    await client.GetVersionAsync(exitSignal.Token).ConfigureAwait(false);
                    return HealthWaitResult.Success;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException) when (exitSignal.IsCancellationRequested)
                {
                    // Our child exited mid-poll; the top of the loop reports it.
                    continue;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    lastFailure = ex;

                    // bs-qcs: a poll every 250 ms against a dead or foreign rcd used to log every
                    // time, with a stack. Say it once per attempt, and again only if the kind of
                    // failure changes (401 -> refused). The attempt's own Error, logged by the
                    // caller, carries the final cause. Only unexpected exception types keep a stack.
                    var kind = RcFaultKinds.Kind(ex);
                    if (kind != lastLoggedKind)
                    {
                        lastLoggedKind = kind;
                        logger.LogDebug(
                            RcFaultKinds.ForLog(ex),
                            "core/version health check attempt failed ({Kind}); will retry if time remains",
                            kind);
                    }
                }

                if (handle.HasExited)
                {
                    return ExitedBeforeHealthy(handle, lastFailure);
                }

                if (timeProvider.GetUtcNow() + options.HealthCheckPollInterval > deadline)
                {
                    return NotHealthy(lastFailure);
                }

                try
                {
                    await Task.Delay(options.HealthCheckPollInterval, timeProvider, exitSignal.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Child exited during the delay; the top of the loop reports it.
                }
            }
        }
        finally
        {
            handle.Exited -= OnExited;
        }
    }

    private HealthWaitResult ExitedBeforeHealthy(IRcloneProcessHandle handle, Exception? lastFailure)
    {
        var message = $"rclone rcd exited with code {handle.ExitCode} before becoming healthy";

        // The usual reason a child dies this fast is that it could not bind the rc port. Say who
        // holds it, and what the last probe got from them, instead of leaving the user to guess.
        var holder = portGuard?.DescribeHolder();
        if (holder is not null)
        {
            message += $"; {holder}";
        }

        if (lastFailure is not null)
        {
            message += $"; the last core/version attempt got: {DescribeProbeFailure(lastFailure)}";
        }

        return HealthWaitResult.Failure(RcloneProcessFaultKind.ProcessExitedBeforeHealthy, message + ".");
    }

    private HealthWaitResult NotHealthy(Exception? lastFailure)
    {
        var prefix = $"rclone rcd started but did not become healthy within {options.HealthCheckTimeout}";
        var cause = lastFailure is null ? "no core/version attempt completed" : DescribeProbeFailure(lastFailure);
        var kind = lastFailure is RcloneRcException { HttpStatusCode: 401 }
            ? RcloneProcessFaultKind.HealthCheckUnauthorized
            : RcloneProcessFaultKind.HealthCheckFailed;

        return HealthWaitResult.Failure(kind, $"{prefix}: {cause}.");
    }

    /// <summary>Names what a failed <c>core/version</c> actually was. The distinction matters: on
    /// 2026-10-01 a 401 from an orphaned rcd was reported as "did not respond", which sent the
    /// diagnosis the wrong way.</summary>
    private string DescribeProbeFailure(Exception failure, string call = "core/version") => failure switch
    {
        RcloneRcTimeoutException => $"no response (the {call} call timed out)",
        RcloneRcException { HttpStatusCode: 401 } =>
            $"HTTP 401 Unauthorized from the process on 127.0.0.1:{options.RcloneRcPort} " +
            "(another rclone with a different credential?)",
        RcloneRcException { HttpStatusCode: { } code } =>
            $"HTTP {code} from the process on 127.0.0.1:{options.RcloneRcPort} ({failure.Message})",
        RcloneRcException => $"an unusable response ({failure.Message})",
        HttpRequestException => $"no response (connection refused or reset: {failure.Message})",
        _ => $"{failure.GetType().Name}: {failure.Message}",
    };

    /// <summary>Names what a failed liveness check actually was (bs-u68d), in the words of
    /// <see cref="DescribeProbeFailure"/> except for a timeout, which says how long was allowed.</summary>
    private string DescribeLivenessFailure(Exception failure) => failure is RcloneRcTimeoutException timeout
        ? $"no response within {timeout.Timeout.TotalSeconds:0.##} s"
        : DescribeProbeFailure(failure, "rc/noopauth");

    private sealed record HealthWaitResult(bool Healthy, RcloneProcessFaultKind FaultKind, string? Message)
    {
        public static readonly HealthWaitResult Success = new(true, RcloneProcessFaultKind.None, null);

        public static HealthWaitResult Failure(RcloneProcessFaultKind kind, string message) => new(false, kind, message);
    }

    private async Task KillAndConfirmExitAsync(CancellationToken cancellationToken)
    {
        IRcloneProcessHandle? handle;
        lock (_gate)
        {
            handle = _handle;
            _handle = null;
        }

        if (handle is null)
        {
            return;
        }

        try
        {
            KillQuietly(handle);

            // A timeout source on the injected clock, linked to the caller's token: the wait is bounded by
            // fake time in tests. The constructor that takes a delay and a TimeProvider, not a hand-made timer
            // that calls Cancel(): a callback in flight when the source is disposed would otherwise call Cancel()
            // on a disposed source (bs-qdry). Its timer is armed here, not later, which is also what
            // RcloneProcessServiceTests.StopAsync_does_not_orphan_the_process_even_if_it_never_confirms_exit's
            // AdvanceUntilCompleteAsync relies on.
            using var timeoutSource = new CancellationTokenSource(options.StopTimeout, timeProvider);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);

            if (!await WaitForExitAsync(handle, linked.Token).ConfigureAwait(false))
            {
                // Reachable (it was not, while the wait swallowed its own cancellation): a handle that never
                // confirms exit must say so, since the Job Object is then what ends the process (ADR-020 §1).
                if (timeoutSource.IsCancellationRequested)
                {
                    logger.LogWarning("rclone rcd did not confirm exit within {Timeout}; abandoning the wait", options.StopTimeout);
                }
                else
                {
                    logger.LogWarning("The wait for rclone rcd to confirm exit was cancelled before it did; abandoning the wait");
                }
            }
        }
        finally
        {
            DisposeQuietly(handle);
        }
    }

    // bs-64k: the last path logged, so the supervise loop's retries (every RestartDelay while some
    // other fault persists) log "which rclone" once per distinct path rather than every attempt.
    private string? _lastLoggedExecutable;

    /// <summary>
    /// The executable to launch (bs-64k): the configured name resolved through PATH and then the
    /// usual install locations. Done on EVERY start attempt, not once, so Repair's
    /// "Restart rclone" notices an rclone installed since the previous attempt. Without a
    /// resolver the configured value goes to the launcher unchanged (the old behaviour).
    /// </summary>
    /// <exception cref="RcloneExecutableNotFoundException">Nothing found; carries the list of
    /// places searched.</exception>
    private string ResolveExecutable()
    {
        if (executableResolver is null)
        {
            return options.ExecutablePath;
        }

        var resolution = executableResolver.Resolve(options.ExecutablePath);
        if (!resolution.Found)
        {
            throw new RcloneExecutableNotFoundException(options.ExecutablePath, resolution.Searched);
        }

        if (!string.Equals(_lastLoggedExecutable, resolution.Path, StringComparison.OrdinalIgnoreCase))
        {
            _lastLoggedExecutable = resolution.Path;
            logger.LogInformation("Using rclone from {Source}: {Path}", resolution.Source, resolution.Path);
        }

        return resolution.Path!;
    }

    /// <summary>
    /// <c>rclone rcd --rc-addr 127.0.0.1:&lt;port&gt; --config &lt;path&gt;</c>, with
    /// <c>RCLONE_RC_USER</c>/<c>RCLONE_RC_PASS</c> set in the child's environment (bs-ard).
    /// Loopback ONLY, never <c>0.0.0.0</c> or a LAN-reachable address -- but loopback alone is
    /// NOT sufficient, and the remark this replaces was wrong to claim otherwise.
    /// </summary>
    /// <remarks>
    /// <b>Corrected citation (bs-ard).</b> This used to cite https://rclone.org/commands/rclone_rcd/
    /// ("By default this will serve files without needing a login") to claim no additional
    /// <c>--rc-user</c>/<c>--rc-pass</c>/<c>--rc-no-auth</c> flag was required for a loopback
    /// bind. That claim was verified WRONG against a real rclone v1.75.0 binary: every rc
    /// endpoint except <c>core/version</c> returns HTTP 403 ("authentication must be set up on
    /// the rc server ... or the --rc-no-auth flag must be in use") unless rcd is given
    /// credentials or started with <c>--rc-no-auth</c>. Bosun uses neither
    /// <c>--rc-user</c>/<c>--rc-pass</c> command-line flags (a command line is readable by any
    /// same-user process, e.g. via <c>Win32_Process.CommandLine</c> -- the exact API
    /// <c>ISessionMonitor</c> uses to enumerate <c>ssh.exe</c>) NOR <c>--rc-no-auth</c> (which
    /// would remove auth entirely for every local caller, including <c>mount/mount</c> and
    /// <c>mount/unmount</c>). Instead, a cryptographically random per-Bosun-launch credential
    /// (<see cref="RcloneRcCredential"/>) is passed via the <c>RCLONE_RC_USER</c>/
    /// <c>RCLONE_RC_PASS</c> environment variables, which rclone documents rcd reads
    /// (https://rclone.org/rc/#authentication) as equivalent to the command-line flags. See the
    /// class remarks on <see cref="RcloneRcCredential"/> for why the SAME credential is reused
    /// across every restart rather than rotated per attempt.
    /// </remarks>
    private string? _lastWarnedInheritedVariables;

    /// <summary>
    /// bs-947m (decision B, warn only): logs a warning naming -- never the values of -- the
    /// <c>RCLONE_*</c> variables rcd will inherit that Bosun did not set, since any of them can change
    /// how drives mount. Logged when the set changes, not on every restart. Reading the environment
    /// must never stop rclone starting, so a failure here is logged and ignored.
    /// </summary>
    private void WarnAboutInheritedRcloneVariables(RcloneProcessStartInfo startInfo)
    {
        IReadOnlyList<string> names;
        try
        {
            var environment = (environmentVariables ?? Environment.GetEnvironmentVariables)();
            names = InheritedRcloneVariables.Find(environment, startInfo.EnvironmentVariables.Keys);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not check the environment for inherited RCLONE_* variables");
            return;
        }

        var joined = string.Join(", ", names);
        if (string.Equals(_lastWarnedInheritedVariables, joined, StringComparison.Ordinal))
        {
            return;
        }

        _lastWarnedInheritedVariables = joined;
        if (names.Count > 0)
        {
            logger.LogWarning(
                "rclone will inherit {Count} RCLONE_* environment variable(s) that Bosun does not set or check, and they can change how drives are mounted: {Names}",
                names.Count,
                joined);
        }
    }

    private RcloneProcessStartInfo BuildStartInfo(string executablePath) => new()
    {
        ExecutablePath = executablePath,
        Arguments =
        [
            "rcd",
            "--rc-addr",
            $"127.0.0.1:{options.RcloneRcPort}",
            "--config",
            options.RcloneConfigPath,
        ],
        EnvironmentVariables = new Dictionary<string, string>
        {
            ["RCLONE_RC_USER"] = credential.UserName,
            ["RCLONE_RC_PASS"] = credential.Password,
        },
    };

    private void SetStatus(RcloneProcessStatus status, RcloneProcessFaultKind faultKind, string? detail)
    {
        Status = status;
        FaultKind = faultKind;
        LastFaultMessage = detail;

        var subscribers = StatusChanged;
        if (subscribers is null)
        {
            return;
        }

        var args = new RcloneProcessStatusChangedEventArgs(status, faultKind, detail);
        foreach (var subscriber in subscribers.GetInvocationList().Cast<EventHandler<RcloneProcessStatusChangedEventArgs>>())
        {
            // One subscriber's failure must not take the supervision with it (bs-qdry), nor stop the others
            // hearing the change: the Healthy event is what makes the supervisor reconcile every host.
            try
            {
                subscriber(this, args);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger.LogError(ex, "A subscriber to rclone's status change ({Status}) threw; the others were still told", status);
            }
        }
    }
}
