using System.Net.Http;
using Bosun.Configuration;
using Bosun.Probe;
using Bosun.Rclone;
using Bosun.Supervisor;
using Microsoft.Extensions.Logging;

namespace Bosun.Hosting;

/// <summary>How much of the configuration a provisioning request covers.</summary>
internal enum ProvisioningScope
{
    /// <summary>Every host, whether or not its remote is already known to be right. Startup, an rclone
    /// recovery and a config change: the remote may have been lost or rewritten, so each is asserted
    /// again (idempotent: <c>config/get</c>, and a write only on a difference).</summary>
    Everything,

    /// <summary>Only the hosts whose remote is not known to match their current definition. A resume and
    /// the retry timer: nothing about the hosts that are fine can have changed.</summary>
    WhatIsMissing,
}

/// <summary>
/// The one path by which <c>bosun-&lt;key&gt;</c> remotes are written (bs-dh6n, ADR-012's amendment of
/// 2026-12-21). Startup, an rclone recovery, a config change, a resume and the retry timer all come here,
/// and nothing else calls <see cref="IRcloneRemoteProvisioner"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Passes dispatch; calls settle on their own.</b> A pass reads <see cref="IHostConfigStore.Current"/> when it
/// begins, sends one call per host (concurrently, in config order, so a slow host holds up neither the others'
/// calls nor their confirmation) and returns. What happens to a call is decided when it settles, by the call itself
/// (<see cref="RunCallAsync"/>), not by the pass that sent it: a request for everything stops the earlier passes'
/// WAITS, never their calls, because stopping a wait tells us nothing about rcd, which may still apply the call.
/// So an older write can land after a newer one was sent, and the newer one is sent anyway.
/// </para>
/// <para>
/// <b>A call confirms a host only if it ran alone.</b> Every call stays on the books, whatever generation of rcd it
/// went to and whatever became of the pass that sent it, until it really returns. When a call starts, every call for
/// the same host that is open at that moment and writes something DIFFERENT, and the new call, are marked as
/// overlapped (two calls that write the same thing leave the same remote in either order); that is recorded when
/// the calls start, not inferred when they end. An overlapped call cannot say what the remote holds (the other one
/// may have landed before, after or between its two requests), so it confirms nothing. When the last open call for the
/// host returns and none of them confirmed it, the host is asked for again by a call that runs alone (a read-back:
/// <c>EnsureRemoteAsync</c> writes only on a difference). A call whose outcome is unknown (it timed out, or the
/// connection broke after it was sent) may still be applied for a while after it returned, so the host is neither
/// called nor confirmed for <see cref="UnknownOutcomeWindow"/> after it; the retry timer is armed for the end of the
/// window. What cannot be proved: a request rcd holds for longer than that window, or never answers. The host then
/// stays refused, and every call has an end: the rc client gives each request its own timeout
/// (<c>RcloneClient.PostAsync</c>), and shutdown cancels the rest.
/// Concurrent <c>config/create</c> calls for different remotes cannot lose each other's writes (rclone mutates and
/// saves its in-memory config under one mutex, each create ends with its own save, and the file is replaced by
/// rename); see ADR-012's amendment, decision 1.
/// </para>
/// <para>
/// <b>The ledger is the safety property; this class keeps it true.</b> Before a call that may rewrite a
/// host's remote is sent, the host's entry is made unknown, so a call that is abandoned or lost leaves the
/// host refused by <see cref="MountSupervisor"/>, never trusted. A success that ran alone records the definition
/// that was written; a failure records why. A call from a pass that was superseded, or that began under an rcd that has
/// since been declared gone (<see cref="Invalidate"/>), records no failure: it is about a request that no longer matters.
/// </para>
/// <para>
/// <b>Retry.</b> A host left unconfirmed arms a timer on the injected clock, paced by
/// <c>global.backoff_seconds</c>, that asks for <see cref="ProvisioningScope.WhatIsMissing"/>. It is armed when
/// a host's own call settles, not when every host's has, so a slow host never delays another's retry. Any other
/// request (a recovery, a resume, a config change) restarts the ladder and runs at once. Nothing here holds
/// the supervisor's channel or waits for it: the ledger is read by the supervisor directly.
/// </para>
/// <para>
/// <b>Lock order.</b> <c>sync</c> only; never held across an <see langword="await"/>, and never held while
/// cancelling (a cancelled wait resumes on the cancelling thread, and re-enters <c>sync</c>). The
/// ledger's own lock and its <see cref="RemoteLedger.Changed"/> event are reached under <c>sync</c> when a
/// result is recorded, so a result and an <see cref="Invalidate"/> are atomic; the handler only queues.
/// <c>failuresChanged</c> is called outside <c>sync</c>. A subscriber of either that
/// throws is logged and does not end a pass, skip the retry or leave the loop marked as running.
/// </para>
/// </remarks>
internal sealed class RemoteProvisioningCoordinator : IDisposable
{
    private readonly IHostConfigStore store;
    private readonly Func<IRcloneRemoteProvisioner> provisionerFactory;
    private readonly RemoteLedger ledger;
    private readonly Func<bool> rcloneHealthy;
    private readonly Action<IReadOnlyDictionary<string, string>> failuresChanged;
    private readonly TimeProvider time;
    private readonly ILogger logger;

