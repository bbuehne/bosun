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
/// asks for everything while a pass is running cancels that pass and starts another from the newest config.
/// Passes never overlap, so a slower older write cannot land after a newer one: the old call has returned,
/// or been abandoned, before the new one is sent. (Abandoning an HTTP call does not stop rcd applying it, so
/// <c>EnsureRemoteAsync</c>'s own read-then-write-on-difference is what repairs the rare write that lands
/// late: the pass that follows reads it back and rewrites it.)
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
/// <c>failuresChanged</c> is called outside <c>sync</c>, on the pass's own thread.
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

        foreach (var host in config.Hosts.Values)
        {
            if (token.IsCancellationRequested)
            {
                return;
            }

            var key = host.Key;
            var definition = RemoteDefinition.Of(host);
            if (scope == ProvisioningScope.WhatIsMissing && ledger.IsProvisioned(key, definition))
            {
                continue;
            }

            // The call may rewrite the remote. From here until it returns, nothing is known about it; if
            // it is abandoned, the host stays refused. A host already known to match this definition is left
            // alone: re-asserting what is already there cannot make it wrong.
            if (!ledger.IsProvisioned(key, definition))
            {
                lock (sync)
                {
                    // Not Record: a failure already shown stays shown until a call succeeds.
                    if (!token.IsCancellationRequested && generation == rcdGeneration)
                    {
                        ledger.MarkUnknown(key);
                    }
                }
            }

            try
            {
                await remoteProvisioner.EnsureRemoteAsync(host, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (token.IsCancellationRequested)
            {
                // Superseded or shutting down: a failure of a call nobody is waiting for.
                logger.LogDebug(ex, "Provisioning the rclone remote for {HostKey} was abandoned", key);
                return;
            }
            catch (Exception ex)
            {
                if (!IsCurrent(generation) || !rcloneHealthy())
                {
                    // rcd was replaced, or is not up, while this round ran: the call went to a process that is
                    // gone, and says nothing about the host. The round for the rcd that is up follows.
                    logger.LogDebug(ex, "Provisioning the rclone remote for {HostKey} failed against an rcd that has since been replaced", key);
                    continue;
                }

                logger.LogError(
                    ex,
                    "Failed to provision the rclone remote for host {HostKey}; Bosun will not mount it until the remote " +
                    "is set up, and keeps retrying. Every other host is unaffected",
                    key);
                Record(generation, token, key, () => ledger.MarkFailed(key, definition, ex.Message), ex.Message);
                continue;
            }

            Record(generation, token, key, () => ledger.MarkProvisioned(key, definition), null);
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

            ledgerWrite();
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

        if (changed is not null)
        {
            failuresChanged(changed);
        }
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

        if (changed is not null)
        {
            failuresChanged(changed);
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

            var unconfirmed = config.Hosts.Values.Any(h => !ledger.IsProvisioned(h.Key, RemoteDefinition.Of(h)));
            if (!unconfirmed)
            {
                retryBackoff = BackoffState.Initial;
                return;
            }

            retryBackoff = retryBackoff.RecordFailure();
            var delay = TimeSpan.FromSeconds(Math.Max(retryBackoff.NextDelaySeconds(store.Current.Global.BackoffSeconds), 1));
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
