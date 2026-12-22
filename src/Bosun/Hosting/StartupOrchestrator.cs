using Bosun.Configuration;
using Bosun.Health;
using Bosun.Rclone;
using Bosun.Rclone.Process;
using Bosun.Supervisor;
using Bosun.SystemEventIntegration;
using Bosun.Terminal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Bosun.Hosting;

/// <summary>
/// The ONE hosted service that owns ADR-012 Decision 1's ordered startup sequence (bs-6f9):
///
/// <code>
/// load config -&gt; write Terminal fragment -&gt; detect WinFsp -&gt; start rclone rcd + health check
///   -&gt; provision remotes -&gt; adopt-or-clear existing mounts -&gt; run the supervisor
/// </code>
///
/// Also resolves bs-127 (register <see cref="RcloneProcessService"/> as a hosted service),
/// bs-bw4 (nothing was calling <see cref="IRcloneRemoteProvisioner.EnsureRemoteAsync"/>), and
/// bs-3lt (nothing was calling <see cref="FragmentRewriteCoordinator"/>): this class is now the
/// one place that calls all three, in the order that makes them correct.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why the Terminal fragment write is early and ungated (bs-3lt).</b> It runs immediately after
/// config loads -- before WinFsp detection, before rclone -- and is never skipped just because a
/// LATER step failed. ADR-012's whole degradation model rests on Terminal profiles being the half
/// of Bosun that keeps working when mounting cannot; putting the write after WinFsp/rclone would
/// mean a machine with neither (the maintainer's own machine, today) gets no working profiles
/// either, which defeats the point. A write failure here is its own degradation -- recorded in
/// <see cref="StartupReadiness.TerminalFragmentWritten"/> /
/// <see cref="StartupReadiness.TerminalFragmentFaultMessage"/> with a causal reason (ADR-012
/// Decision 3) -- and must never abort startup or disable mounting; see the try/catch around it
/// below.
/// </para>
/// <para>
/// <b>Why one hosted service and not several independent <c>AddHostedService</c> registrations.</b>
/// The order above is load-bearing (see the class-level doc on the individual steps below), and
/// ADR-012 is explicit that scattering it across independent hosted-service registrations "encodes
/// the sequence somewhere invisible and fragile". <see cref="RcloneProcessService"/> and
/// <see cref="MountSupervisor"/> are therefore resolved here as plain singletons and driven
/// directly -- <c>StartAsync</c>/<c>StopAsync</c> calls issued by this class, in this order --
/// rather than each being independently registered via <c>AddHostedService</c>, which would hand
/// their relative ordering back to DI registration order (exactly the failure mode this ADR exists
/// to avoid).
/// </para>
/// <para>
/// <b>Fail-soft, never fail-fast.</b> Every step below is wrapped so a failure updates
/// <see cref="Current"/> rather than throwing out of <see cref="StartAsync"/> -- an
/// <see cref="IHostedService.StartAsync"/> that throws aborts the ENTIRE host, which is exactly
/// the uniform-fail-fast policy ADR-012 rejects for every condition except "cannot construct the
/// host at all" (that one case is <see cref="BootstrapOrchestrator"/>'s job, a phase earlier than
/// this class even exists).
/// </para>
/// <para>
/// <b>Why <see cref="IHostConfigStore"/> is resolved via <see cref="IServiceProvider"/> rather
/// than constructor-injected.</b> Its registered factory (<c>BosunHostFactory</c>) does real,
/// synchronous file I/O and throws on an invalid or unreadable first load. This class must be the
/// FIRST and ONLY thing that ever attempts that resolution, exactly once, inside a
/// <see langword="try"/>/<see langword="catch"/> -- constructor injection would let the DI
/// container attempt it implicitly (and uncatchably, from this class's point of view) the moment
/// something else asked for an <see cref="IHostConfigStore"/>. The same reasoning applies to
/// <see cref="FragmentRewriteCoordinator"/>, <see cref="RcloneProcessService"/>,
/// <see cref="IRcloneRemoteProvisioner"/>, and <see cref="MountSupervisor"/>: each depends on
/// <see cref="IHostConfigStore"/> transitively, so none of them may be resolved before this class
/// has confirmed config loaded successfully. This is also why <see cref="FragmentRewriteCoordinator"/>
/// is registered in <c>BosunHostFactory</c> but never independently resolved or
/// constructor-injected anywhere else -- its own class remarks record the same constraint from the
/// other side.
/// </para>
/// <para>
/// <b>Why <see cref="MountSupervisor"/> (the concrete type) and not <see cref="IMountSupervisor"/>.</b>
/// <see cref="MountSupervisor.RunAsync"/> -- the loop that actually pumps its internal command
/// channel -- is deliberately not on the interface (every other <see cref="IMountSupervisor"/>
/// method uses <c>EnqueueAndWait</c>, which posts to that same channel and deadlocks forever if
/// nothing is dequeuing it). This class is the first thing in the codebase to run that loop in
/// production (previously, nothing did -- see <c>bs-7ck</c>), which is why it must start the loop
/// BEFORE issuing the very first command (<see cref="IMountSupervisor.StartAsync"/>) rather than
/// after.
/// </para>
/// <para>
/// <b>The startup window (bs-k4yc).</b> <see cref="IMountSupervisor.StartAsync"/> probes every
/// enabled host in turn, up to <c>global.probe_timeout_seconds</c> (5 s by default) for each
/// unreachable one, and holds the supervisor's single command channel the whole time. This class used
/// to subscribe to rclone's status, to config reloads and to system events only AFTER it returned, so
/// anything that happened meanwhile was lost: an rcd that recovered (the mounting gate stayed shut and
/// no remote was ever provisioned), a <c>hosts.toml</c> edit (never applied), a suspend (nothing
/// unmounted, Invariant I8). Now:
/// </para>
/// <list type="bullet">
/// <item><b>Rclone status</b> is subscribed to before rcd is started. While this class's own
/// sequence is provisioning, an event only counts itself (<c>rcloneEpoch</c>); the sequence hands
/// over, in the same step that queues the supervisor's start, to a reconcile loop that acts on
/// rclone's CURRENT status, one pass at a time (<see cref="RunRcloneReconcileLoopAsync"/>). Provisioning,
/// readiness and the banner follow at once, during the supervisor's start. The mounting gate and the
/// supervisor reconcile are commands on the supervisor's channel, so they take effect when the start
/// finishes: a change in either direction is queued behind it, in order, and the last one queued is
/// the one for the latest status.</item>
/// <item><b>Config reloads</b> are subscribed to before the supervisor's start is queued, which makes
/// every ordering of a reload and the start safe (see <see cref="MountSupervisor"/>'s start and
/// config-change handling).</item>
/// <item><b>System events</b> are subscribed to before the start is queued, but the source is
/// started only AFTER it is, so an event can only ever be queued behind the start, never ahead of it
/// (a suspend ahead of the start would run against an empty host set, and the start would then adopt
/// surviving mounts nothing would drain). A suspend that arrives during the start closes the I8
/// gate at once (<see cref="IMountSupervisor.SuspendAsync"/> does that on the caller's thread), so
/// nothing mounts from then on; what is already up is drained as soon as the start gives the channel
/// back. The probes the start is inside are cut by the suspend (bs-v3ka), so what remains is the time of a
/// call that cannot be cancelled (the adoption's listing of mounts, a <c>mount/mount</c> already sent): see
/// ADR-012's amendment 3.</item>
/// <item><b>Provisioning the rclone remotes (bs-dh6n)</b> is one path, <c>RemoteProvisioningCoordinator</c>,
/// whoever asks: startup, an rclone recovery, a config change, a resume and its own retry timer. One pass
/// runs at a time, from the newest config; a request for everything cancels a pass in flight and starts the
/// next from the newest config, so a slower older write cannot land after a newer one. What it learns goes
/// into a <see cref="RemoteLedger"/> the supervisor reads directly: a host whose remote is not known to match
/// the definition the supervisor holds for it is not mounted, and is mounted the moment it is (the retry,
/// paced by <c>global.backoff_seconds</c>, needs no user action). The supervisor's channel is never held for
/// it, so a suspend is exactly as prompt as before (I8).</item>
/// <item>A start that is <b>cancelled</b> is torn down like a shutdown (bs-xpx3): everything it attached is
/// detached and disposed, the supervisor's loop is cancelled (not asked to stop by a command that would queue
/// behind its own start) and rcd is stopped, which takes every mount with it; one that is stopped
/// (<see cref="StopAsync"/>) tears down what was attached and, under <c>lifecycleGate</c>, attaches
/// nothing afterwards.</item>
/// </list>
/// </remarks>
public sealed class StartupOrchestrator : IHostedService, IAsyncDisposable
{
    private readonly IServiceProvider services;
    private readonly BosunHostOptions options;
    private readonly IFirstRunConfigBootstrapper firstRunBootstrapper;
    private readonly IWinFspDetector winFspDetector;
    private readonly ILogger<StartupOrchestrator> logger;