    private readonly object sync = new();
    private readonly CancellationTokenSource disposed = new();
    private readonly Dictionary<string, string> failures = new(StringComparer.Ordinal);
    private IRcloneRemoteProvisioner? provisioner;

    private bool stopped;
    private bool everHealthy;
    private bool running;
    private bool dirtyEverything;
    private bool dirtyMissing;

    /// <summary>What a request for everything cancels: the waits of the passes begun before it. Replaced by
    /// each such request; a pass takes the token current when it begins.</summary>
    private CancellationTokenSource passSource;

    private ITimer? retryTimer;
    private DateTimeOffset retryDueAt;
    private BackoffState retryBackoff = BackoffState.Initial;
    private int rcdGeneration;
    private int pendingWaiters;
    private TaskCompletionSource idle = NewIdle(completed: true);

    /// <summary>Every call to rcd that has been sent and has not returned, by host, whatever generation of rcd it
    /// went to. Cancelling our wait for a call tells us nothing about rcd, which may still apply it, so a call
    /// stays here until it really returns, whatever the pass that sent it has done.</summary>
    private readonly Dictionary<string, List<CallRecord>> calls = new(StringComparer.Ordinal);

    /// <summary>Hosts whose last call did not settle the question: it overlapped another, it was superseded, or it
    /// went to an rcd that has been replaced. Asked for again, by a call that runs alone, when the last open
    /// call for the host returns.</summary>
    private readonly HashSet<string> readBackWanted = new(StringComparer.Ordinal);

    /// <summary>Hosts with a call whose outcome is unknown (it timed out, or the connection broke after it was
    /// sent), and until when rcd may still apply it. No call is made, and nothing is confirmed, before then.</summary>
    private readonly Dictionary<string, DateTimeOffset> unknownOutcomeUntil = new(StringComparer.Ordinal);

    private long callSequence;
    private TaskCompletionSource? pendingRound;
    private int unsettledCalls;
    private TaskCompletionSource settled = NewIdle(completed: true);

    /// <summary>How long after a call with an unknown outcome returns that rcd is assumed able to still apply it.
    /// The rc client gives <c>config/create</c> ten seconds (<c>RcloneClient.ConfigTimeout</c>); a request rcd
    /// has already received is applied in milliseconds, so three times that is a margin, not a measurement. A
    /// request rcd holds for longer than this cannot be ruled out by anything Bosun can observe; see ADR-012's
    /// amendment of 2026-12-21.</summary>
    internal static readonly TimeSpan UnknownOutcomeWindow = TimeSpan.FromSeconds(30);

    private sealed class CallRecord(long sequence, int generation, RemoteDefinition definition, DateTimeOffset startedAt, bool sentWhileHealthy)
    {
        /// <summary>rcd was reported healthy when the call was sent, so it went to that process and not to one still
        /// starting.</summary>
        public bool SentWhileHealthy { get; } = sentWhileHealthy;

        /// <summary>What the call writes. Two calls that write the same thing leave the remote the same in whatever
        /// order they land, so they do not make each other uncertain.</summary>
        public RemoteDefinition Definition { get; } = definition;

        public long Sequence { get; } = sequence;

        /// <summary>The rcd the call was sent to, as far as Bosun knows (<see cref="Invalidate"/> counts them).</summary>
        public int Generation { get; } = generation;

