using System.IO;
using System.Net.Http;
using Bosun.Configuration;
using Bosun.Diagnostics;
using Bosun.Health;
using Bosun.Probe;
using Bosun.Rclone;
using Bosun.Rclone.Process;
using Bosun.RemoteAccess;
using Bosun.SessionMonitor;
using Bosun.SessionMonitor.Interop;
using Bosun.Supervisor;
using Bosun.SystemEventIntegration;
using Bosun.Terminal;
using Bosun.UI;
using Bosun.UI.Tray;
using Bosun.Watchdog;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;

namespace Bosun.Hosting;

/// <summary>
/// Builds the Bosun <see cref="IHost"/>: a Generic Host running in-process inside the WPF app
/// (Invariant I3 — never a Windows Service), wired to Serilog so <c>ILogger&lt;T&gt;</c>
/// injection works throughout.
/// </summary>
/// <remarks>
/// Services from later epics (<c>IHostConfigStore</c>, <c>IRcloneClient</c>, <c>IProbe</c>,
/// <c>IMountSupervisor</c>, <c>IFragmentWriter</c>, <c>ISessionMonitor</c>,
/// <c>ISystemEventSource</c>, and the hosted-service wrappers listed in
/// docs/ARCHITECTURE.md §2) are registered here as they arrive. Nothing is stubbed in E1.
/// </remarks>
public static class BosunHostFactory
{
    /// <summary>
    /// The output template every sink shares, so log lines look the same whether they land in
    /// the rolling file or the debug sink. E5 will log every mount state transition through
    /// this pipeline with host, from-state, to-state, and trigger — see docs/OPERATIONS.md.
    /// </summary>
    private const string LogOutputTemplate =
        "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}{NewLine}{Message:lj}{NewLine}{Exception}";