    private readonly object readinessGate = new();

    private IHostConfigStore? configStore;
    private FragmentRewriteCoordinator? fragmentRewriteCoordinator;
    private ConfigReloadHealthReporter? configReloadHealth;
    private RcloneProcessService? rcloneProcessService;
    private RemoteLedger? remoteLedger;
    private RemoteProvisioningCoordinator? provisioning;
    private MountSupervisor? mountSupervisor;
    private ISystemEventSource? systemEventSource;
    private SystemEventSupervisorAdapter? systemEventAdapter;
    private CancellationTokenSource? supervisorLoopCts;
    private Task? supervisorLoopTask;
    private readonly IAppHealthReporter? health;
    private StartupReadiness current = StartupReadiness.Initial;
    private volatile bool stopped;
    private bool autostartTabsAttempted;

    // ----------------------------------------------------------------------------------------
    // bs-k4yc: the startup window. See the class remarks ("The startup window") for the design.
    // ----------------------------------------------------------------------------------------

    /// <summary>Makes "stopped" and "attach a runtime subscription" mutually exclusive: a
    /// subscription is either made before <see cref="StopAsync"/> sets <see cref="stopped"/> (and is
    /// then visible to its teardown) or not made at all. Without it, a shutdown arriving while the
    /// supervisor's start is still running would find nothing to dispose, and the subscriptions
    /// made afterwards would live for the rest of the process (SystemEvents' event is static).</summary>
    private readonly object lifecycleGate = new();

    /// <summary>Guards the rclone bookkeeping below. Never held across an <see langword="await"/>;
    /// the only calls made under it are the supervisor's enqueue-only methods.
    /// Lock order, where both are needed: <c>readinessGate</c> then <c>rcloneSync</c>, never the
    /// reverse.</summary>
    private readonly object rcloneSync = new();

    /// <summary>Incremented by every <see cref="RcloneProcessService.StatusChanged"/>.</summary>
    private long rcloneEpoch;

    /// <summary>Every epoch up to and including this one is reflected in readiness, remotes and the
    /// mounting gate. The reconcile loop runs while this is behind <see cref="rcloneEpoch"/>.</summary>
    private long rcloneReconciledEpoch;

    /// <summary>True from before rclone is started until the supervisor's start has been queued:
    /// the initial sequence owns every reaction to rclone's status, and an event only counts itself
    /// (<see cref="rcloneEpoch"/>) so the sequence can notice it.</summary>
    private bool rcloneStartupHolds;

    private bool rcloneLoopRunning;
    private TaskCompletionSource? rcloneIdle;

    /// <summary>Cancelled when <see cref="StopAsync"/> begins; stops the rclone reconcile loop and any
    /// supervisor command it has queued.</summary>
    private readonly CancellationTokenSource shutdownCts = new();

    /// <summary>The token of <see cref="shutdownCts"/>, taken once at construction. Read by the rclone
    /// event handler and the reconcile loop, which run on rclone's threads and can be in flight when
    /// <see cref="DisposeAsync"/> disposes the source; <see cref="CancellationTokenSource.Token"/> throws
    /// <see cref="ObjectDisposedException"/> after that, a captured token does not.</summary>
    private readonly CancellationToken shutdownToken;

    /// <summary>Set once, in step 2 of <see cref="RunSequenceAsync"/>, and read afterwards by
    /// every later push of <see cref="MountingAvailability"/> (bs-yvw.1) -- WinFsp presence is
    /// detected once at startup and does not change at runtime, unlike rclone health.</summary>
    private bool winFspInstalled;

    public StartupOrchestrator(
        IServiceProvider services,
        BosunHostOptions options,
        IFirstRunConfigBootstrapper firstRunBootstrapper,
        IWinFspDetector winFspDetector,
        ILogger<StartupOrchestrator> logger)
    {
        this.services = services;
        this.options = options;
        this.firstRunBootstrapper = firstRunBootstrapper;
        this.winFspDetector = winFspDetector;
        this.logger = logger;
        shutdownToken = shutdownCts.Token;

        // Optional (bs-yyg): resolved, not injected, so a host without the health model -- every
        // pre-existing test harness -- still works. Resolved here, in the constructor, because the
        // service's startup grace period is measured from when it is created, and that should be
        // when Bosun starts starting, not when something first asks for it.
        health = services.GetService<IAppHealthReporter>();
    }

    public StartupReadiness Current
    {
        get
        {
            lock (readinessGate)
            {
                return current;
            }
        }
        private set
        {
            lock (readinessGate)
            {
                current = value;
            }
        }
    }