        public DateTimeOffset StartedAt { get; } = startedAt;

        /// <summary>A call for the same host that writes something else was open at some moment between this one's
        /// start and its return. Set when either of the two starts.</summary>
        public bool Overlapped { get; set; }

        public bool Settled { get; set; }

        /// <summary>The pass that sent it stopped waiting before it returned.</summary>
        public bool Abandoned { get; set; }

        public Task Task { get; set; } = System.Threading.Tasks.Task.CompletedTask;
    }

    public RemoteProvisioningCoordinator(
        IHostConfigStore store,
        Func<IRcloneRemoteProvisioner> provisionerFactory,
        RemoteLedger ledger,
        Func<bool> rcloneHealthy,
        Action<IReadOnlyDictionary<string, string>> failuresChanged,
        TimeProvider time,
        ILogger logger)
    {
        this.store = store;
        this.provisionerFactory = provisionerFactory;
        this.ledger = ledger;
        this.rcloneHealthy = rcloneHealthy;
        this.failuresChanged = failuresChanged;
        this.time = time;
        this.logger = logger;
        passSource = CancellationTokenSource.CreateLinkedTokenSource(disposed.Token);
    }

    /// <summary>The hosts whose remote could not be set up, with the reason. A copy.</summary>
    public IReadOnlyDictionary<string, string> Failures
    {
        get
        {
            lock (sync)
            {
                return new Dictionary<string, string>(failures, StringComparer.Ordinal);
            }
        }
    }

    /// <summary>Queues a pass and returns at once. A request for <see cref="ProvisioningScope.Everything"/>
    /// stops the waits of the passes already under way and sends every host's call again, from the newest
    /// config.</summary>
    public void Request(ProvisioningScope scope) => _ = RequestAsync(scope);

    /// <summary>Queues a pass, and completes when the coordinator is next idle: every pass requested so far
    /// has been dispatched and every call it is still waiting for has returned or been abandoned. A failed host
    /// does not delay that (its retry is a timer); a pass that finds rcd not healthy ends at once and is redone
    /// when rcd recovers.</summary>
    public Task RequestAsync(ProvisioningScope scope) => RequestCore(scope, resetLadder: true);

    /// <summary>Queues a pass and completes when THAT pass's own calls have returned or been abandoned, whatever
    /// else is out: calls an earlier pass sent (a slow host's, an edit's) are not waited for. The orchestrator's
    /// recovery waits for this before it asks again, so restarts that pile up behind a slow round cost one more
    /// round together (bs-k4yc) and a host rclone is slow with holds up nothing but this wait, which is after the
    /// gate has opened (bs-dh6n). A pass that finds rcd not healthy has no calls and completes at once.</summary>
    public Task RequestRoundAsync(ProvisioningScope scope) => RequestCore(scope, resetLadder: true, ownRound: true);

    private Task RequestCore(ProvisioningScope scope, bool resetLadder, bool ownRound = false)
    {
        CancellationTokenSource? toCancel = null;
        Task waiting;
        bool start;
        lock (sync)
        {
            if (stopped)
            {
                return Task.CompletedTask;
            }

            // A new request supersedes the retry ladder: whatever it asks for is done now. (The retry
            // timer's own request keeps the ladder where it is; only a call that fails again advances it.)
            if (resetLadder)
            {
                retryBackoff = BackoffState.Initial;
            }

            DisposeRetryTimerLocked();

            if (scope == ProvisioningScope.Everything)
            {
                dirtyEverything = true;
                toCancel = passSource;
                passSource = CancellationTokenSource.CreateLinkedTokenSource(disposed.Token);
            }
            else
            {
                dirtyMissing = true;
            }

            start = !running;
            if (start)
            {
                running = true;
                BecomeBusyLocked();
            }

            if (ownRound)
            {
                pendingRound ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiting = pendingRound.Task;
            }
            else
            {
                waiting = idle.Task;
            }
        }

        // Outside the lock: the cancelled waits resume right here, on this thread, and re-enter it.
        CancelQuietly(toCancel);
        toCancel?.Dispose();

        if (start)
        {
            RunLoop();
        }

        return waiting;
    }

