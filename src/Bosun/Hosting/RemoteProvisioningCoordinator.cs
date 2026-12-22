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
/// <b>One pass at a time, always from the newest config.</b> A pass reads <see cref="IHostConfigStore.Current"/>
/// when it begins (the gate-and-read-inside pattern of <c>RemoteMcpListener.ApplyAsync</c>), and a request that
/// asks for everything while a pass is running stops that pass waiting and starts another from the newest
/// config. Passes never overlap, but their CALLS can: stopping the wait does not stop rcd applying the call, so
/// an older write can land after a newer one was sent.
/// </para>
/// <para>
/// <b>A host is known to match only when no earlier write for it could still land.</b> Every call stays on the
/// books until it really returns, whatever became of the pass that sent it, and a host is confirmed only when
/// its own call returned and no call sent before it is still out. When a call that was abandoned returns, it asks
/// for another pass, which reads the remote back (<c>EnsureRemoteAsync</c> writes only on a difference) and so
/// repairs a write that landed late, and only that pass confirms. A call whose outcome is unknown (it timed out,
/// or the connection broke after it was sent) may still be applied for a while after it returned, so the host
/// is neither called nor confirmed for <see cref="UnknownOutcomeWindow"/> after it; the retry timer is armed for
/// the end of the window. What cannot be proved: a request rcd holds for longer than that window, or never
/// answers at all. The host then stays refused (while its call is out, nothing is confirmed) and is released by
/// the timer after the window, or by an rcd restart, which ends every request the old process held
/// (<see cref="Invalidate"/>). Hosts are called concurrently, in config order, so one slow host holds up
/// neither the others' calls nor their confirmation. Concurrent <c>config/create</c> calls for different remotes
/// cannot lose each other's writes (rclone mutates and saves its in-memory config under one mutex, each create ends
/// with its own save, and the file is replaced by rename); see ADR-012's amendment, decision 1.
/// </para>
/// <para>
/// <b>The ledger is the safety property; this class keeps it true.</b> Before a call that may rewrite a
/// host's remote is sent, the host's entry is made unknown, so a call that is abandoned or lost leaves the
/// host refused by <see cref="MountSupervisor"/>, never trusted. A success records the definition that was
/// written; a failure records why. A pass that was cancelled, or that began under an rcd that has since been
/// declared gone (<see cref="Invalidate"/>), records nothing: its failure is about a process that no longer
/// exists.
/// </para>
/// <para>
/// <b>Retry.</b> A pass that leaves a host unconfirmed arms a timer on the injected clock, paced by
/// <c>global.backoff_seconds</c>, that asks for <see cref="ProvisioningScope.WhatIsMissing"/>. Any other
/// request (a recovery, a resume, a config change) restarts the ladder and runs at once. Nothing here holds
/// the supervisor's channel or waits for it: the ledger is read by the supervisor directly.
/// </para>
/// <para>
/// <b>Lock order.</b> <c>sync</c> only; never held across an <see langword="await"/>, and never held while
/// cancelling a pass (a cancelled pass resumes on the cancelling thread, and re-enters <c>sync</c>). The
/// ledger's own lock and its <see cref="RemoteLedger.Changed"/> event are reached under <c>sync</c> when a
/// result is recorded, so a result and an <see cref="Invalidate"/> are atomic; the handler only queues.
/// <c>failuresChanged</c> is called outside <c>sync</c>, on the pass's own thread. A subscriber of either that
/// throws is logged and does not end the pass, skip the retry or leave the loop marked as running.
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
    private CancellationTokenSource? pass;
    private ITimer? retryTimer;
    private BackoffState retryBackoff = BackoffState.Initial;
    private int rcdGeneration;
    private TaskCompletionSource idle = NewIdle(completed: true);

    /// <summary>Every call to rcd that has been sent and has not returned, by host. Cancelling our wait for a
    /// call tells us nothing about rcd, which may still apply it, so a call stays here until it really
    /// returns, whatever the pass that sent it has done.</summary>
    private readonly Dictionary<string, List<CallRecord>> calls = new(StringComparer.Ordinal);

    /// <summary>Hosts with a call whose outcome is unknown (it timed out, or the connection broke after it was
    /// sent), and until when rcd may still apply it. No call is made, and nothing is confirmed, before then.</summary>
    private readonly Dictionary<string, DateTimeOffset> unknownOutcomeUntil = new(StringComparer.Ordinal);

    private long callSequence;

    /// <summary>How long after a call with an unknown outcome returns that rcd is assumed able to still apply it.
    /// The rc client gives <c>config/create</c> ten seconds (<c>RcloneClient.ConfigTimeout</c>); a request rcd
    /// has already received is applied in milliseconds, so three times that is a margin, not a measurement. A
    /// request rcd holds for longer than this cannot be ruled out by anything Bosun can observe; see ADR-012's
    /// amendment of 2026-12-21.</summary>
    internal static readonly TimeSpan UnknownOutcomeWindow = TimeSpan.FromSeconds(30);

    private sealed class CallRecord(long sequence, int generation, DateTimeOffset startedAt)
    {
        public long Sequence { get; } = sequence;

        public int Generation { get; } = generation;

        public DateTimeOffset StartedAt { get; } = startedAt;

        public bool Settled { get; set; }

        /// <summary>The pass that sent it stopped waiting before it returned.</summary>
        public bool Abandoned { get; set; }

        public Task<CallResult> Task { get; set; } = System.Threading.Tasks.Task.FromResult(default(CallResult));
    }

    private readonly record struct CallResult(Exception? Failure, bool OutcomeUnknown);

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
    /// restarts a pass that is already running, from the newest config.</summary>
    public void Request(ProvisioningScope scope) => _ = RequestAsync(scope);

    /// <summary>Queues a pass, and completes when the coordinator is next idle: every pass requested so far,
    /// including one that overtook this one, has finished. A failed host does not delay that (its retry is a
    /// timer); a pass that finds rcd not healthy ends at once and is redone when rcd recovers.</summary>
    public Task RequestAsync(ProvisioningScope scope) => RequestCore(scope, resetLadder: true);

    private Task RequestCore(ProvisioningScope scope, bool resetLadder)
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
            // timer's own request keeps the ladder where it is; only a pass that fails again advances it.)
            if (resetLadder)
            {
                retryBackoff = BackoffState.Initial;
            }

            DisposeRetryTimer();

            if (scope == ProvisioningScope.Everything)
            {
                dirtyEverything = true;
                toCancel = pass;
            }
            else
            {
                dirtyMissing = true;
            }

            start = !running;
            if (start)
            {
                running = true;
                idle = NewIdle(completed: false);
            }

            waiting = idle.Task;
        }

        // Outside the lock: the cancelled pass resumes right here, on this thread, and re-enters it.
        CancelQuietly(toCancel);

        if (start)
        {
            _ = RunAsync();
        }

        return waiting;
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

    /// <summary>rcd is not healthy (crashed, restarting, never started): every remote in it is gone. Nothing
    /// is known about any host any more, a pass already running is marked stale (it finishes its round
    /// against whatever rcd answers, and records nothing), and nothing is retried until <see cref="Request"/>
    /// is called after rcd is healthy again.</summary>
    /// <remarks>
    /// The running pass is not cancelled: rclone's restarts are coalesced by <c>StartupOrchestrator</c>'s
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
            DisposeRetryTimer();
            retryBackoff = BackoffState.Initial;
            unknownOutcomeUntil.Clear();
            ledger.Clear();
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? toCancel;
        lock (sync)
        {
            if (stopped)
            {
                return;
            }

            stopped = true;
            toCancel = pass;
            dirtyEverything = false;
            dirtyMissing = false;
            DisposeRetryTimer();
        }

        // Outside the lock, like every cancel here: the linked pass resumes on this thread.
        CancelQuietly(disposed);
        CancelQuietly(toCancel);
    }

    /// <summary>The pass this was read from may have finished, and been disposed, since the lock was released.</summary>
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

    private async Task RunAsync()
    {
        try
        {
            while (true)
            {
                ProvisioningScope scope;
                CancellationTokenSource mine;
                int generation;
                lock (sync)
                {
                    if (stopped || !(dirtyEverything || dirtyMissing))
                    {
                        FinishLocked();
                        return;
                    }

                    scope = dirtyEverything ? ProvisioningScope.Everything : ProvisioningScope.WhatIsMissing;
                    dirtyEverything = false;
                    dirtyMissing = false;
                    mine = CancellationTokenSource.CreateLinkedTokenSource(disposed.Token);
                    pass = mine;
                    generation = rcdGeneration;
                }

                try
                {
                    await PassAsync(scope, generation, mine.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!mine.IsCancellationRequested)
                {
                    logger.LogError(ex, "Provisioning the rclone remotes failed unexpectedly");
                }
                finally
                {
                    lock (sync)
                    {
                        pass = null;
                    }

                    mine.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            // Not reachable by design (everything above is caught). Never leave "running" set: that would
            // make every later request wait for a loop that is gone.
            logger.LogError(ex, "The rclone remote provisioning loop failed");
            lock (sync)
            {
                FinishLocked();
            }
        }
    }

    private void FinishLocked()
    {
        running = false;
        pass = null;
        idle.TrySetResult();
    }

    private async Task PassAsync(ProvisioningScope scope, int generation, CancellationToken token)
    {
        // Until rcd has once been healthy there is nothing to write to, and its first recovery asks for
        // everything. After that a pass runs even while rcd is down or restarting: it may be reaching a
        // process that has just come back (and then its writes are recorded, and are right), and one that
        // is not simply fails without being recorded (below). What a pass must never do is leave an edit
        // unasserted because rclone's status lagged the edit.
        if (rcloneHealthy())
        {
            everHealthy = true;
        }
        else if (!everHealthy || scope == ProvisioningScope.WhatIsMissing)
        {
            // WhatIsMissing is a resume or a retry: with rcd down every host is "missing", and asking
            // for all of them again from a process that is not there only fails.
            return;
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
            foreach (var host in config.Hosts.Values)
            {
                Record(generation, token, host.Key, () => ledger.MarkFailed(host.Key, RemoteDefinition.Of(host), ex.Message), ex.Message);
            }

            ArmRetry(generation, config);
            return;
        }

        // Every host's call is sent before any is awaited, in config order, so one slow host holds up neither
        // the others' calls nor their confirmation. A request for everything abandons the waits, not the calls.
        var hostWork = new List<Task>();
        foreach (var host in config.Hosts.Values)
        {
            if (token.IsCancellationRequested)
            {
                break;
            }

            hostWork.Add(ProvisionHostAsync(host, scope, remoteProvisioner, generation, token));
        }

        await Task.WhenAll(hostWork).ConfigureAwait(false);
        if (token.IsCancellationRequested)
        {
            return;
        }

        // Hosts that left the config take their entries with them.
        lock (sync)
        {
            if (token.IsCancellationRequested || generation != rcdGeneration)
            {
                return;
            }

            ledger.Retain([.. config.Hosts.Keys]);
        }

        PruneFailures(config);
        ArmRetry(generation, config);
    }

    private async Task ProvisionHostAsync(
        HostConfig host, ProvisioningScope scope, IRcloneRemoteProvisioner remoteProvisioner, int generation, CancellationToken token)
    {
        var key = host.Key;
        var definition = RemoteDefinition.Of(host);
        if (scope == ProvisioningScope.WhatIsMissing && ledger.IsProvisioned(key, definition))
        {
            return;
        }

        CallRecord record;
        string? waitingOut = null;
        lock (sync)
        {
            if (token.IsCancellationRequested || generation != rcdGeneration)
            {
                return;
            }

            var now = time.GetUtcNow();
            if (unknownOutcomeUntil.TryGetValue(key, out var until) && now < until)
            {
                // An earlier request for this remote may still be applied by rcd. A call now would be read back
                // before it lands and confirm a remote that is about to change, so none is made until it cannot.
                waitingOut = $"an earlier request to rclone for this remote did not finish and may still be applied; " +
                    $"checking again in about {Math.Max(1, (int)Math.Ceiling((until - now).TotalSeconds))} s";
            }
            else if (scope == ProvisioningScope.WhatIsMissing && calls.TryGetValue(key, out var open) && open.Any(c => c.Generation == generation))
            {
                // Its settling asks for another pass; a second call now would only stack on the first.
                return;
            }

            if (waitingOut is null)
            {
                // The call may rewrite the remote. From here until it returns, nothing is known about it; if it
                // is abandoned, the host stays refused. A host already known to match this definition is left
                // alone: re-asserting what is already there cannot make it wrong. (Not Record: a failure already
                // shown stays shown until a call succeeds.)
                if (!ledger.IsProvisioned(key, definition))
                {
                    ledger.MarkUnknown(key);
                }

                record = new CallRecord(++callSequence, generation, now);
                if (!calls.TryGetValue(key, out var list))
                {
                    calls[key] = list = [];
                }

                list.Add(record);
            }
            else
            {
                record = null!;
            }
        }

        if (waitingOut is not null)
        {
            if (!Failures.ContainsKey(key))
            {
                Record(generation, token, key, () => ledger.MarkFailed(key, definition, waitingOut), waitingOut);
            }

            return;
        }

        // Sent here, on this thread: nothing between the decision and the call waits.
        record.Task = RunCallAsync(record, key, host, remoteProvisioner);

        CallResult result;
        try
        {
            result = await record.Task.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Superseded or shutting down. Only our wait ends: rcd may still apply the call, so it stays on the
            // books until it returns, and its return asks for another pass (RunCallAsync).
            lock (sync)
            {
                if (!record.Settled)
                {
                    record.Abandoned = true;
                }
            }

            logger.LogDebug("Stopped waiting for the rclone remote of {HostKey}; the call may still be applied", key);
            return;
        }

        if (result.Failure is null)
        {
            bool confirm;
            lock (sync)
            {
                // Known to match only if no earlier call for this host could still land after the read-back this
                // one did, and no call with an unknown outcome could.
                confirm = !token.IsCancellationRequested
                    && generation == rcdGeneration
                    && !(calls.TryGetValue(key, out var earlier)
                        && earlier.Any(c => c.Generation == generation && c.Sequence < record.Sequence))
                    && !(unknownOutcomeUntil.TryGetValue(key, out var window) && record.StartedAt < window);
            }

            if (confirm)
            {
                Record(generation, token, key, () => ledger.MarkProvisioned(key, definition), null);
            }
            else
            {
                logger.LogInformation(
                    "The rclone remote of {HostKey} is not confirmed yet: an earlier request for it has not finished; it is checked again when it does",
                    key);
            }

            return;
        }

        if (!IsCurrent(generation) || !rcloneHealthy())
        {
            // rcd was replaced, or is not up, while this round ran: the call went to a process that is gone, and
            // says nothing about the host. The round for the rcd that is up follows.
            logger.LogDebug(result.Failure, "Provisioning the rclone remote for {HostKey} failed against an rcd that has since been replaced", key);
            return;
        }

        logger.LogError(
            result.Failure,
            "Failed to provision the rclone remote for host {HostKey}; Bosun will not mount it until the remote " +
            "is set up, and keeps retrying. Every other host is unaffected",
            key);
        Record(generation, token, key, () => ledger.MarkFailed(key, definition, result.Failure.Message), result.Failure.Message);
    }

    /// <summary>Makes one call and keeps the books on it. Runs on rcd's own timing, not the pass's: nothing here
    /// is cancelled by a newer request, only by shutdown.</summary>
    private async Task<CallResult> RunCallAsync(CallRecord record, string key, HostConfig host, IRcloneRemoteProvisioner remoteProvisioner)
    {
        CallResult result;
        try
        {
            await remoteProvisioner.EnsureRemoteAsync(host, disposed.Token).ConfigureAwait(false);
            result = new CallResult(null, false);
        }
        catch (Exception ex)
        {
            result = new CallResult(ex, IsOutcomeUnknown(ex));
        }

        bool askAgain;
        lock (sync)
        {
            record.Settled = true;
            if (calls.TryGetValue(key, out var list))
            {
                list.Remove(record);
                if (list.Count == 0)
                {
                    calls.Remove(key);
                }
            }

            var current = record.Generation == rcdGeneration && !stopped;
            // While rcd is reported down the call went to a process that is gone or going (and a replacement starts
            // with no request pending), so there is nothing that could still land.
            if (result.OutcomeUnknown && current && rcloneHealthy())
            {
                unknownOutcomeUntil[key] = time.GetUtcNow() + UnknownOutcomeWindow;
            }

            askAgain = current && record.Abandoned;
        }

        if (askAgain)
        {
            // Nobody was waiting for this one, and the pass that replaced it could not confirm the host while it
            // was out. Read the remote back now that it cannot change under us (and rewrite it if it did).
            _ = RequestCore(ProvisioningScope.WhatIsMissing, resetLadder: false);
        }

        return result;
    }

    /// <summary>True when rcd may have applied the call, or may yet. A timeout, a connection that broke after the
    /// request went out, or a cancelled call say nothing about rcd. An error rcd itself answered with says it did
    /// not apply it.</summary>
    private static bool IsOutcomeUnknown(Exception ex) =>
        ex is RcloneRcTimeoutException or OperationCanceledException or TimeoutException or HttpRequestException or System.IO.IOException;

    private bool IsCurrent(int generation)
    {
        lock (sync)
        {
            return generation == rcdGeneration;
        }
    }

    /// <summary>Applies one host's result to the ledger and the failure list, as one step with respect to
    /// <see cref="Invalidate"/> and to a newer request. Records nothing when the pass has been cancelled, or
    /// when rcd has been declared gone since it began (the result is about a process that no longer
    /// exists); the pass itself goes on, and the round for the new rcd follows.</summary>
    private void Record(int generation, CancellationToken token, string key, Action ledgerWrite, string? failure)
    {
        IReadOnlyDictionary<string, string>? changed = null;
        lock (sync)
        {
            if (token.IsCancellationRequested || generation != rcdGeneration)
            {
                return;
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
                changed = new Dictionary<string, string>(failures, StringComparer.Ordinal);
            }
            else if (failure is not null && (!had || before != failure))
            {
                failures[key] = failure;
                changed = new Dictionary<string, string>(failures, StringComparer.Ordinal);
            }
        }

        NotifyFailures(changed);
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

    /// <summary>After a pass: when a host is still unconfirmed, retry on the ladder, from the config the pass
    /// used (the ladder is a global setting, so the newest value is read).</summary>
    private void ArmRetry(int generation, BosunConfig config)
    {
        lock (sync)
        {
            if (stopped || generation != rcdGeneration || dirtyEverything || dirtyMissing || !rcloneHealthy())
            {
                return;
            }

            var now = time.GetUtcNow();
            var anyFree = false;
            TimeSpan? soonestWindowEnd = null;
            foreach (var host in config.Hosts.Values)
            {
                if (ledger.IsProvisioned(host.Key, RemoteDefinition.Of(host)))
                {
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

            if (!anyFree && soonestWindowEnd is null)
            {
                retryBackoff = BackoffState.Initial;
                return;
            }

            TimeSpan delay;
            if (anyFree)
            {
                retryBackoff = retryBackoff.RecordFailure();
                delay = TimeSpan.FromSeconds(Math.Max(retryBackoff.NextDelaySeconds(store.Current.Global.BackoffSeconds), 1));
                if (soonestWindowEnd is { } end && end < delay)
                {
                    delay = end;
                }
            }
            else
            {
                // Only hosts waiting out a call that may still land: the ladder is for failures, not for this.
                delay = soonestWindowEnd!.Value;
            }

            DisposeRetryTimer();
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

    private void DisposeRetryTimer()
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