    /// <summary>Raised every time <see cref="Current"/> changes. The window layer subscribes (the
    /// config-state banner in <c>App</c>), as does anything else that reads <see cref="Current"/>.</summary>
    public event EventHandler<StartupReadinessChangedEventArgs>? ReadinessChanged;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RunSequenceAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // See the class remarks: StartAsync must never throw. Whatever readiness had already
            // been published for earlier, successful steps is left standing -- including the
            // runtime subscriptions: the supervisor may be running by now, and taking its suspend
            // handling away would be worse than leaving it in place (Invariant I8).
            logger.LogCritical(ex, "Unexpected failure in the startup sequence; continuing with whatever succeeded so far");
        }
        catch (Exception)
        {
            // Startup was cancelled (the host is giving up), so nothing is going to run Bosun, and nothing is
            // promised a StopAsync (bs-xpx3): what the sequence started is torn down here, as a shutdown would,
            // and the cancellation reaches the host. A mount sent after this point could not be taken down for
            // a suspend (the events are detached), and the supervisor's own start may still be inside a call,
            // so the supervisor is stopped by cancelling its loop, not by a command queued behind that start.
            await TearDownAfterCancelledStartAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // Idempotency guard: .NET's generic host calls IHostedService.StopAsync exactly once per
        // lifecycle, so this should never fire in production -- it exists because a SECOND call
        // (found while testing this class: a test harness calling StopAsync both explicitly and
        // from its own teardown) would otherwise hang forever. The second call's
        // mountSupervisor.StopAsync/rcloneProcessService.StopAsync would post to a channel/await a
        // loop task that the FIRST call already tore down, and nothing would ever be there to
        // dequeue or complete it -- a real, reachable deadlock, not a theoretical one.
        bool alreadyStopped;
        Task? earlier;
        lock (lifecycleGate)
        {
            alreadyStopped = stopped;
            earlier = cancelledStartTeardown;
            if (!alreadyStopped)
            {
                // Under the same lock the sequence takes to attach a subscription, so none is attached
                // after this point (bs-k4yc): a shutdown that arrives while the supervisor's start is
                // still running tears down everything attached before it and nothing after.
                stopped = true;
            }
        }

        if (alreadyStopped)
        {
            if (earlier is null)
            {
                logger.LogDebug("StopAsync called again after already stopping; ignoring");
                return;
            }

            // A start that was cancelled has already torn everything down (bs-xpx3); this shutdown only
            // waits for that to be finished, within its own deadline.
            logger.LogDebug("StopAsync after a cancelled start: waiting for its teardown");
            try
            {
                await earlier.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogStopFailure(ex, "The teardown of the cancelled start", cancellationToken);
            }

            return;
        }

        await ShutDownAsync(queueSupervisorStop: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The generic host cancelled the start (bs-xpx3). What a shutdown does, except that the supervisor is not
    /// asked to stop with a command: that command would queue behind the supervisor's own start, which may be inside
    /// a call that is not cancelled. Its loop is cancelled instead, and rclone's rcd is stopped, which takes every
    /// mount with it (as at exit). Bounded: a cancelled start is on the way out and must not hang the host.</summary>
    private async Task TearDownAfterCancelledStartAsync()
    {
        using var budget = new CancellationTokenSource(CancelledStartTeardownBudget);
        Task teardown;
        lock (lifecycleGate)
        {
            if (stopped)
            {
                // A StopAsync is already doing it.
                return;
            }

            stopped = true;
            teardown = cancelledStartTeardown = ShutDownAsync(queueSupervisorStop: false, budget.Token);
        }

        try
        {
            await teardown.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Tearing down a cancelled start failed; the cancellation still reaches the host");
        }
    }

    private static readonly TimeSpan CancelledStartTeardownBudget = TimeSpan.FromSeconds(10);

    private Task? cancelledStartTeardown;

    private async Task ShutDownAsync(bool queueSupervisorStop, CancellationToken cancellationToken)
    {
        // bs-6to: from here "rclone is not running" and "the supervisor loop has stopped" are the
        // shutdown itself, not faults. Said first, before anything below stops either of them, so
        // the banner never flashes a Faulted state on a normal exit.
        health?.BeginShutdown();

        // Stops the rclone reconcile loop (and any supervisor command it has queued) before the
        // supervisor is stopped under it.
        shutdownCts.Cancel();

        // Unsubscribes from ISystemEventSource's events, then from the real static
        // SystemEvents/NetworkChange classes underneath it (bs-ohk); from IHostConfigStore's
        // ConfigChanged; and from rclone's StatusChanged. Torn down first, before anything else
        // here: SystemEvents holds its subscriber via a STATIC event (see Win32SystemEventSource's
        // remarks), so leaving this subscribed would leak the adapter -- and everything it
        // references, including this orchestrator -- for the remaining lifetime of the process even
        // though Bosun believes it has shut down.
        DetachRuntimeSubscriptions();

        fragmentRewriteCoordinator?.Dispose();
        provisioning?.Dispose();
        configReloadHealth?.Dispose();

        if (mountSupervisor is not null && queueSupervisorStop)
        {
            // Must happen BEFORE cancelling the loop below: IMountSupervisor.StopAsync posts to
            // the same command channel RunAsync pumps, and deadlocks forever if nothing is still
            // dequeuing it.
            //
            // Every wait below honours cancellationToken (bs-6to / ADR-020 Decision 7). A wedged
            // supervisor never reaches the StopAsync command, so an un-cancellable wait here is
            // what hung exit on 2026-10-01. Failures are logged and shutdown carries on to the
            // next step: nothing in a shutdown is allowed to stop the steps after it.
            try
            {
                await mountSupervisor.StopAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogStopFailure(ex, "MountSupervisor.StopAsync", cancellationToken);
            }
        }

        supervisorLoopCts?.Cancel();
        if (supervisorLoopTask is not null)
        {
            try
            {
                await supervisorLoopTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogStopFailure(ex, "Waiting for the supervisor loop to exit", cancellationToken);
            }
        }

        if (rcloneProcessService is not null)
        {
            try
            {
                await rcloneProcessService.StopAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogStopFailure(ex, "RcloneProcessService.StopAsync", cancellationToken);
            }
        }
    }

    private void LogStopFailure(Exception ex, string step, CancellationToken cancellationToken)
    {
        if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                "{Step} did not finish before the shutdown deadline; carrying on with the rest of shutdown", step);
        }
        else
        {
            logger.LogWarning(ex, "{Step} failed during shutdown", step);
        }
    }

    public ValueTask DisposeAsync()
    {
        supervisorLoopCts?.Dispose();
        shutdownCts.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Removes every subscription the startup sequence attaches for the running application: the
    /// system-event adapter and its source, the config-change handler and the rclone-status handler.
    /// Idempotent, and safe to call whether or not each was ever attached. Used by
    /// <see cref="StopAsync"/> and by a start that is cancelled partway (bs-k4yc).
    /// </summary>
    private void DetachRuntimeSubscriptions()
    {
        SystemEventSupervisorAdapter? adapter;
        ISystemEventSource? source;
        lock (lifecycleGate)
        {
            adapter = systemEventAdapter;
            source = systemEventSource;
            systemEventAdapter = null;
            systemEventSource = null;
        }

        if (source is not null)
        {
            source.Resume -= OnSystemResume;
        }

        adapter?.Dispose();
        source?.Dispose();

        if (configStore is not null)
        {
            configStore.ConfigChanged -= OnConfigStoreChanged;
            configStore.ConfigChanged -= OnConfigStoreChangedProvisionRemotes;
        }

        if (fragmentRewriteCoordinator is not null)
        {
            fragmentRewriteCoordinator.FaultChanged -= OnFragmentFaultChanged;
        }

        if (rcloneProcessService is not null)
        {
            rcloneProcessService.StatusChanged -= OnRcloneProcessStatusChanged;
        }
    }

    // ------------------------------------------------------------------------------------------
    // The ordered sequence (ADR-012 Decision 1)
    // ------------------------------------------------------------------------------------------

    private async Task RunSequenceAsync(CancellationToken ct)
    {
        // Step 1: load config. Guarantee the directory exists (and, on first run, write a valid
        // empty template into it) BEFORE ever resolving IHostConfigStore -- that resolution
        // constructs a FileSystemConfigWatcher, whose constructor throws if its directory is
        // missing (bs-008).
        var configState = ConfigReadinessState.Invalid;
        IReadOnlyList<string> configErrors = [];
        var isFirstRun = false;

        try
        {
            isFirstRun = firstRunBootstrapper.EnsureConfigExists(options.ConfigPath);
            configStore = services.GetRequiredService<IHostConfigStore>();
            configState = isFirstRun ? ConfigReadinessState.AwaitingFirstRun : ConfigReadinessState.Loaded;

            // bs-kj5: from here on a hand edit that fails to reload is logged and shown in the health
            // banner. Needs only the store, so it does not wait for (or depend on) the supervisor; and
            // it is optional, like every other use of the health model here.
            if (health is not null)
            {
                configReloadHealth = new ConfigReloadHealthReporter(configStore, health, logger);
            }

            // bs-dh6n: the one path that writes remotes, subscribed to config changes from here on, not
            // from the supervisor's start: an edit saved while the first provisioning is under way (or
            // before rclone is even up) used to reach the supervisor and never the remotes.
            CreateProvisioning();

            if (isFirstRun)
            {
                logger.LogInformation(
                    "No configuration found at {ConfigPath}; wrote a first-run template. Bosun will not " +
                    "reach or mount anything until hosts are added and Bosun is restarted.", options.ConfigPath);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            configErrors = ex is InvalidConfigException invalidConfig ? invalidConfig.Errors : [ex.Message];
            logger.LogError(
                ex, "hosts.toml at {ConfigPath} is invalid, or could not be prepared; mounting and remote " +
                "provisioning are disabled until this is fixed and Bosun is restarted", options.ConfigPath);
        }

        // Step 1b: write the initial Windows Terminal fragment (bs-3lt). Deliberately immediately
        // after config loads and BEFORE WinFsp/rclone -- see the class remarks on why this must be
        // early and ungated. Skipped only when there is no config to write from at all (ConfigState
        // == Invalid); a failure here is its own degradation, never fatal to the rest of startup.
        var fragmentWritten = false;
        string? fragmentFaultMessage = null;
        if (configState != ConfigReadinessState.Invalid)
        {
            try
            {
                fragmentRewriteCoordinator = services.GetRequiredService<FragmentRewriteCoordinator>();
                await fragmentRewriteCoordinator.WriteInitialAsync(ct).ConfigureAwait(false);
                fragmentWritten = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(
                    ex, "Failed to write the initial Windows Terminal fragment at {ConfigPath}; Terminal " +
                    "profiles may be missing or stale until a retry succeeds (Bosun keeps retrying), but mounting " +
                    "is unaffected", options.ConfigPath);
                fragmentFaultMessage = ex.Message;
            }
        }

        // Step 1c (bs-e28): open the session.autostart Terminal tabs, once, only for a Run-key launch.
        // Directly after the fragment write because the tabs open profiles that file defines, and
        // before rclone because tabs are independent of mounting (ADR-008): nothing here waits for
        // rcd, a probe or a mount, and a failure here never reaches them.
        OpenAutostartTerminalTabs(fragmentWritten);

        // Step 2: detect WinFsp. Independent of config -- always runs, always reported accurately,
        // regardless of what step 1 produced (ADR-012's fail-soft principle: a failed step
        // disables what depends on it and leaves everything else running). Wrapped for the same
        // reason every other step is: a real IWinFspDetector reads the registry and, while it does
        // not document throwing, nothing here should be the one step that turns an unexpected
        // exception into a readiness snapshot that never gets published at all.
        WinFspDetectionResult winFsp;
        try
        {
            winFsp = winFspDetector.Detect();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "WinFsp detection failed unexpectedly; treating it as not installed");
            winFsp = new WinFspDetectionResult { IsInstalled = false, Message = $"WinFsp detection failed: {ex.Message}" };
        }

        winFspInstalled = winFsp.IsInstalled;

        PublishReadiness(new StartupReadiness
        {
            ConfigState = configState,
            ConfigErrors = configErrors,
            TerminalFragmentWritten = fragmentWritten,
            TerminalFragmentFaultMessage = fragmentFaultMessage,
            WinFspInstalled = winFsp.IsInstalled,
            WinFspMessage = winFsp.Message,
            RcloneHealthy = false,
            RcloneFaultMessage = configState == ConfigReadinessState.Invalid
                ? "The configuration is invalid, so rclone's RC port and config path are unknown."
                : "rclone rcd has not been started yet.",
            SupervisorRunning = false,
        });

        // bs-dh6n: a fragment write that fails after this (the initial write's retry, or a rewrite after a
        // config change) is shown, and stops being shown when a write succeeds. Subscribed after the
        // first publish, which would otherwise overwrite what it says, and then brought up to date in
        // case a retry finished in between.
        if (fragmentRewriteCoordinator is not null)
        {
            fragmentRewriteCoordinator.FaultChanged += OnFragmentFaultChanged;
            OnFragmentFaultChanged(fragmentRewriteCoordinator.Fault);
        }

        if (configState == ConfigReadinessState.Invalid)
        {
            // Nothing past this point can run without a GlobalConfig: rcd's port and config path,
            // remote provisioning, and the mount supervisor's host set all come from it.
            return;
        }

        // Step 3: start rclone rcd + health check.
        var rcloneHealthy = await StartRcloneAsync(ct).ConfigureAwait(false);

        // Step 4: provision remotes. Only meaningful once rcd is actually answering -- every
        // config/create call would otherwise just fail with a connection error, one per host, for
        // no benefit (a host whose remote was never created fails its own deep probe naturally,
        // which is reported via ProvisioningFailuresByHost / MountBlockedReason instead).
        //
        // bs-dh6n: through the one coordinator, which reads the newest config when it begins, restarts if an
        // edit arrives meanwhile, and publishes each host's outcome (ProvisioningFailuresByHost) as it
        // goes. Nothing waits for it: the supervisor refuses a host whose remote is not confirmed and mounts it
        // when the ledger confirms it (the ledger's Changed event queues a sweep), so a host rclone is slow with
        // holds up no other host's drive (bs-dh6n).
        if (rcloneHealthy && provisioning is not null)
        {
            provisioning.Request(ProvisioningScope.Everything);
        }

        // Steps 5 + 6: adopt-or-clear (inside IMountSupervisor.StartAsync, per its own contract --
        // "before doing anything else") then run the supervisor. The supervisor always starts,
        // whether or not rclone/WinFsp are healthy: its shallow (TCP) idle probing needs neither,
        // so hosts still show live reachability even when nothing can actually mount yet (deep
        // probes and mount/mount calls simply keep failing gracefully -- MountSupervisor already
        // treats every rc call as fallible).
        //
        // Step 7 (system events, config reloads, rclone status changes) is no longer a step after
        // this one: those subscriptions are attached INSIDE this call, before the supervisor's start
        // is awaited, because that start can run for as long as every unreachable host's probe takes
        // and anything arriving in that time would otherwise be lost (bs-k4yc).
        var supervisorFault = await StartMountSupervisorAsync(rcloneHealthy, Current.RcloneFaultMessage, ct).ConfigureAwait(false);

        // bs-4js: the failure is published as STATE, not only logged. AppHealthService.ObserveStartup
        // turns SupervisorFaultMessage into the Faulted issue the tray icon and status window render.
        UpdateReadiness(c => c with { SupervisorRunning = supervisorFault is null, SupervisorFaultMessage = supervisorFault });
    }

    /// <summary>
    /// bs-e28: <c>session.autostart</c> opens a tab only when Bosun starts from the Run key at Windows
    /// login (<see cref="BosunHostOptions.OpenAutostartTerminalTabs"/>). Not on a manual start, a
    /// watchdog restart or a user restart; not on a config reload (this is called from
    /// <see cref="RunSequenceAsync"/> only, never from a ConfigChanged handler); and only if the
    /// fragment write succeeded, because the tabs open profiles that file defines. Never throws.
    /// </summary>
    private void OpenAutostartTerminalTabs(bool fragmentWritten)
    {
        if (!options.OpenAutostartTerminalTabs)
        {
            return;
        }

        // Once per process. The sequence runs once, so this is belt and braces: a second tab set
        // would be a visible duplicate the user has to close by hand.
        if (autostartTabsAttempted)
        {
            return;
        }

        autostartTabsAttempted = true;

        if (!fragmentWritten)
        {
            logger.LogWarning(
                "Skipping the session.autostart Terminal tabs: the Terminal fragment was not written, so the " +
                "profiles they would open may not exist");
            return;
        }

        try
        {
            var launcher = services.GetService<ITerminalTabLauncher>();
            if (launcher is null)
            {
                logger.LogWarning("Skipping the session.autostart Terminal tabs: no Terminal launcher is registered");
                return;
            }

            new AutostartTerminalTabs(launcher, logger).Open(configStore!.Current);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not open the session.autostart Terminal tabs; continuing without them");
        }
    }

    private async Task<bool> StartRcloneAsync(CancellationToken ct)
    {
        try
        {
            rcloneProcessService = services.GetRequiredService<RcloneProcessService>();

            // bs-k4yc: subscribe BEFORE starting, not after the whole initial sequence. Until the
            // sequence hands over (ReleaseRcloneHold), an event only counts itself; it does not
            // act, so the explicit provisioning below cannot race it (the reason this used to
            // subscribe last). What the old order could not do is hear a change that happened
            // while the supervisor's start was running -- up to five seconds per unreachable host.
            lock (rcloneSync)
            {
                rcloneStartupHolds = true;
            }

            rcloneProcessService.StatusChanged += OnRcloneProcessStatusChanged;

            await rcloneProcessService.StartAsync(ct).ConfigureAwait(false);

            // Counted BEFORE the status is read, so every event up to this count is reflected in
            // what is read next. An event that lands between the two is counted as unaccounted and
            // costs one redundant pass, never a missed one.
            long accountedFor;
            lock (rcloneSync)
            {
                accountedFor = rcloneEpoch;
            }

            var status = rcloneProcessService.Status;
            var faultKind = rcloneProcessService.FaultKind;
            var faultMessage = rcloneProcessService.LastFaultMessage;
            var healthy = status == RcloneProcessStatus.Healthy;
            health?.ObserveRclone(status, faultKind, faultMessage);

            lock (rcloneSync)
            {
                rcloneReconciledEpoch = Math.Max(rcloneReconciledEpoch, accountedFor);
            }

            UpdateReadiness(c => c with
            {
                RcloneHealthy = healthy,
                RcloneFaultMessage = healthy ? null : faultMessage,
            });
            return healthy;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Failed to start rclone rcd; mounting is disabled until this is fixed");
            health?.ObserveRclone(RcloneProcessStatus.Faulted, RcloneProcessFaultKind.LaunchFailed, ex.Message);
            UpdateReadiness(c => c with { RcloneHealthy = false, RcloneFaultMessage = ex.Message });
            return false;
        }
    }

    /// <returns><see langword="null"/> when the supervisor started; otherwise the failure's message
    /// (never null or empty in that case), which becomes <see cref="StartupReadiness.SupervisorFaultMessage"/>.</returns>
    private async Task<string?> StartMountSupervisorAsync(bool rcloneHealthy, string? rcloneFaultMessage, CancellationToken ct)
    {
        try
        {
            mountSupervisor = services.GetRequiredService<MountSupervisor>();

            // bs-dh6n: from here the supervisor mounts a host only through a remote the ledger says
            // matches the definition it holds for it. Before the start is queued, so not even the start's
            // own first mount is unchecked.
            if (remoteLedger is not null)
            {
                mountSupervisor.AttachRemoteLedger(remoteLedger);
            }

            // The loop MUST already be pumping the command channel before the first
            // EnqueueAndWait-based call (StartAsync included) is issued below, or that call
            // deadlocks forever waiting for work nothing is dequeuing -- see the class remarks.
            supervisorLoopCts = new CancellationTokenSource();
            health?.ObserveSupervisorLoop(started: true, isRunning: true);
            supervisorLoopTask = RunSupervisorLoopAsync(mountSupervisor, supervisorLoopCts.Token);

            // bs-k4yc: everything that can reach the supervisor while its start runs is attached
            // now, before the start is awaited. See "The startup window" in the class remarks.
            //
            // Config reloads attach before the start is queued: a reload that lands ahead of the
            // start in the supervisor's queue is ignored there (nothing is running yet) and the
            // start reads the newest config itself; one that lands after the start has read the
            // config is applied behind it. Either way it is not lost.
            SubscribeToConfigChanges();

            // The system-event adapter is built now (it only subscribes to the source's events) but
            // the source is started below, AFTER the start is queued: an OS event can then only be
            // queued behind the start, never ahead of it. A suspend queued ahead of the start would
            // run against an empty host set, and the start would then adopt surviving mounts that
            // nothing would ever drain.
            PrepareSystemEventAdapter();

            // bs-yvw.1: the mounting-availability gate MUST be in effect before StartAsync below
            // runs, not after. StartAsync enables every host and, for a persistent host whose
            // initial shallow probe already succeeds, attempts its very first mount SYNCHRONOUSLY
            // inside that same call (EnableHostAsync -> OnEnteredReadyAsync -> TryBeginMountAsync).
            // MountSupervisor's own default is "available", so pushing this afterwards would let
            // that first real-world attempt slip through ungated on the exact first run this fix
            // targets (WinFsp missing, persistent host, first launch).
            //
            // Both commands are QUEUED here, gate first, with nothing awaited between them: the
            // channel is FIFO, so the order is the order of these two statements. They are queued
            // under the same lock the rclone event path takes, together with handing over to that
            // path (see ReleaseRcloneHoldLocked), so no rclone event can fall between them: it is
            // either already counted here, or arrives after the hand-over and is acted on.
            Task gate, start;
            bool kickRcloneLoop;
            lock (rcloneSync)
            {
                // An event counted since the initial status was read is not reflected in the
                // initial provisioning, so the gate stays closed until the reconcile loop (kicked
                // below) has provisioned again and opened it. Opening it on the stale reading could
                // let a host mount against remotes a restarted rcd may not have, or has with an address Bosun has since replaced.
                var accounted = rcloneEpoch == rcloneReconciledEpoch;
                var availability = accounted
                    ? ComputeMountingAvailability(winFspInstalled, rcloneHealthy, rcloneFaultMessage)
                    : ComputeMountingAvailability(
                        winFspInstalled, rcloneHealthy: false, "rclone changed state while Bosun was starting");
                gate = mountSupervisor.SetMountingAvailabilityAsync(availability, ct);
                start = mountSupervisor.StartAsync(ct);
                kickRcloneLoop = ReleaseRcloneHoldLocked();
            }

            if (kickRcloneLoop)
            {
                _ = RunRcloneReconcileLoopAsync();
            }

            StartSystemEventSource();

            await Task.WhenAll(gate, start).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Failed to start the mount supervisor; no host will be probed or mounted this session");
            return string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;
        }
        finally
        {
            // Whatever happened above, rclone events must not stay parked behind a sequence that
            // is no longer going to hand over (a supervisor that could not be built, say).
            bool kick;
            lock (rcloneSync)
            {
                kick = ReleaseRcloneHoldLocked();
            }

            if (kick)
            {
                _ = RunRcloneReconcileLoopAsync();
            }
        }
    }

    private void SubscribeToConfigChanges()
    {
        lock (lifecycleGate)
        {
            if (stopped || configStore is null)
            {
                return;
            }

            // bs-7ck: the mount supervisor hears LATER config reloads. Gated by the caller on the
            // supervisor having been built, not on its start having succeeded: as long as its loop
            // is pumping, the channel this posts to is being read.
            configStore.ConfigChanged += OnConfigStoreChanged;
        }
    }

    /// <summary>
    /// Builds the adapter that turns system events into supervisor calls (bs-ohk), without yet
    /// starting the source. Fail-soft, like every other step here (ADR-012 Decision 2): a failure
    /// disables suspend/resume/network-change reactions for this session but never aborts startup.
    /// </summary>
    private void PrepareSystemEventAdapter()
    {
        lock (lifecycleGate)
        {
            if (stopped || mountSupervisor is null)
            {
                return;
            }

            try
            {
                var source = services.GetRequiredService<ISystemEventSource>();
                systemEventSource = source;

                // bs-dh6n: a remote whose provisioning failed is retried promptly on a resume, not only
                // when its ladder next fires. A request, not a supervisor command: it neither waits for the
                // channel nor holds it, so it cannot delay the suspend's drain or the resume's re-derivation.
                source.Resume += OnSystemResume;
                systemEventAdapter = new SystemEventSupervisorAdapter(
                    source,
                    mountSupervisor,
                    configStore!,
                    services.GetService<TimeProvider>() ?? TimeProvider.System,
                    services.GetRequiredService<ILogger<SystemEventSupervisorAdapter>>());
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(
                    ex, "Failed to subscribe to system power/network/session events; suspend/resume/network-change " +
                    "reactions are disabled this session");
            }
        }
    }

    private void StartSystemEventSource()
    {
        lock (lifecycleGate)
        {
            if (stopped || systemEventSource is null || systemEventAdapter is null)
            {
                return;
            }

            try
            {
                systemEventSource.Start();
                logger.LogInformation("Subscribed to system power/network/session events");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(
                    ex, "Failed to subscribe to system power/network/session events; suspend/resume/network-change " +
                    "reactions are disabled this session");
            }
        }
    }

    /// <summary>
    /// Composes the process-wide mounting-availability gate (bs-yvw.1) from the two independent
    /// signals that feed it, in the same priority order <see cref="StartupReadiness.MountBlockedReason"/>
    /// already establishes: WinFsp first (it is checked once, at startup, and does not change),
    /// then rclone health (which can flip at any time via <see cref="RcloneProcessService.StatusChanged"/>).
    /// The reason strings are deliberately the exact ones ADR-012 Decision 3's worked example and
    /// <see cref="StartupReadiness.MountBlockedReason"/> already use -- "WinFsp is not installed" --
    /// rather than anything generic like "mounting unavailable".
    /// </summary>
    private static MountingAvailability ComputeMountingAvailability(bool winFspInstalled, bool rcloneHealthy, string? rcloneFaultMessage)
    {
        if (!winFspInstalled)
        {
            return MountingAvailability.Unavailable(MountingUnavailableCause.WinFspMissing, "WinFsp is not installed");
        }

        if (!rcloneHealthy)
        {
            return MountingAvailability.Unavailable(
                MountingUnavailableCause.RcloneUnhealthy, rcloneFaultMessage ?? "rclone is not running");
        }

        return MountingAvailability.Available;
    }

    private async Task RunSupervisorLoopAsync(MountSupervisor supervisor, CancellationToken ct)
    {
        try
        {
            await supervisor.RunAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown path (StopAsync cancelled this token). Filtered on the token, NOT
            // the exception type (bs-x57): an unfiltered catch here read a TaskCanceledException
            // from an rc timeout as "normal shutdown" and swallowed the loop's death without a
            // single log line, for 2.5 days.
        }
        catch (Exception ex)
        {
            logger.LogCritical(ex, "The mount supervisor's processing loop crashed; mounts are no longer managed until Bosun restarts");
        }
        finally
        {
            // bs-yyg: the loop is the one thing whose silent death went unnoticed for 2.5 days, so
            // its exit is published to the health model -- unless this is the shutdown the token
            // asked for, which is not a fault. IsLoopRunning is read, not assumed: RunAsync clears
            // it on every exit path.
            if (!ct.IsCancellationRequested)
            {
                health?.ObserveSupervisorLoop(started: true, isRunning: supervisor.IsLoopRunning);
            }
        }
    }

    /// <summary>
    /// Builds the ledger and the one provisioning path (bs-dh6n) and subscribes the path to config changes.
    /// Needs only the store and the services the path resolves lazily, so it runs as soon as config has
    /// loaded and before rclone, WinFsp or the supervisor exist. Under <see cref="lifecycleGate"/> for the
    /// reason every subscription here is: none may be attached after <see cref="StopAsync"/> began.
    /// </summary>
    private void CreateProvisioning()
    {
        var ledger = new RemoteLedger();
        var coordinator = new RemoteProvisioningCoordinator(
            configStore!,
            () => services.GetRequiredService<IRcloneRemoteProvisioner>(),
            ledger,
            () => rcloneProcessService?.Status == RcloneProcessStatus.Healthy,
            failures => UpdateReadiness(c => c with { ProvisioningFailuresByHost = failures }),
            services.GetService<TimeProvider>() ?? TimeProvider.System,
            logger);

        lock (lifecycleGate)
        {
            remoteLedger = ledger;
            provisioning = coordinator;
            if (stopped)
            {
                return;
            }

            configStore!.ConfigChanged += OnConfigStoreChangedProvisionRemotes;
        }
    }

    /// <summary>Every config change asks for every remote to be asserted again. Raised on whichever thread
    /// reloaded the file; the request returns at once and the work runs on the coordinator's single loop,
    /// from the store's newest config (so which event this was does not matter).</summary>
    private void OnConfigStoreChangedProvisionRemotes(object? sender, ConfigChangedEventArgs e) =>
        provisioning?.Request(ProvisioningScope.Everything);

    private void OnSystemResume(object? sender, EventArgs e) => provisioning?.Request(ProvisioningScope.WhatIsMissing);

    private void OnFragmentFaultChanged(string? fault) => UpdateReadiness(c =>
        c.TerminalFragmentWritten == (fault is null) && c.TerminalFragmentFaultMessage == fault
            ? c
            : c with { TerminalFragmentWritten = fault is null, TerminalFragmentFaultMessage = fault });

    // ------------------------------------------------------------------------------------------
    // Recovery: RcloneProcessService.StatusChanged, from before rcd is started onwards (bs-k4yc)
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// Counts the event, queues the closing of the mounting gate if rcd is not healthy, and makes sure
    /// the reconcile loop will run. Everything else that must be done in order -- provisioning,
    /// readiness, opening the gate, reconciling the supervisor -- is done by
    /// <see cref="RunRcloneReconcileLoopAsync"/>, one pass at a time, from rclone's CURRENT status rather
    /// than from this event's payload, so the outcome never depends on which handler ran first.
    /// <para>
    /// The epoch is counted and the close is queued in ONE step under <see cref="rcloneSync"/>. The
    /// loop opens the gate only if the epoch it started from is still current, checked and queued
    /// under the same lock, so a close is either queued before that open (and the open follows it,
    /// correctly, because the loop saw the later status) or counted after it (and the loop runs again).
    /// A close queued after its epoch was counted, outside the lock, could land behind an open for a
    /// newer epoch while no newer epoch existed to bring the loop back: a closed gate on a healthy rcd.
    /// <see cref="RcloneProcessService"/> does not rule that interleaving out: <c>SetStatus</c> writes
    /// the status and raises the event without a lock, and it is called from the first start, the
    /// supervise loop, <c>RestartAsync</c> and <c>StopAsync</c>, which are separate threads and are
    /// only mostly serialised (a restart cancels the loop but a fault already in flight can still land).
    /// </para>
    /// </summary>
    private void OnRcloneProcessStatusChanged(object? sender, RcloneProcessStatusChangedEventArgs e)
    {
        health?.ObserveRclone(e.Status, e.FaultKind, e.Detail);

        // bs-dh6n: an rcd that is not healthy is going away or has just come back, so nothing is
        // known about any host's, whatever the startup sequence is doing, and a pass in flight is talking to
        // a process that is going away. Done first and synchronously, on rclone's own thread, so the
        // ledger is closed before the gate-close below is even queued.
        if (e.Status != RcloneProcessStatus.Healthy)
        {
            provisioning?.Invalidate();
        }

        bool holds, kick;
        Task? closed = null;
        lock (rcloneSync)
        {
            rcloneEpoch++;
            holds = rcloneStartupHolds;
            kick = !holds && !stopped && !rcloneLoopRunning;
            if (kick)
            {
                rcloneLoopRunning = true;
            }

            if (!holds && e.Status != RcloneProcessStatus.Healthy)
            {
                // bs-yvw.1: rclone rcd going unhealthy at runtime (crash, restart in progress) is the
                // same "mounting cannot possibly succeed" condition WinFsp-missing is, generalised --
                // close the gate rather than waiting for the next host to independently discover it
                // via a failing deep probe or mount/mount call. Queued here, not left to the loop,
                // because the loop may be busy provisioning for an earlier Healthy. Enqueue-only.
                closed = EnqueueMountingAvailabilityLocked(open: false, e.Detail, shutdownToken);
            }
        }

        try
        {
            if (!holds && e.Status != RcloneProcessStatus.Healthy)
            {
                // Outside the lock: takes readinessGate, which is taken before rcloneSync elsewhere.
                ApplyRcloneUnhealthyReadiness();
                ObserveBackgroundTask(closed, "closing the mounting gate");
            }
        }
        catch (Exception ex)
        {
            // Whatever this threw, the loop was marked as running above and nobody else will start it.
            logger.LogError(ex, "Publishing that rclone is not healthy failed");
        }
        finally
        {
            if (kick)
            {
                _ = RunRcloneReconcileLoopAsync();
            }
        }
    }

    /// <summary>
    /// Ends the initial sequence's ownership of rclone events. Returns true when events were counted
    /// that the sequence has not accounted for, in which case the caller must start the loop (after
    /// releasing the lock). Caller holds <see cref="rcloneSync"/>.
    /// </summary>
    private bool ReleaseRcloneHoldLocked()
    {
        if (!rcloneStartupHolds)
        {
            return false;
        }

        rcloneStartupHolds = false;
        if (stopped || rcloneLoopRunning || rcloneEpoch == rcloneReconciledEpoch)
        {
            return false;
        }

        rcloneLoopRunning = true;
        return true;
    }

    /// <summary>
    /// A restarted <c>rclone rcd</c> knows nothing about mounts this process believes are up
    /// (<c>mount/listmounts</c> on a fresh process returns empty -- docs/ARCHITECTURE.md §6), and
    /// it also knows nothing about any remote Bosun had previously provisioned into its OWN
    /// in-memory config, so remotes are re-provisioned here too, not just reconciled.
    /// <para>
    /// One loop, one pass at a time. While <see cref="rcloneReconciledEpoch"/> is behind
    /// <see cref="rcloneEpoch"/> it runs a pass for the status rclone has NOW: a pass may span
    /// several events (Starting, then Healthy), and an event that arrives during a pass makes it
    /// run once more. The last pass therefore always describes the latest status.
    /// </para>
    /// </summary>
    private async Task RunRcloneReconcileLoopAsync()
    {
        var ct = shutdownToken;
        try
        {
            while (true)
            {
                long target;
                lock (rcloneSync)
                {
                    if (stopped || rcloneEpoch == rcloneReconciledEpoch)
                    {
                        FinishRcloneLoopLocked();
                        return;
                    }

                    target = rcloneEpoch;
                }

                try
                {
                    await ReconcileRcloneAsync(target, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogError(ex, "Failed to reconcile after rclone rcd changed state");
                }

                lock (rcloneSync)
                {
                    rcloneReconciledEpoch = Math.Max(rcloneReconciledEpoch, target);
                }
            }
        }
        catch (Exception ex)
        {
            // Shutdown (the token) is the expected way in here; anything else is a bug in the loop
            // itself and must not leave the "running" flag set, which would stop every later event
            // from starting a loop.
            if (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "The rclone reconcile loop failed");
            }

            lock (rcloneSync)
            {
                FinishRcloneLoopLocked();
            }
        }
    }

    private void FinishRcloneLoopLocked()
    {
        rcloneLoopRunning = false;
        rcloneIdle?.TrySetResult();
        rcloneIdle = null;
    }

    /// <summary>
    /// Completes when every rclone status change counted so far has been acted on: provisioning done,
    /// readiness published, and every supervisor command queued (not necessarily run: a test that
    /// needs that queues a command of its own behind them). Test seam: the loop runs on whichever
    /// thread raised the event, so a test needs something to wait for.
    /// </summary>
    internal Task WhenRcloneReconciledAsync()
    {
        lock (rcloneSync)
        {
            if (!rcloneLoopRunning && (rcloneEpoch == rcloneReconciledEpoch || stopped))
            {
                return Task.CompletedTask;
            }

            rcloneIdle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return rcloneIdle.Task;
        }
    }

    /// <summary>One pass of <see cref="RunRcloneReconcileLoopAsync"/>. Waits for provisioning, never
    /// for the supervisor: its commands are queued and left to run.</summary>
    private async Task ReconcileRcloneAsync(long target, CancellationToken ct)
    {
        var rcloneService = rcloneProcessService;
        if (rcloneService is null)
        {
            return;
        }

        if (rcloneService.Status != RcloneProcessStatus.Healthy)
        {
            provisioning?.Invalidate();
            ApplyRcloneUnhealthyReadiness();
            ObserveBackgroundTask(
                EnqueueMountingAvailability(open: false, rcloneService.LastFaultMessage, ct), "closing the mounting gate");
            return;
        }

        // bs-dh6n: the one provisioning path, from the newest config. A request that arrives meanwhile (an
        // edit) restarts it. The gate below does not wait for it: every host is refused by the supervisor until its
        // own remote is confirmed, and mounted when the ledger says so, so a host rclone is slow with holds up no
        // other host's drive (bs-dh6n).
        var round = provisioning?.RequestRoundAsync(ProvisioningScope.Everything) ?? Task.CompletedTask;

        // Open the gate only if nothing has happened since this pass started. The check and the
        // enqueue are one step under rcloneSync, and OnRcloneProcessStatusChanged counts its epoch
        // in the same locked step as it queues a close, so a close is never queued behind an open that
        // was decided without it: either this sees the newer epoch and does not open, or the close was
        // queued first and the open that follows it is for a status at least as new. A close queued
        // after this check carries an epoch of its own and makes the loop run again.
        //
        // The commands are queued and NOT awaited: they sit behind the supervisor's start when it is
        // still running, and waiting here would hold every later rclone event (including the next
        // unhealthy one) behind it. The channel is FIFO, so queuing the two back to back keeps their
        // order.
        Task? opened = null, reconciled = null;
        lock (rcloneSync)
        {
            if (!stopped && rcloneEpoch == target && rcloneService.Status == RcloneProcessStatus.Healthy)
            {
                // bs-yvw.1: reopen the gate before reconciling. If WinFsp is still missing this is
                // a no-op (ComputeMountingAvailability keeps it closed on that ground instead), so
                // rclone recovering alone never mounts anything WinFsp still blocks.
                opened = EnqueueMountingAvailabilityLocked(open: true, detail: null, ct);
                reconciled = opened is null ? null : mountSupervisor!.OnRcloneRestartedAsync(ct);
            }
        }

        // bs-yvw.1 / bs-k4yc: readiness reports healthy as soon as the remotes are provisioned; the
        // gate follows when the supervisor's channel gets to it, which can be after a start that is
        // still running.
        ApplyRcloneHealthyReadiness(target);

        ObserveBackgroundTask(opened, "opening the mounting gate");
        ObserveBackgroundTask(reconciled, "reconciling the supervisor with the restarted rclone");

        // Only now, after everything above is out of the way, wait for the round to finish: the gate, the readiness
        // and the supervisor's sweeps do not depend on it (a host is mounted when its own remote is confirmed), but
        // the next iteration of this loop must not send a round of its own over one that is still out, so that
        // restarts that pile up behind a slow call cost one more round together (bs-k4yc).
        await round.WaitAsync(ct).ConfigureAwait(false);
    }

    private Task? EnqueueMountingAvailability(bool open, string? detail, CancellationToken ct)
    {
        lock (rcloneSync)
        {
            return EnqueueMountingAvailabilityLocked(open, detail, ct);
        }
    }

    /// <summary>Queues the gate push; never waits. Caller holds <see cref="rcloneSync"/>. Null when
    /// there is nothing to push to yet: before the supervisor's start is queued the initial sequence
    /// pushes the gate itself.</summary>
    private Task? EnqueueMountingAvailabilityLocked(bool open, string? detail, CancellationToken ct)
    {
        if (stopped || rcloneStartupHolds || mountSupervisor is null)
        {
            return null;
        }

        return mountSupervisor.SetMountingAvailabilityAsync(
            ComputeMountingAvailability(winFspInstalled, rcloneHealthy: open, detail), ct);
    }

    private void ObserveBackgroundTask(Task? task, string what)
    {
        if (task is null)
        {
            return;
        }

        _ = task.ContinueWith(
            t =>
            {
                if (t.IsFaulted)
                {
                    logger.LogWarning(t.Exception!.GetBaseException(), "Failed while {What} after an rclone status change", what);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>Publishes "rclone is not healthy" -- from rclone's status NOW, not from the event
    /// that prompted the call, and a no-op if it has healed since (the loop publishes that once the
    /// remotes are provisioned).</summary>
    private void ApplyRcloneUnhealthyReadiness() => UpdateReadiness(c =>
    {
        var rcloneService = rcloneProcessService;
        if (rcloneService is null || rcloneService.Status == RcloneProcessStatus.Healthy)
        {
            return c;
        }

        return c with { RcloneHealthy = false, RcloneFaultMessage = rcloneService.LastFaultMessage };
    });

    /// <summary>Publishes "rclone is healthy and its remotes are provisioned", unless something
    /// newer has happened since the pass that provisioned them began.</summary>
    private void ApplyRcloneHealthyReadiness(long target) => UpdateReadiness(c =>
    {
        long epoch;
        lock (rcloneSync)
        {
            epoch = rcloneEpoch;
        }

        if (epoch != target || rcloneProcessService?.Status != RcloneProcessStatus.Healthy)
        {
            return c;
        }

        return c with { RcloneHealthy = true, RcloneFaultMessage = null };
    });

    // ------------------------------------------------------------------------------------------
    // bs-7ck: IHostConfigStore.ConfigChanged -> the mount supervisor
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// <see cref="IHostConfigStore.ConfigChanged"/> fires synchronously, from whichever thread
    /// triggered the reload (the debounce timer for an external edit, or the caller of
    /// <c>IHostConfigWriter.SaveHostAsync</c>/<c>DeleteHostAsync</c> for a GUI edit -- see
    /// <see cref="FragmentRewriteCoordinator"/> for the identical constraint on that other subscriber).
    /// This handler must not block on the resulting work and must not touch supervisor state itself:
    /// <see cref="MountSupervisor.ApplyLatestConfigAsync"/> is the only path, and it posts to the
    /// supervisor's own serialised command channel.
    /// </summary>
    /// <remarks>
    /// <para>
    /// bs-dh6n: the command is queued HERE, synchronously, and applies the store's newest config when the
    /// supervisor gets to it, not the config this event carried. Each change used to start its own task that
    /// provisioned first and then handed its own config over, so an older change that provisioned slowly
    /// reached the supervisor last and won. Now there is nothing slow ahead of the queueing, the order of the
    /// commands is the order of the events, and every one of them reads the same newest value.
    /// </para>
    /// <para>
    /// The remotes are NOT written before the supervisor hears (bs-0tn did, and that is what let one older
    /// change overtake another). What keeps a renamed host from remounting through its old remote is the
    /// supervisor's own gate (<see cref="RemoteLedger"/>): the host is refused until the remote is known to
    /// match the definition the supervisor now holds, and mounted the moment it is.
    /// </para>
    /// </remarks>
    private void OnConfigStoreChanged(object? sender, ConfigChangedEventArgs e)
    {
        var supervisor = mountSupervisor;
        if (supervisor is null)
        {
            return;
        }

        var applied = supervisor.ApplyLatestConfigAsync(shutdownToken);
        _ = applied.ContinueWith(
            t =>
            {
                // A command that was cancelled or failed with the loop gone at shutdown is not a fault.
                if (t.IsFaulted && !shutdownToken.IsCancellationRequested)
                {
                    logger.LogError(t.Exception!.GetBaseException(), "Failed to apply a config change to the mount supervisor");
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void PublishReadiness(StartupReadiness readiness)
    {
        Current = readiness;
        health?.ObserveStartup(readiness);
        RaiseReadinessChanged(readiness);
    }

    /// <summary>Tells each subscriber on its own, so one that throws neither hides the change from the others nor
    /// unwinds whoever published it: that can be the rclone status handler, which has just marked its reconcile loop
    /// as running and must go on to start it (bs-dh6n).</summary>
    private void RaiseReadinessChanged(StartupReadiness readiness)
    {
        var handlers = ReadinessChanged;
        if (handlers is null)
        {
            return;
        }

        var args = new StartupReadinessChangedEventArgs(readiness);
        foreach (var handler in handlers.GetInvocationList().Cast<EventHandler<StartupReadinessChangedEventArgs>>())
        {
            try
            {
                handler(this, args);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "A handler of ReadinessChanged threw");
            }
        }
    }

    /// <summary>
    /// Changes the readiness snapshot as one step: the new value is computed from the value it
    /// replaces while nothing else can change it (bs-k4yc). <c>PublishReadiness(Current with ...)</c>
    /// read and wrote in two steps, which was harmless while the initial sequence was the only
    /// writer and is not now that the rclone reconcile loop writes beside it. Returning the same
    /// instance publishes nothing.
    /// </summary>
    private void UpdateReadiness(Func<StartupReadiness, StartupReadiness> update)
    {
        StartupReadiness next;
        lock (readinessGate)
        {
            next = update(current);
            if (ReferenceEquals(next, current))
            {
                return;
            }

            current = next;
        }

        health?.ObserveStartup(next);
        RaiseReadinessChanged(next);
    }
}

public sealed class StartupReadinessChangedEventArgs(StartupReadiness readiness) : EventArgs
{
    public StartupReadiness Readiness { get; } = readiness;
}