    /// <summary>Completes when every call sent so far has returned AND been settled (its result recorded, and whatever
    /// it asks for next requested). Unlike <see cref="WhenIdleAsync"/>, which does not wait for a call a pass has
    /// stopped waiting for. Test-only seam: how a test knows that "nothing more happened" is final.</summary>
    internal Task WhenCallsSettledAsync()
    {
        lock (sync)
        {
            return settled.Task;
        }
    }

    /// <summary>Completes when the coordinator is next idle. Test-only seam: a retry timer's pass is started by
    /// the clock and nobody holds its task.</summary>
    internal Task WhenIdleAsync()
    {
        lock (sync)
        {
            return idle.Task;
        }
    }

    /// <summary>rcd is not healthy (crashed, restarting, never started): every remote in it is in doubt (rcd reads
    /// its remotes from <c>rclone.conf</c>, which may hold an address Bosun has since replaced). Nothing is known
    /// about any host any more, a call already out is marked stale (it records nothing), and nothing is retried
    /// until <see cref="Request"/> is called after rcd is healthy again. Calls already out stay on the books:
    /// one that was still connecting can be served by the rcd that replaces this one.</summary>
    /// <remarks>
    /// The waits are not cancelled: rclone's restarts are coalesced by <c>StartupOrchestrator</c>'s
    /// reconcile loop, which waits for the round in flight and then asks for one more, however many
    /// restarts happened meanwhile. Cancelling here would turn each restart into a round of its own.
    /// </remarks>
    public void Invalidate()
    {
        lock (sync)
        {
            rcdGeneration++;
            dirtyEverything = false;
            dirtyMissing = false;
            DisposeRetryTimerLocked();
            retryBackoff = BackoffState.Initial;
            unknownOutcomeUntil.Clear();
            ledger.Clear();
        }
    }

    public void Dispose()
    {
        CancellationTokenSource toCancel;
        lock (sync)
        {
            if (stopped)
            {
                return;
            }

            stopped = true;
            toCancel = passSource;
            dirtyEverything = false;
            dirtyMissing = false;
            DisposeRetryTimerLocked();
        }

        // Outside the lock, like every cancel here: the linked waits resume on this thread.
        CancelQuietly(disposed);
        CancelQuietly(toCancel);
    }