    /// <param name="options">See <see cref="BosunHostOptions"/>.</param>
    /// <param name="registerStartupOrchestrator">
    /// Production (the default) registers <see cref="StartupOrchestrator"/> as the host's one
    /// <see cref="IHostedService"/>, which -- on <c>host.StartAsync()</c> -- loads config, starts
    /// the real <c>rclone rcd</c> child process, and runs the mount supervisor (ADR-012 Decision
    /// 1, bs-6f9). Tests that merely build or start/stop a host without exercising that sequence
    /// must pass <see langword="false"/>: starting it for real spawns a real process and can touch
    /// a real drive letter, which CLAUDE.md's worktree-safety rules forbid in the default test
    /// suite. This is the fix bs-127/ADR-012 prescribe for the test that used to rely on
    /// <c>IHostConfigStore</c> staying unresolved through <c>host.StartAsync()</c> — fix the test
    /// (build without the orchestrator), not the architecture.
    /// </param>
    /// <param name="shutdownGuard">
    /// The exit-deadline guard (bs-6to). <c>App</c> creates it before any host exists, because exit
    /// must be bounded even when the host failed to build, and passes the same instance here so the
    /// watchdog's restart and <c>App.OnExit</c> share one deadline. Omitted (tests), a private one is
    /// created whose forced exit is the real one -- never reached, since nothing in a test begins a
    /// shutdown.
    /// </param>
    public static IHost CreateHost(
        BosunHostOptions? options = null, bool registerStartupOrchestrator = true, ShutdownGuard? shutdownGuard = null)
    {
        options ??= BosunHostOptions.CreateDefault();

        Directory.CreateDirectory(options.LogDirectory);

        // bs-qcs: Information in production, Debug only on request (BOSUN_LOG_LEVEL), and a capped
        // file sink. At Debug with Serilog's default 1 GB x 31 files, a dead rclone filled ~200 MB a day.
        var logConfiguration = new LoggerConfiguration();
        BosunLogging.ApplyLevels(logConfiguration, BosunLogging.ResolveMinimumLevel(options.LogLevel, out var logLevelProblem));
        logConfiguration
            .Enrich.FromLogContext()
            .WriteTo.Debug(outputTemplate: LogOutputTemplate);
        BosunLogging.WriteToCappedFile(logConfiguration, options.LogDirectory, LogOutputTemplate);
        var serilogLogger = logConfiguration.CreateLogger();
        if (logLevelProblem is not null)
        {
            serilogLogger.Warning("{Problem}", logLevelProblem);
        }
#if DEBUG
        // bs-uzk: first thing in the log after the level, so a reader never mistakes an injected
        // fault for a real one. One Warning per active fault; nothing when none is.
        options.DebugFaults.LogActive(serilogLogger);
#endif

        var builder = Host.CreateApplicationBuilder();

        builder.Logging.ClearProviders();
        builder.Logging.AddSerilog(serilogLogger, dispose: true);

        // Lazily constructed: nothing here touches config/hosts.toml merely from calling
        // CreateHost() -- only from something actually resolving IHostConfigStore. That keeps
        // BUILDING a host (this method returning) safe to run from a worktree unconditionally.
        // STARTING a host is a different story as of bs-6f9/ADR-012: with the default
        // registerStartupOrchestrator: true, host.StartAsync() now deliberately resolves this
        // (via StartupOrchestrator, the one place allowed to) as its very first step. Tests that
        // start a host without exercising that must pass registerStartupOrchestrator: false --
        // see that parameter's doc above and BosunHostFactoryTests.
        // Registered as a SERVICE, not only passed by hand into the factory lambdas below.
        // Anything registered by TYPE -- AddSingleton<IProbe, HostProbe>() and friends -- is
        // constructed by the container, so every constructor parameter it has must be resolvable.
        // HostProbe takes a TimeProvider, and without this line the container cannot build it:
        // IProbe fails, MountSupervisor fails with it, and StartupOrchestrator's own catch turns
        // that into a logged line and a Bosun that runs happily while probing and mounting
        // NOTHING. That is exactly what shipped, and no test caught it, because the tests only
        // ever resolved services they named explicitly (see BosunHostFactoryTests'
        // CreateHost_ResolvesTheServicesTheApplicationActuallyUses).
        builder.Services.AddSingleton(TimeProvider.System);

        // Registered as both its concrete type and the interface (same pattern as MountSupervisor
        // below): HostConfigWriter (bs-ww9.8, ADR-019) needs the concrete HostConfigStore to
        // coordinate the self-write hazard via its internal AdoptSelfWrite -- see that class's
        // remarks for why this could not be expressed through IHostConfigStore without forcing
        // every existing fake of that interface (including ones under tests/.../Independent/) to
        // grow a new member.
        builder.Services.AddSingleton(sp => HostConfigStore.Load(
            path: options.ConfigPath,
            reader: new FileConfigReader(),
            watcher: new FileSystemConfigWatcher(options.ConfigPath),
            timeProvider: TimeProvider.System,
            logger: sp.GetService<ILoggerFactory>()?.CreateLogger<HostConfigStore>()));
        builder.Services.AddSingleton<IHostConfigStore>(sp => sp.GetRequiredService<HostConfigStore>());
        builder.Services.AddSingleton<IHostConfigWriter>(sp => new HostConfigWriter(
            options.ConfigPath,
            sp.GetRequiredService<HostConfigStore>()));

        // E8 (bs-gme/bs-8dr/bs-8je): all Windows interop stays behind ISessionMonitor. Every
        // constructor here is inert -- no process enumeration, no CIM, no P/Invoke call happens
        // until something actually calls GetActiveSessions(), which keeps `dotnet build` /
        // `dotnet test` safe to run from a worktree (CLAUDE.md worktree-safety rules).
        builder.Services.AddSingleton<ISshProcessEnumerator, CimSshProcessEnumerator>();
        builder.Services.AddSingleton<ITcpConnectionReader, Win32TcpConnectionReader>();
        builder.Services.AddSingleton<ISessionMonitor, SshSessionMonitor>();

        // E13 (bs-vqh.7): Claude Code process snapshot. Inert at construction -- the Lazy logon
        // session and Process enumeration run only when a caller asks (E13g), same worktree-safety
        // reasoning as the registrations above.
        builder.Services.AddSingleton<IProcessSnapshotSource, WindowsProcessSnapshotSource>();

        // E4 (bs-pk4/bs-k8p/bs-fhp): the shallow-probe transport has no unresolved dependencies,
        // so it is safe to register now -- constructing it does nothing (no socket touched until
        // ConnectAsync is called), matching the worktree-safety rule above.
        builder.Services.AddSingleton<ITcpProbeTransport, TcpProbeTransport>();

        // bs-ard: one random rc credential for the lifetime of this Bosun process, shared by
        // IRcloneClient (Basic auth header, set once below) and RcloneProcessService (passed to
        // every `rclone rcd` launch/restart attempt as RCLONE_RC_USER/RCLONE_RC_PASS env vars) --
        // see the class remarks on RcloneRcCredential for why ONE secret across every restart,
        // not one per restart.
        builder.Services.AddSingleton(RcloneRcCredential.CreateRandom());

        // E3 (bs-tg9/bs-5mt/bs-e26): IRcloneClient is a thin HttpClient wrapper -- constructing
        // it, and the HttpClient it wraps, does no I/O (no socket touched until a request is
        // actually sent), matching the worktree-safety rule above. The base address is bound
        // to `global.rclone_rc_port`, resolved lazily from IHostConfigStore the first time this
        // is resolved -- never a non-loopback address. The rc API requires Basic auth as of
        // bs-ard; RcloneClient's constructor sets that header from the shared RcloneRcCredential.
        builder.Services.AddSingleton<IRcloneClient>(sp =>
        {
            var global = sp.GetRequiredService<IHostConfigStore>().Current.Global;
            var httpClient = new HttpClient
            {
                BaseAddress = new Uri($"http://127.0.0.1:{global.RcloneRcPort}/"),

                // bs-x57: RcloneClient enforces its own explicit per-endpoint timeout on every
                // call (and reports it as RcloneRcTimeoutException). HttpClient's default blanket
                // 100 s timeout would be a second, unrelated clock that surfaces as a bare
                // TaskCanceledException -- the exception that silently killed the supervisor loop.
                Timeout = Timeout.InfiniteTimeSpan,
            };
            IRcloneClient client = new RcloneClient(httpClient, sp.GetRequiredService<RcloneRcCredential>());
#if DEBUG
            // bs-uzk: Debug builds only, and only when BOSUN_FAULT named it. Decorates the client the
            // supervisor, the rcd process service and the diagnostics all share; see the class remarks.
            if (options.DebugFaults.Has(Bosun.Diagnostics.FaultInjection.DebugFault.RcdUnavailableAtResume))
            {
                client = new Bosun.Diagnostics.FaultInjection.FaultInjectingRcloneClient(
                    client,
                    sp.GetRequiredService<ISystemEventSource>(),
                    TimeProvider.System,
                    options.DebugFaults.RcdUnavailableDuration,
                    sp.GetRequiredService<ILogger<Bosun.Diagnostics.FaultInjection.FaultInjectingRcloneClient>>());
            }
#endif
            return client;
        });

        builder.Services.AddSingleton<IKnownHostsFileLocator>(_ => new UserProfileKnownHostsFileLocator());
        builder.Services.AddSingleton<IRcloneRemoteProvisioner, RcloneRemoteProvisioner>();
        builder.Services.AddSingleton<IWinFspDetector, WinFspDetector>();

        // IMountProbeTransport is the seam E4 defined (as IRemoteRootLister, bs-8cm renamed and widened
        // it) and left for E3 to implement over IRcloneClient. HostProbe/IProbe is registered on top
        // of it -- the line E4 left as a comment ("Wire up builder.Services.AddSingleton<IProbe,
        // HostProbe>() once E3 provides it").
        builder.Services.AddSingleton<IMountProbeTransport, MountProbeTransport>();
        builder.Services.AddSingleton<IProbe, HostProbe>();

        // E7c (bs-k41): constructing IFragmentWriter does no I/O -- no directory is created and no
        // file is touched until something actually calls WriteAsync -- matching the worktree-safety
        // rule every other registration here follows. FragmentWriterOptions.CreateDefault() resolves
        // the verified real path (bs-3ir): %LOCALAPPDATA%\Microsoft\Windows Terminal\Fragments\Bosun\
        // bosun.json.
        builder.Services.AddSingleton<IFragmentFileSystem, RealFragmentFileSystem>();
        builder.Services.AddSingleton(FragmentWriterOptions.CreateDefault());
        builder.Services.AddSingleton<IFragmentWriter, FragmentWriter>();

        // bs-3lt: registered as a resolvable singleton, NOT constructor-injected anywhere and NOT
        // an IHostedService -- same reasoning as RcloneProcessService below. Its constructor takes
        // IHostConfigStore, which transitively means this factory lambda is only safe to run AFTER
        // StartupOrchestrator has confirmed config loaded successfully; merely registering it here
        // does no I/O and resolves nothing eagerly (DI registration is lazy), so it stays safe to
        // build a host from a worktree. StartupOrchestrator is the one and only place that ever
        // calls GetRequiredService<FragmentRewriteCoordinator>(), inside its own try/catch -- see
        // its class remarks.
        builder.Services.AddSingleton(sp => new FragmentRewriteCoordinator(
            sp.GetRequiredService<IFragmentWriter>(),
            sp.GetRequiredService<IHostConfigStore>(),
            sp.GetRequiredService<ILogger<FragmentRewriteCoordinator>>(),
            sp.GetRequiredService<TimeProvider>()));

        // RcloneProcessService owns the one long-lived `rclone rcd` child (Invariant I3/I4;
        // docs/ARCHITECTURE.md §2). Registered as a resolvable singleton -- NOT via
        // AddHostedService (see StartupOrchestrator's class remarks on why: ADR-012 wants ONE
        // hosted service owning ordering, not several independent registrations racing each
        // other). StartupOrchestrator resolves this singleton and calls its
        // StartAsync/StopAsync directly, in the sequence ADR-012 Decision 1 specifies. Resolving
        // it still ultimately reads global.rclone_rc_port/rclone_config_path from
        // IHostConfigStore, same as before -- what changed (bs-127) is WHO is allowed to trigger
        // that resolution and when: only StartupOrchestrator, and only after it has confirmed
        // config loaded successfully. %APPDATA%-style tokens in global.rclone_config_path are
        // expanded by GlobalConfig.ResolveRcloneConfigPath (bs-3ip) -- the config layer's single
        // expansion point -- at the point of use in this factory lambda, not at bind time, so the
        // value HostConfigTomlWriter round-trips stays what the user wrote.
        // ADR-020 §1 (bs-772): one Job Object for the whole Bosun process, registered as an
        // INSTANCE so the container never disposes it -- closing the handle is what kills rcd, and
        // that must only ever happen when Bosun exits.
        builder.Services.AddSingleton<IProcessJob>(new Bosun.Rclone.Process.Interop.Win32ProcessJob());
        builder.Services.AddSingleton<IRcloneProcessLauncher, Win32RcloneProcessLauncher>();

        // bs-64k: PATH first, then the usual rclone install locations, so an rclone installed
        // after Bosun (or the Explorer that launched it) started is still found. Construction
        // does no I/O; the lookups happen per start attempt.
        builder.Services.AddSingleton<IExecutableSearchEnvironment, SystemExecutableSearchEnvironment>();
        builder.Services.AddSingleton<IRcloneExecutableResolver, RcloneExecutableResolver>();
        builder.Services.AddSingleton(sp =>
        {
            var global = sp.GetRequiredService<IHostConfigStore>().Current.Global;
            var rcloneProcessOptions = new RcloneProcessServiceOptions
            {
                RcloneRcPort = global.RcloneRcPort,
                RcloneConfigPath = global.ResolveRcloneConfigPath(),
            };

            return new RcloneProcessService(
                sp.GetRequiredService<IRcloneProcessLauncher>(),
                sp.GetRequiredService<IRcloneClient>(),
                rcloneProcessOptions,
                TimeProvider.System,
                sp.GetRequiredService<ILogger<RcloneProcessService>>(),
                sp.GetRequiredService<RcloneRcCredential>(),
                RcPortGuardFactory.CreateForCurrentUser(
                    rcloneProcessOptions, TimeProvider.System, sp.GetRequiredService<ILoggerFactory>()),
                sp.GetRequiredService<IRcloneExecutableResolver>(),

                // bs-u68d: the liveness check pauses over a sleep. This service must subscribe BEFORE
                // SystemEventSupervisorAdapter does (it does: StartAsync, versus the end of the startup
                // sequence), so that on a suspend it has stopped checking before the supervisor's drain starts.
                sp.GetRequiredService<ISystemEventSource>());
        });

        // MountSupervisor (bs-psq; docs/ARCHITECTURE.md §4) -- registered as both its concrete
        // type (StartupOrchestrator needs RunAsync, which is deliberately not on IMountSupervisor
        // -- see its class remarks) and the interface (for future consumers, e.g. the tray UI,
        // that only need commands/snapshots and should not see RunAsync at all).
        builder.Services.AddSingleton(sp =>
        {
#if DEBUG
            // bs-uzk (T12): fails where StartupOrchestrator resolves the supervisor, AND where the UI's
            // dependency resolver does, so the real bs-4js path runs: red tray, the failure banner, an
            // empty host list, and a diagnostics bundle whose hosts section reads "unavailable".
            if (options.DebugFaults.Has(Bosun.Diagnostics.FaultInjection.DebugFault.SupervisorStart))
            {
                throw Bosun.Diagnostics.FaultInjection.DebugFaultSettings.CreateSupervisorStartException();
            }
#endif
            return new MountSupervisor(
                sp.GetRequiredService<IHostConfigStore>(),
                sp.GetRequiredService<IRcloneClient>(),
                sp.GetRequiredService<IProbe>(),
                new DriveInfoDriveTypeReader(),
                TimeProvider.System,
                sp.GetRequiredService<ILogger<MountSupervisor>>(),

                // bs-7nc: a drain rcd cannot finish gets one automatic rclone restart. Resolved on use, not
                // here: RcloneProcessService is created on first resolve, and resolving it while this
                // singleton is being built would start it early.
                () => sp.GetService<RcloneProcessService>(),
                sp.GetRequiredService<IAppHealthReporter>());
        });
        builder.Services.AddSingleton<IMountSupervisor>(sp => sp.GetRequiredService<MountSupervisor>());

        // E6 (bs-0wz/bs-ohk): constructing a Win32SystemEventSource does no I/O and subscribes to
        // nothing -- Start() is the only method that touches the real static
        // SystemEvents/NetworkChange classes, and only StartupOrchestrator calls it, after the
        // mount supervisor is already running (ADR-012, this class's registration order note
        // above). Safe to build a host from a worktree unconditionally, matching every other
        // registration in this factory.
        builder.Services.AddSingleton<ISystemEventSource>(sp => new Win32SystemEventSource(
            TimeProvider.System, sp.GetRequiredService<ILogger<Win32SystemEventSource>>()));

        // bs-yyg / ADR-020 Decision 4: the one application-health model. One instance behind both
        // faces -- StartupOrchestrator (and later the watchdog) push into IAppHealthReporter, the
        // window and tray read IAppHealth -- so they cannot disagree. Constructing it only creates a
        // timer for the startup grace period; no I/O.
        builder.Services.AddSingleton(sp => new AppHealthService(
            TimeProvider.System, logger: sp.GetRequiredService<ILogger<AppHealthService>>()));
        builder.Services.AddSingleton<IAppHealth>(sp => sp.GetRequiredService<AppHealthService>());
        builder.Services.AddSingleton<IAppHealthReporter>(sp => sp.GetRequiredService<AppHealthService>());

        // bs-ds3 / ADR-020 Decision 6: "Copy diagnostics". Every constructor here is inert (no
        // process enumeration, CIM query, Event Log read, or file touched until a bundle is
        // actually built), so building a host stays safe from a worktree. The bundle is read-only:
        // its one rc call is core/version, and it never mounts or unmounts anything.
        builder.Services.AddSingleton<IPortOwnerResolver>(sp =>
            new TcpPortOwnerResolver(sp.GetRequiredService<ITcpConnectionReader>()));
        builder.Services.AddSingleton<IProcessInspector, CimProcessInspector>();
        builder.Services.AddSingleton<IProcessLister, SystemProcessLister>();
        builder.Services.AddSingleton<IDriveLister, SystemDriveLister>();
        builder.Services.AddSingleton<IWindowsEventSource, ApplicationEventLogSource>();
        builder.Services.AddSingleton<IEnvironmentInfoSource, AssemblyEnvironmentInfoSource>();
        builder.Services.AddSingleton<IExplorerRevealer, ExplorerRevealer>();
        // bs-6bc: failures are shown through the dispatched, window-owned prompt, never an unowned
        // MessageBox from the tray click. App.InitializeUserInterface attaches the prompt.
        builder.Services.AddSingleton<DispatchedDiagnosticsPresenter>();
        builder.Services.AddSingleton<IDiagnosticsPresenter>(sp => sp.GetRequiredService<DispatchedDiagnosticsPresenter>());
        builder.Services.AddDiagnosticsBundle(
            options.LogDirectory, options.ConfigPath, BootstrapDiagnosticSink.DefaultFallbackFilePath);

        // bs-e28: the seam StartupOrchestrator uses to open the autostart Terminal tabs. Constructing
        // it starts nothing; it is only called when options.OpenAutostartTerminalTabs is set, which
        // App does for the Run-key launch alone. Tests that build a host leave the flag false.
        builder.Services.AddSingleton<ITerminalTabLauncher>(sp =>
            new Win32ExternalLauncher(sp.GetRequiredService<ILogger<Win32ExternalLauncher>>()));

        // ADR-012 Decision 1/bs-6f9: the one hosted service that owns the ordered startup
        // sequence. Gated by registerStartupOrchestrator so tests can build/start a host without
        // it -- see the parameter doc above.
        IHost? builtHost = null;
        if (registerStartupOrchestrator)
        {
            builder.Services.AddSingleton<IFirstRunConfigBootstrapper, FirstRunConfigBootstrapper>();
            builder.Services.AddSingleton(sp => new StartupOrchestrator(
                sp,
                options,
                sp.GetRequiredService<IFirstRunConfigBootstrapper>(),
                sp.GetRequiredService<IWinFspDetector>(),
                sp.GetRequiredService<ILogger<StartupOrchestrator>>()));
            builder.Services.AddHostedService(sp => sp.GetRequiredService<StartupOrchestrator>());

            // bs-4xw.21 / ADR-024: the remote MCP listener, only when [remote_sessions] enabled = true.
            // After the orchestrator so the config is already loaded (or known not to be) when it starts,
            // and so it stops before the orchestrator tears down. Constructing it opens nothing: the
            // server is built, and 127.0.0.1 bound, only from StartAsync with the feature on. Its
            // failures are health issues and never abort the host. Inside this block because it reads
            // the orchestrator's config outcome; tests that build a host without the orchestrator get
            // no listener.
            builder.Services.AddSingleton<IRemoteMcpServerFactory>(sp => new RemoteMcpServerFactory(
                sp.GetRequiredService<ILoggerFactory>(), sp.GetRequiredService<TimeProvider>()));
            builder.Services.AddHostedService(sp => new RemoteMcpListener(
                () => sp.GetRequiredService<StartupOrchestrator>().Current.ConfigState == ConfigReadinessState.Invalid
                    ? null
                    : sp.GetRequiredService<IHostConfigStore>(),
                sp.GetRequiredService<IRemoteMcpServerFactory>(),
                sp.GetRequiredService<IAppHealthReporter>(),
                sp.GetRequiredService<ILogger<RemoteMcpListener>>(),
                sp.GetRequiredService<TimeProvider>()));

            // bs-6to / ADR-020 Decision 3 + 7: the supervisor watchdog, the process restart it
            // asks for, and the bounded-shutdown guard. Registered AFTER the orchestrator on
            // purpose: hosted services stop in reverse order, so the watchdog is stopped before the
            // orchestrator tears the supervisor down and cannot mistake the teardown for a stall.
            var guard = shutdownGuard ?? new ShutdownGuard(
                TimeProvider.System,
                new EnvironmentProcessExiter(),
                () => builtHost?.Services.GetService<ILogger<ShutdownGuard>>());
            builder.Services.AddSingleton(guard);
            builder.Services.AddSingleton<IShutdownState>(guard);
            builder.Services.AddSingleton<ISupervisorLiveness>(sp => new ServiceProviderSupervisorLiveness(sp));
            builder.Services.AddSingleton<IApplicationShutdown, WpfApplicationShutdown>();
            builder.Services.AddSingleton<IBosunProcessLauncher, SystemBosunProcessLauncher>();
            builder.Services.AddSingleton<IAppRestarter>(sp => new ProcessAppRestarter(
                RestartContext.ForCurrentProcess(),
                sp.GetRequiredService<IBosunProcessLauncher>(),
                sp.GetRequiredService<IApplicationShutdown>(),
                sp.GetRequiredService<ShutdownGuard>(),
                sp.GetRequiredService<ILogger<ProcessAppRestarter>>()));

            // Beside hosts.toml, so OPERATIONS.md can keep saying "config and logs are under
            // %LOCALAPPDATA%\Bosun". Derived from the injected config path, not hardcoded, so a
            // test that points ConfigPath at a temp directory cannot write the real one.
            var restartHistoryPath = Path.Combine(
                Path.GetDirectoryName(Path.GetFullPath(options.ConfigPath)) ?? ".",
                JsonRestartHistoryStore.DefaultFileName);
            builder.Services.AddSingleton<IRestartHistoryStore>(sp => new JsonRestartHistoryStore(
                restartHistoryPath, sp.GetRequiredService<ILogger<JsonRestartHistoryStore>>()));
            builder.Services.AddHostedService(sp => new SupervisorWatchdog(
                sp.GetRequiredService<ISupervisorLiveness>(),
                sp.GetRequiredService<IAppHealthReporter>(),
                sp.GetRequiredService<IAppRestarter>(),
                sp.GetRequiredService<IRestartHistoryStore>(),
                TimeProvider.System,
                sp.GetRequiredService<ILogger<SupervisorWatchdog>>(),
                sp.GetRequiredService<IShutdownState>()));

            // bs-aoz: after a watchdog restart, say so. Reads which restart flag (if any) this
            // process was launched with, and the reason the old instance left in the restart history.
            // Also the IRestartNotice the banner's Dismiss button calls.
            builder.Services.AddSingleton(RestartLaunchInfo.ForCurrentProcess());
            builder.Services.AddSingleton(sp => new WatchdogRestartNotice(
                sp.GetRequiredService<RestartLaunchInfo>(),
                sp.GetRequiredService<IRestartHistoryStore>(),
                sp.GetRequiredService<IAppHealthReporter>(),
                TimeProvider.System,
                sp.GetRequiredService<ILogger<WatchdogRestartNotice>>()));
            builder.Services.AddSingleton<IRestartNotice>(sp => sp.GetRequiredService<WatchdogRestartNotice>());
            builder.Services.AddHostedService(sp => sp.GetRequiredService<WatchdogRestartNotice>());
        }

        builtHost = builder.Build();
        return builtHost;
    }
}
