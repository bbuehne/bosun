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
    private IRcloneRemoteProvisioner? remoteProvisioner;
    private MountSupervisor? mountSupervisor;
    private ISystemEventSource? systemEventSource;
    private SystemEventSupervisorAdapter? systemEventAdapter;
    private CancellationTokenSource? supervisorLoopCts;
    private Task? supervisorLoopTask;
    private readonly IAppHealthReporter? health;
    private StartupReadiness current = StartupReadiness.Initial;
    private bool stopped;
    private bool autostartTabsAttempted;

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

    /// <summary>Raised every time <see cref="Current"/> changes -- E9 (not built yet) is the
    /// intended subscriber, for the tray icon and status window.</summary>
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
            // been published for earlier, successful steps is left standing.
            logger.LogCritical(ex, "Unexpected failure in the startup sequence; continuing with whatever succeeded so far");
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
        if (stopped)
        {
            logger.LogDebug("StopAsync called again after already stopping; ignoring");
            return;
        }

        stopped = true;

        // bs-6to: from here "rclone is not running" and "the supervisor loop has stopped" are the
        // shutdown itself, not faults. Said first, before anything below stops either of them, so
        // the banner never flashes a Faulted state on a normal exit.
        health?.BeginShutdown();

        // Unsubscribes from ISystemEventSource's events, then from the real static
        // SystemEvents/NetworkChange classes underneath it (bs-ohk). Torn down first, before
        // anything else here: SystemEvents holds its subscriber via a STATIC event (see
        // Win32SystemEventSource's remarks), so leaving this subscribed would leak the adapter --
        // and everything it references, including this orchestrator -- for the remaining lifetime
        // of the process even though Bosun believes it has shut down.
        systemEventAdapter?.Dispose();
        systemEventSource?.Dispose();

        // Unsubscribes from IHostConfigStore.ConfigChanged -- harmless to skip (the process is
        // exiting either way) but cheap and symmetric with every other subscription torn down here.
        fragmentRewriteCoordinator?.Dispose();
        configReloadHealth?.Dispose();

        if (configStore is not null)
        {
            configStore.ConfigChanged -= OnConfigStoreChanged;
        }

        if (rcloneProcessService is not null)
        {
            rcloneProcessService.StatusChanged -= OnRcloneProcessStatusChanged;
        }

        if (mountSupervisor is not null)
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
        return ValueTask.CompletedTask;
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
                    "profiles may be missing or stale until this is fixed, but mounting is unaffected", options.ConfigPath);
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
        var provisioningFailures = new Dictionary<string, string>(StringComparer.Ordinal);
        if (rcloneHealthy)
        {
            remoteProvisioner = services.GetRequiredService<IRcloneRemoteProvisioner>();
            provisioningFailures = await ProvisionAllRemotesAsync(configStore!.Current, ct).ConfigureAwait(false);
            PublishReadiness(Current with { ProvisioningFailuresByHost = provisioningFailures });
        }

        // Steps 5 + 6: adopt-or-clear (inside IMountSupervisor.StartAsync, per its own contract --
        // "before doing anything else") then run the supervisor. The supervisor always starts,
        // whether or not rclone/WinFsp are healthy: its shallow (TCP) idle probing needs neither,
        // so hosts still show live reachability even when nothing can actually mount yet (deep
        // probes and mount/mount calls simply keep failing gracefully -- MountSupervisor already
        // treats every rc call as fallible).
        var supervisorFault = await StartMountSupervisorAsync(rcloneHealthy, Current.RcloneFaultMessage, ct).ConfigureAwait(false);

        // bs-4js: the failure is published as STATE, not only logged. AppHealthService.ObserveStartup
        // turns SupervisorFaultMessage into the Faulted issue the tray icon and status window render.
        PublishReadiness(Current with { SupervisorRunning = supervisorFault is null, SupervisorFaultMessage = supervisorFault });

        // Only now -- after the initial sequence has fully finished provisioning once and started
        // the supervisor once -- start reacting to LATER rcd health transitions (a restart after
        // this point). Subscribing any earlier risks the event firing concurrently with the
        // explicit provisioning call above, which would double-provision and could race the
        // "remotes exist before the first deep probe" guarantee this whole ordering exists for.
        if (rcloneProcessService is not null)
        {
            rcloneProcessService.StatusChanged += OnRcloneProcessStatusChanged;
        }

        // bs-7ck: subscribe the mount supervisor to LATER config reloads -- the initial host set it
        // already built inside StartAsync above covers the config as of THIS load. Gated on
        // mountSupervisor being non-null, not on the start having succeeded, for the identical reason step 7
        // below is: as long as MountSupervisor was constructed and its RunAsync loop launched (see
        // StartMountSupervisorAsync), the command channel this posts to is being pumped, even if
        // the one initial StartAsync call itself happened to fail.
        if (mountSupervisor is not null)
        {
            configStore!.ConfigChanged += OnConfigStoreChanged;
        }

        // Step 7: subscribe to system events (bs-ohk). Deliberately the LAST step of the ordered
        // sequence, and deliberately gated on mountSupervisor -- not on the start having succeeded -- being
        // non-null: as long as MountSupervisor was constructed and its RunAsync loop was launched
        // (see StartMountSupervisorAsync), the command channel the adapter posts to is being
        // pumped, even if that one initial StartAsync call itself happened to fail. Subscribing
        // any earlier would mean an event could arrive before there is anything running to act on
        // it (docs/ARCHITECTURE.md §3). Fail-soft, like every other step here (ADR-012 Decision 2):
        // a subscription failure disables suspend/resume/network-change reactions for this session
        // but never aborts startup.
        if (mountSupervisor is not null)
        {
            try
            {
                systemEventSource = services.GetRequiredService<ISystemEventSource>();
                systemEventAdapter = new SystemEventSupervisorAdapter(
                    systemEventSource,
                    mountSupervisor,
                    configStore!,
                    TimeProvider.System,
                    services.GetRequiredService<ILogger<SystemEventSupervisorAdapter>>());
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
            await rcloneProcessService.StartAsync(ct).ConfigureAwait(false);

            var healthy = rcloneProcessService.Status == RcloneProcessStatus.Healthy;
            health?.ObserveRclone(
                rcloneProcessService.Status, rcloneProcessService.FaultKind, rcloneProcessService.LastFaultMessage);
            PublishReadiness(Current with
            {
                RcloneHealthy = healthy,
                RcloneFaultMessage = healthy ? null : rcloneProcessService.LastFaultMessage,
            });
            return healthy;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Failed to start rclone rcd; mounting is disabled until this is fixed");
            health?.ObserveRclone(RcloneProcessStatus.Faulted, RcloneProcessFaultKind.LaunchFailed, ex.Message);
            PublishReadiness(Current with { RcloneHealthy = false, RcloneFaultMessage = ex.Message });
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

            // The loop MUST already be pumping the command channel before the first
            // EnqueueAndWait-based call (StartAsync included) is issued below, or that call
            // deadlocks forever waiting for work nothing is dequeuing -- see the class remarks.
            supervisorLoopCts = new CancellationTokenSource();
            health?.ObserveSupervisorLoop(started: true, isRunning: true);
            supervisorLoopTask = RunSupervisorLoopAsync(mountSupervisor, supervisorLoopCts.Token);

            // bs-yvw.1: the mounting-availability gate MUST be in effect before StartAsync below
            // runs, not after. StartAsync enables every host and, for a persistent host whose
            // initial shallow probe already succeeds, attempts its very first mount SYNCHRONOUSLY
            // inside that same call (EnableHostAsync -> OnEnteredReadyAsync -> TryBeginMountAsync).
            // MountSupervisor's own default is "available", so pushing this afterwards would let
            // that first real-world attempt slip through ungated on the exact first run this fix
            // targets (WinFsp missing, persistent host, first launch).
            await mountSupervisor.SetMountingAvailabilityAsync(
                ComputeMountingAvailability(winFspInstalled, rcloneHealthy, rcloneFaultMessage), ct).ConfigureAwait(false);

            await mountSupervisor.StartAsync(ct).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Failed to start the mount supervisor; no host will be probed or mounted this session");
            return string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;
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

    private Task PushMountingAvailabilityAsync(bool rcloneHealthy, string? rcloneFaultMessage, CancellationToken ct) =>
        mountSupervisor is null
            ? Task.CompletedTask
            : mountSupervisor.SetMountingAvailabilityAsync(
                ComputeMountingAvailability(winFspInstalled, rcloneHealthy, rcloneFaultMessage), ct);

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

    private async Task<Dictionary<string, string>> ProvisionAllRemotesAsync(BosunConfig config, CancellationToken ct)
    {
        var failures = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var host in config.Hosts.Values)
        {
            try
            {
                await remoteProvisioner!.EnsureRemoteAsync(host, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(
                    ex, "Failed to provision the rclone remote for host {HostKey}; that host cannot mount " +
                    "until this is fixed, but every other host is unaffected", host.Key);
                failures[host.Key] = ex.Message;
            }
        }

        return failures;
    }

    // ------------------------------------------------------------------------------------------
    // Recovery: RcloneProcessService.StatusChanged -> Healthy, after the initial sequence
    // ------------------------------------------------------------------------------------------

    private void OnRcloneProcessStatusChanged(object? sender, RcloneProcessStatusChangedEventArgs e)
    {
        health?.ObserveRclone(e.Status, e.FaultKind, e.Detail);

        if (e.Status != RcloneProcessStatus.Healthy)
        {
            PublishReadiness(Current with { RcloneHealthy = false, RcloneFaultMessage = e.Detail });

            // bs-yvw.1: rclone rcd going unhealthy at runtime (crash, restart in progress) is the
            // same "mounting cannot possibly succeed" condition WinFsp-missing is, generalised --
            // close the gate immediately rather than waiting for the next host to independently
            // discover it via a failing deep probe or mount/mount call.
            _ = PushMountingAvailabilityAsync(rcloneHealthy: false, e.Detail, CancellationToken.None);
            return;
        }

        _ = HandleRcloneBecameHealthyAsync(CancellationToken.None);
    }

    /// <summary>
    /// A restarted <c>rclone rcd</c> knows nothing about mounts this process believes are up
    /// (<c>mount/listmounts</c> on a fresh process returns empty -- docs/ARCHITECTURE.md §6), and
    /// it also knows nothing about any remote Bosun had previously provisioned into its OWN
    /// in-memory config, so remotes are re-provisioned here too, not just reconciled.
    /// </summary>
    private async Task HandleRcloneBecameHealthyAsync(CancellationToken ct)
    {
        try
        {
            remoteProvisioner ??= services.GetRequiredService<IRcloneRemoteProvisioner>();
            var failures = configStore is not null
                ? await ProvisionAllRemotesAsync(configStore.Current, ct).ConfigureAwait(false)
                : new Dictionary<string, string>(StringComparer.Ordinal);

            PublishReadiness(Current with
            {
                RcloneHealthy = true,
                RcloneFaultMessage = null,
                ProvisioningFailuresByHost = failures,
            });

            if (mountSupervisor is not null)
            {
                // bs-yvw.1: reopen the gate before reconciling. If WinFsp is still missing this is
                // a no-op (ComputeMountingAvailability keeps it closed on that ground instead), so
                // rclone recovering alone never mounts anything WinFsp still blocks.
                await PushMountingAvailabilityAsync(rcloneHealthy: true, rcloneFaultMessage: null, ct).ConfigureAwait(false);
                await mountSupervisor.OnRcloneRestartedAsync(ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Failed to reconcile after rclone rcd became healthy again");
        }
    }

    // ------------------------------------------------------------------------------------------
    // bs-7ck: IHostConfigStore.ConfigChanged -> IMountSupervisor.ConfigChangedAsync
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// <see cref="IHostConfigStore.ConfigChanged"/> fires synchronously, from whichever thread
    /// triggered the reload (the debounce timer for an external edit, or the caller of
    /// <c>IHostConfigWriter.SaveHostAsync</c>/<c>DeleteHostAsync</c> for a GUI edit -- see
    /// <see cref="FragmentRewriteCoordinator.OnConfigChanged"/> for the identical constraint on
    /// that other subscriber). This handler must not block on the resulting work and must not touch
    /// supervisor state itself -- <see cref="IMountSupervisor.ConfigChangedAsync"/> is the only
    /// path, and it posts to the supervisor's own serialised command channel, exactly like
    /// <see cref="OnRcloneProcessStatusChanged"/>'s identical fire-and-forget shape above.
    /// </summary>
    private void OnConfigStoreChanged(object? sender, ConfigChangedEventArgs e)
    {
        if (mountSupervisor is null)
        {
            return;
        }

        _ = HandleConfigChangedAsync(e.Config);
    }

    private async Task HandleConfigChangedAsync(BosunConfig config)
    {
        try
        {
            // RE-PROVISION BEFORE THE SUPERVISOR SEES THE CHANGE (bs-0tn). This ordering is the
            // whole point of the call, not a detail.
            //
            // An rclone remote is named `bosun-<key>` -- derived from the host KEY alone, never
            // from its hostname. EnsureRemoteAsync is what writes hostname/port/user/key into it,
            // and until config reload existed it was called only here at startup. A hostname change
            // therefore required a restart, and the restart is what silently kept the remote
            // correct.
            //
            // Config reload removes that restart. Without this call the supervisor would drain a
            // renamed host, re-probe it (correctly -- IProbe reads Hostname directly, so the probe
            // hits the NEW machine and succeeds), and then remount `bosun-<key>:` which is still
            // configured for the OLD one. The drive letter returns, every state assertion reads
            // healthy, and the user reads and writes the wrong server's files. That is worse than a
            // wedged drive: a wedge is obvious, this is silent.
            //
            // EnsureRemoteAsync is idempotent -- it reads the current remote and rewrites only on
            // difference -- so doing this on every config change costs one `config/get` per host.
            var failures = await EnsureRemotesForChangedConfigAsync(config).ConfigureAwait(false);

            // bs-qwv: publish the outcome, so a host whose remote could not be rewritten says so on
            // its row, and a host fixed by this edit stops saying it. The startup and rcd-restart
            // paths already replace the whole dictionary; this one used to only log, which left a
            // stale "could not be set up" on screen after the user had fixed it.
            if (failures is not null)
            {
                PublishReadiness(Current with { ProvisioningFailuresByHost = failures });
            }

            await mountSupervisor!.ConfigChangedAsync(config, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // No cancellation token exists on this fire-and-forget path (CancellationToken.None
            // throughout), so any OperationCanceledException here is by definition not shutdown
            // (bs-x57) and must be logged like any other failure, not escape an unobserved task.
            logger.LogError(ex, "Failed to apply a config change to the mount supervisor");
        }
    }

    /// <summary>
    /// Re-asserts every configured host's rclone remote (bs-0tn). Failures are logged per host and
    /// do not abort the reload: a remote that could not be rewritten means that ONE host may mount
    /// stale, which is bad, but abandoning the whole reload would also strand every other host's
    /// change — including a drive-letter change whose drain is the thing keeping Invariant I2.
    /// </summary>
    private async Task<Dictionary<string, string>?> EnsureRemotesForChangedConfigAsync(BosunConfig config)
    {
        if (remoteProvisioner is null)
        {
            // Provisioning never ran (rclone was unhealthy at startup), so there is nothing to
            // update; the rcd-became-healthy path will provision and publish.
            return null;
        }

        var failures = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var host in config.Hosts.Values)
        {
            try
            {
                await remoteProvisioner.EnsureRemoteAsync(host, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // CancellationToken.None above: any OperationCanceledException is a timeout, not
                // shutdown (bs-x57).
                logger.LogError(
                    ex,
                    "Could not re-provision the rclone remote for {HostKey} after a config change; it may mount " +
                    "against stale connection details until Bosun restarts",
                    host.Key);
                failures[host.Key] = ex.Message;
            }
        }

        return failures;
    }

    private void PublishReadiness(StartupReadiness readiness)
    {
        Current = readiness;
        health?.ObserveStartup(readiness);
        ReadinessChanged?.Invoke(this, new StartupReadinessChangedEventArgs(readiness));
    }
}

public sealed class StartupReadinessChangedEventArgs(StartupReadiness readiness) : EventArgs
{
    public StartupReadiness Readiness { get; } = readiness;
}