    private static void CancelQuietly(CancellationTokenSource? source)
    {
        try
        {
            source?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    // ---- the loop and the pass ------------------------------------------------------------

    /// <summary>Dispatches every pass that has been asked for, newest request last. A pass sends its calls and
    /// returns; it does not wait for them, so the next request (a retry, an edit) is never held up by a slow host.</summary>
    private void RunLoop()
    {
        try
        {
            while (true)
            {
                ProvisioningScope scope;
                CancellationToken token;
                int generation;
                TaskCompletionSource? round;
                lock (sync)
                {
                    if (stopped || !(dirtyEverything || dirtyMissing))
                    {
                        running = false;
                        round = pendingRound;
                        pendingRound = null;
                        TryCompleteIdleLocked();
                        round?.TrySetResult();
                        return;
                    }

                    scope = dirtyEverything ? ProvisioningScope.Everything : ProvisioningScope.WhatIsMissing;
                    dirtyEverything = false;
                    dirtyMissing = false;
                    token = passSource.Token;
                    generation = rcdGeneration;
                    round = pendingRound;
                    pendingRound = null;
                }

                var sent = Task.CompletedTask;
                try
                {
                    sent = Dispatch(scope, generation, token);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Provisioning the rclone remotes failed unexpectedly");
                }

                if (round is not null)
                {
                    // Whoever asked for this pass is released when its own calls are done; a later pass, or
                    // an older call still out, is not waited for.
                    _ = sent.ContinueWith(
                        _ => round.TrySetResult(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }
        }
        catch (Exception ex)
        {
            // Not reachable by design (everything above is caught). Never leave "running" set: that would
            // make every later request wait for a loop that is gone.
            logger.LogError(ex, "The rclone remote provisioning loop failed");
            TaskCompletionSource? stranded;
            lock (sync)
            {
                running = false;
                stranded = pendingRound;
                pendingRound = null;
                TryCompleteIdleLocked();
            }

            stranded?.TrySetResult();
        }
    }

    private Task Dispatch(ProvisioningScope scope, int generation, CancellationToken token)
    {
        // Until rcd has once been healthy there is nothing to write to, and its first recovery asks for
        // everything. After that a pass runs even while rcd is down or restarting: it may be reaching a
        // process that has just come back (and then its writes are recorded, and are right), and one that
        // is not simply fails without being recorded. What a pass must never do is leave an edit
        // unasserted because rclone's status lagged the edit.
        if (rcloneHealthy())
        {
            everHealthy = true;
        }
        else if (!everHealthy || scope == ProvisioningScope.WhatIsMissing)
        {
            // WhatIsMissing is a resume or a retry: with rcd down every host is "missing", and asking
            // for all of them again from a process that is not there only fails.
            return Task.CompletedTask;
        }

        var config = store.Current;
        IRcloneRemoteProvisioner remoteProvisioner;
        try
        {
            remoteProvisioner = provisioner ??= provisionerFactory();
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            logger.LogError(ex, "Could not build the rclone remote provisioner; no host's remote can be set up");
            IReadOnlyDictionary<string, string>? changed = null;
            lock (sync)
            {
                foreach (var host in config.Hosts.Values)
                {
                    var definition = RemoteDefinition.Of(host);
                    var key = host.Key;
                    changed = RecordLocked(generation, token, key, () => ledger.MarkFailed(key, definition, ex.Message), ex.Message) ?? changed;
                }
            }

            NotifyFailures(changed);
            ArmRetry();
            return Task.CompletedTask;
        }

        var waiters = new List<Task>();
        foreach (var host in config.Hosts.Values)
        {
            if (token.IsCancellationRequested)
            {
                break;
            }

            var waiter = BeginHost(host, scope, remoteProvisioner, generation, token);
            if (waiter is not null)
            {
                TrackWaiter(waiter);
                waiters.Add(waiter);
            }
        }

        var sent = Task.WhenAll(waiters);
        if (token.IsCancellationRequested)
        {
            return sent;
        }

        // Hosts that left the config take their entries with them.
        lock (sync)
        {
            if (token.IsCancellationRequested || generation != rcdGeneration)
            {
                return sent;
            }

            ledger.Retain([.. config.Hosts.Keys]);
        }

        PruneFailures(config);
        ArmRetry();
        return sent;
    }

    /// <summary>Decides what this pass does for one host and, if it sends a call, sends it (here, on this thread:
    /// nothing between the decision and the call waits). Returns what to wait on, or null for nothing.</summary>
    private Task? BeginHost(
        HostConfig host, ProvisioningScope scope, IRcloneRemoteProvisioner remoteProvisioner, int generation, CancellationToken token)
    {
        var key = host.Key;
        var definition = RemoteDefinition.Of(host);
        if (scope == ProvisioningScope.WhatIsMissing && ledger.IsProvisioned(key, definition))
        {
            return null;
        }

        CallRecord? record = null;
        IReadOnlyDictionary<string, string>? changed = null;
        lock (sync)
        {
            if (token.IsCancellationRequested || generation != rcdGeneration)
            {
                return null;
            }

            var now = time.GetUtcNow();
            if (unknownOutcomeUntil.TryGetValue(key, out var until) && now < until)
            {
                // An earlier request for this remote may still be applied by rcd. A call now would be read back
                // before it lands and confirm a remote that is about to change, so none is made until it cannot.
                if (!failures.ContainsKey(key))
                {
                    var waitingOut = $"an earlier request to rclone for this remote did not finish and may still be applied; " +
                        $"checking again in about {Math.Max(1, (int)Math.Ceiling((until - now).TotalSeconds))} s";
                    changed = RecordLocked(generation, token, key, () => ledger.MarkFailed(key, definition, waitingOut), waitingOut);
                }
            }
            else if (scope == ProvisioningScope.WhatIsMissing && calls.ContainsKey(key))
            {
                // A call is out for it (of any generation). A second one now would only overlap the first, and
                // neither could confirm; its return asks again if it could not.
                return null;
            }
            else
            {
                // The call may rewrite the remote. From here until it returns, nothing is known about it; if it
                // is abandoned, the host stays refused. A host already known to match this definition is left
                // alone: re-asserting what is already there cannot make it wrong.
                if (!ledger.IsProvisioned(key, definition))
                {
                    ledger.MarkUnknown(key);
                }

                record = new CallRecord(++callSequence, generation, definition, now, rcloneHealthy());
                if (!calls.TryGetValue(key, out var open))
                {
                    calls[key] = open = [];
                }

                // Recorded here, as the call starts: every call open now that writes something else, and this one,
                // saw it open. (One that writes the same thing cannot change what the remote ends up as.)
                foreach (var other in open)
                {
                    if (other.Definition != definition)
                    {
                        record.Overlapped = true;
                        other.Overlapped = true;
                    }
                }

                open.Add(record);
                if (unsettledCalls++ == 0)
                {
                    settled = NewIdle(completed: false);
                }
            }
        }

        NotifyFailures(changed);
        if (record is null)
        {
            return null;
        }

        record.Task = RunCallAsync(record, host, definition, remoteProvisioner, generation, token);
        return WaitForAsync(record, token);
    }

    /// <summary>Waits for a call, until the pass that sent it is superseded. Stopping the wait leaves the call
    /// where it is: rcd may still apply it, so it stays on the books until it returns.</summary>
    private async Task WaitForAsync(CallRecord record, CancellationToken token)
    {
        try
        {
            await record.Task.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            lock (sync)
            {
                if (!record.Settled)
                {
                    record.Abandoned = true;
                }
            }

            logger.LogDebug("Stopped waiting for a call for an rclone remote; it may still be applied");
        }
    }

    /// <summary>Makes one call and settles it: the books, the ledger and the failure list, as one step. Runs on rcd's
    /// own timing, not the pass's: nothing here is cancelled by a newer request, only by shutdown.</summary>
    private async Task RunCallAsync(
        CallRecord record, HostConfig host, RemoteDefinition definition, IRcloneRemoteProvisioner remoteProvisioner, int generation, CancellationToken token)
    {
        var key = host.Key;
        Exception? failure = null;
        try
        {
            await remoteProvisioner.EnsureRemoteAsync(host, disposed.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        IReadOnlyDictionary<string, string>? changed = null;
        var askAgain = false;
        try
        {
            lock (sync)
            {
                record.Settled = true;
                var noneLeft = true;
                if (calls.TryGetValue(key, out var open))
                {
                    open.Remove(record);
                    if (open.Count == 0)
                    {
                        calls.Remove(key);
                    }
                    else
                    {
                        noneLeft = false;
                    }
                }

                var now = time.GetUtcNow();

                // A timeout, a broken connection or a cancelled call say nothing about rcd: it may have applied the
                // request, or may yet. Whatever generation the call went to: one that was still connecting when rcd
                // was replaced can be served by the new process. The one exception is a connection that broke when the
                // call went to an rcd that was healthy and has since stopped being so or been replaced: the process it
                // went to is gone (that is what broke it), and a replacement starts with no request pending. A call
                // sent while rcd was not healthy may have reached the one that is starting, so it has no exception.
                // A call that was still connecting when rcd was replaced and is then served by the new one is a
                // success, not an exception, and the overlap rule covers it.
                if (failure is not null && IsOutcomeUnknown(failure) && !stopped
                    && !(failure is HttpRequestException or System.IO.IOException
                        && record.SentWhileHealthy && (!rcloneHealthy() || record.Generation != rcdGeneration)))
                {
                    unknownOutcomeUntil[key] = now + UnknownOutcomeWindow;
                }

                var inConfig = store.Current.Hosts.ContainsKey(key);
                var live = !token.IsCancellationRequested && !record.Abandoned && generation == rcdGeneration && !stopped && inConfig;
                var conclusive = false;
                var tainted = false;
                if (failure is null)
                {
                    // Known to match only if nothing else could have changed the remote between this call's start
                    // and its return (no other call was open), and no call with an unknown outcome could still land.
                    tainted = unknownOutcomeUntil.TryGetValue(key, out var window) && record.StartedAt < window;
                    var clean = live && !record.Overlapped && !tainted;
                    if (clean)
                    {
                        changed = RecordLocked(generation, token, key, () => ledger.MarkProvisioned(key, definition), null);
                        conclusive = true;
                    }
                    else
                    {
                        logger.LogInformation(
                            "The rclone remote of {HostKey} is not confirmed yet: it was not asked alone; it is read back when every request for it has returned",
                            key);
                    }
                }
                else if (live && rcloneHealthy())
                {
                    logger.LogError(
                        failure,
                        "Failed to provision the rclone remote for host {HostKey}; Bosun will not mount it until the remote is " +
                        "set up, and keeps retrying. Every other host is unaffected",
                        key);
                    changed = RecordLocked(generation, token, key, () => ledger.MarkFailed(key, definition, failure.Message), failure.Message);
                    conclusive = true;
                }
                else
                {
                    // rcd was replaced, or is not up, or a newer request took over: the call says nothing about the
                    // host now. The round for the rcd that is up, or the newer request, follows.
                    logger.LogDebug(failure, "A call for the rclone remote of {HostKey} ended without settling it", key);
                }

                // A call that settled nothing needs the remote read back only if it could have disturbed another (or
                // another it): it overlapped one, or an earlier one may still land. A call that ran alone and was merely
                // superseded, or went to an rcd that has been replaced, changed nothing the request that took over
                // (a newer pass, or the recovery's round) does not itself ask for.
                if (!conclusive && (record.Overlapped || tainted))
                {
                    readBackWanted.Add(key);
                }

                if (noneLeft && readBackWanted.Remove(key) && !stopped
                    && store.Current.Hosts.TryGetValue(key, out var current)
                    && !failures.ContainsKey(key)
                    && !ledger.IsProvisioned(key, RemoteDefinition.Of(current)))
                {
                    askAgain = true;
                }
            }

            NotifyFailures(changed);
            if (askAgain)
            {
                // Nothing is out for it now: read the remote back where nothing can change it under us (and rewrite it
                // if something did).
                _ = RequestCore(ProvisioningScope.WhatIsMissing, resetLadder: false);
            }

            ArmRetry();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Settling a call for the rclone remote of {HostKey} failed", key);
        }
        finally
        {
            lock (sync)
            {
                if (--unsettledCalls == 0)
                {
                    settled.TrySetResult();
                }
            }
        }
    }

    /// <summary>True when rcd may have applied the call, or may yet. A timeout, a connection that broke after the
    /// request went out, or a cancelled call say nothing about rcd. An error rcd itself answered with says it did
    /// not apply it, and so does a connection that was never made (refused, or no such name).</summary>
    private static bool IsOutcomeUnknown(Exception ex) =>
        ex is not HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError }
        && ex is (RcloneRcTimeoutException or OperationCanceledException or TimeoutException or HttpRequestException or System.IO.IOException);

    /// <summary>Applies one host's result to the ledger and the failure list, as one step with respect to
    /// <see cref="Invalidate"/> and to a newer request. Records nothing when the pass has been cancelled, or
    /// when rcd has been declared gone since it began. Caller holds <c>sync</c>; returns the failure list if it
    /// changed, for the caller to publish outside the lock.</summary>
    private IReadOnlyDictionary<string, string>? RecordLocked(int generation, CancellationToken token, string key, Action ledgerWrite, string? failure)
    {
        if (token.IsCancellationRequested || generation != rcdGeneration)
        {
            return null;
        }

        try
        {
            ledgerWrite();
        }
        catch (Exception ex)
        {
            // A subscriber of the ledger's event threw. The record of what happened must still be kept.
            logger.LogError(ex, "A handler of the rclone remote ledger threw");
        }

        var had = failures.TryGetValue(key, out var before);
        if (failure is null && had)
        {
            failures.Remove(key);
            return new Dictionary<string, string>(failures, StringComparer.Ordinal);
        }

        if (failure is not null && (!had || before != failure))
        {
            failures[key] = failure;
            return new Dictionary<string, string>(failures, StringComparer.Ordinal);
        }

        return null;
    }

    private void PruneFailures(BosunConfig config)
    {
        IReadOnlyDictionary<string, string>? changed = null;
        lock (sync)
        {
            var gone = failures.Keys.Where(k => !config.Hosts.ContainsKey(k)).ToList();
            if (gone.Count > 0)
            {
                foreach (var key in gone)
                {
                    failures.Remove(key);
                }

                changed = new Dictionary<string, string>(failures, StringComparer.Ordinal);
            }
        }

        NotifyFailures(changed);
    }

    /// <summary>A subscriber that throws must not end a pass, skip the retry it would arm, or leave the loop marked as running.</summary>
    private void NotifyFailures(IReadOnlyDictionary<string, string>? changed)
    {
        if (changed is null)
        {
            return;
        }

        try
        {
            failuresChanged(changed);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "A handler of the rclone provisioning failures threw");
        }
    }

    // ---- idle -----------------------------------------------------------------------------

    private void TrackWaiter(Task waiter)
    {
        lock (sync)
        {
            pendingWaiters++;
            BecomeBusyLocked();
        }

        _ = waiter.ContinueWith(
            _ =>
            {
                lock (sync)
                {
                    pendingWaiters--;
                    TryCompleteIdleLocked();
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void BecomeBusyLocked()
    {
        if (idle.Task.IsCompleted)
        {
            idle = NewIdle(completed: false);
        }
    }

    private void TryCompleteIdleLocked()
    {
        if (!running && pendingWaiters == 0)
        {
            idle.TrySetResult();
        }
    }

    // ---- retry ----------------------------------------------------------------------------

    /// <summary>When a host is still unconfirmed and nothing is out for it, retry on the ladder (or when its window
    /// of doubt ends). Called when a host's own call settles and when a pass has been dispatched, so a slow host
    /// never delays another's retry. Safe to call any number of times: a timer already armed is kept unless a
    /// sooner one is due, and the ladder advances only when a new timer is armed for a failure.</summary>
    private void ArmRetry()
    {
        lock (sync)
        {
            if (stopped || dirtyEverything || dirtyMissing || !rcloneHealthy())
            {
                return;
            }

            var config = store.Current;
            var now = time.GetUtcNow();
            var unconfirmed = 0;
            var anyFree = false;
            TimeSpan? soonestWindowEnd = null;
            foreach (var host in config.Hosts.Values)
            {
                if (ledger.IsProvisioned(host.Key, RemoteDefinition.Of(host)))
                {
                    continue;
                }

                unconfirmed++;
                if (calls.ContainsKey(host.Key))
                {
                    // Its own return asks again (or records why not).
                    continue;
                }

                if (unknownOutcomeUntil.TryGetValue(host.Key, out var until) && until > now)
                {
                    var left = until - now;
                    soonestWindowEnd = soonestWindowEnd is { } soonest && soonest < left ? soonest : left;
                }
                else
                {
                    anyFree = true;
                }
            }

            if (unconfirmed == 0)
            {
                retryBackoff = BackoffState.Initial;
                DisposeRetryTimerLocked();
                return;
            }

            if (!anyFree && soonestWindowEnd is null)
            {
                return;
            }

            TimeSpan delay;
            var bump = false;
            if (anyFree)
            {
                if (retryTimer is not null)
                {
                    if (soonestWindowEnd is not { } early || retryDueAt <= now + early)
                    {
                        return;
                    }

                    delay = early;
                }
                else
                {
                    bump = true;
                    delay = TimeSpan.FromSeconds(Math.Max(retryBackoff.RecordFailure().NextDelaySeconds(config.Global.BackoffSeconds), 1));
                    if (soonestWindowEnd is { } end && end < delay)
                    {
                        delay = end;
                    }
                }
            }
            else
            {
                // Only hosts waiting out a call that may still land: the ladder is for failures, not for this.
                delay = soonestWindowEnd!.Value;
                if (retryTimer is not null && retryDueAt <= now + delay)
                {
                    return;
                }
            }

            if (bump)
            {
                retryBackoff = retryBackoff.RecordFailure();
            }

            DisposeRetryTimerLocked();
            retryDueAt = now + delay;
            retryTimer = time.CreateTimer(OnRetryTimer, null, delay, Timeout.InfiniteTimeSpan);
            logger.LogInformation(
                "Some rclone remotes are not confirmed; the next attempt is in {Delay} (attempt {Attempt})",
                delay, retryBackoff.ConsecutiveFailures);
        }
    }

    private void OnRetryTimer(object? state)
    {
        _ = RequestCore(ProvisioningScope.WhatIsMissing, resetLadder: false);
    }

    private void DisposeRetryTimerLocked()
    {
        retryTimer?.Dispose();
        retryTimer = null;
    }

    private static TaskCompletionSource NewIdle(bool completed)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (completed)
        {
            tcs.TrySetResult();
        }

        return tcs;
    }
}
