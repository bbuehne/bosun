using System.IO;
using System.Windows;
using System.Windows.Threading;
using Bosun.Configuration;
using Bosun.Diagnostics;
using Bosun.Health;
using Bosun.Hosting;
using Bosun.Import;
using Bosun.Rclone.Process;
using Bosun.Repair;
using Bosun.Status;
using Bosun.Supervisor;
using Bosun.UI;
using Bosun.UI.Autostart;
using Bosun.UI.HostEditor;
using Bosun.UI.Tray;
using Bosun.Watchdog;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Bosun;

/// <summary>
/// Interaction logic for App.xaml. Owns the <see cref="IHost"/> lifetime: built and started in
/// <see cref="OnStartup"/>, stopped with a bounded timeout in <see cref="OnExit"/>. Also the
/// composition root for the UI layer (bs-ww9.3 / bs-ww9.5, ADR-018) -- see
/// <see cref="InitializeUserInterface"/> -- constructed once the host has started successfully,
/// never declared via <c>StartupUri</c>; see App.xaml.
/// </summary>
public partial class App : Application
{
    private static readonly TimeSpan HostStopTimeout = TimeSpan.FromSeconds(5);

    // bs-2wa / ADR-018 Decision 6: shared with both SingleInstance and _bootstrap (constructed
    // below, in the App() constructor) -- BootstrapOrchestrator.TryCreateHost() asserts IsOwned on
    // THIS SAME instance before it will build a host, which is what makes the ordering in
    // OnStartup structurally enforced rather than comment-enforced: reordering the two calls
    // there would make TryCreateHost() throw instead of silently touching the log directory /
    // rclone / fragment before a second launch discovers it should exit. See
    // BootstrapOrchestrator's class remarks. (A field initializer can't reference another
    // instance field -- CS0236 -- so this wiring lives in an explicit constructor instead of the
    // field-initializer style the rest of this class otherwise uses.)
    private readonly MutexSingleInstanceGuard _singleInstanceGuard;

    // bs-2wa / ADR-018 Decision 6: TryBecomePrimary() must be called as the very first side effect
    // of OnStartup, before _bootstrap.TryCreateHost() below -- BosunHostFactory.CreateHost's first
    // line is Directory.CreateDirectory(options.LogDirectory), so this MUST run first or a second
    // launch would have already touched the log directory by the time it discovers it should
    // exit. Exposed so InitializeUserInterface can subscribe to ActivationRequested without
    // SingleInstanceOrchestrator itself needing to know anything about windows.
    internal readonly SingleInstanceOrchestrator SingleInstance;

    // Owns the window between process start and the point ILogger<App> becomes resolvable --
    // see BootstrapOrchestrator's doc comment (bs-ipq / ADR-012 Decision 2). Constructed with the
    // real, production seams; tests exercise BootstrapOrchestrator directly with fakes instead of
    // constructing an App.
    private readonly BootstrapOrchestrator _bootstrap;

    // bs-6to / ADR-020 Decision 7: bounds how long exit may take. Created here, not by the host,
    // because exit must be bounded even when no host exists (it failed to build, or never started),
    // and shared with the host so the watchdog's restart and OnExit use one deadline.
    private readonly ShutdownGuard _shutdownGuard;

    // bs-e28: how this process was started, read from the command line at the top of OnStartup. The
    // host is built lazily (BootstrapOrchestrator.TryCreateHost) after that, so the factory lambda
    // above sees the real value; the default (Manual) is the safe one -- it opens no Terminal tabs.
    private LaunchContext _launchContext = LaunchContext.Manual;

    // bs-ww9.1.3: the options the host is built from, kept so the window can show the path to the
    // hosts.toml this process actually reads (the lambda below adds only the launch-dependent flag).
    private readonly BosunHostOptions _hostOptions = CreateHostOptions();

    private static BosunHostOptions CreateHostOptions()
    {
        var options = BosunHostOptions.CreateDefault();
#if DEBUG
        // bs-uzk: the one place BOSUN_FAULT is read, and it exists only in a Debug build.
        options = options with { DebugFaults = Diagnostics.FaultInjection.DebugFaultSettings.FromEnvironment() };
#endif
        return options;
    }

#if DEBUG
    // bs-uzk (T13): held so the timer is not collectable before it fires.
    private Diagnostics.FaultInjection.UiExceptionFault? _uiExceptionFault;
#endif

    private IHost? _host;
    private ILogger<App>? _logger;

    // bs-v7f3: the tray icon shown while the host is still starting, replaced by _trayIconController once the
    // services it reads exist. Null before it is built, after the swap, and if it could not be built.
    private StartupTrayIcon? _startupTrayIcon;

    // bs-v7f3: set when exit begins. The host's start can still be running then (Exit works during startup);
    // its continuation must not report that as a failure or build a UI into a process that is leaving.
    private volatile bool _exitBegan;

    // Polls the supervisor for the window and tray (bs-ww9.6). Held so OnExit can stop its
    // timer; null when the UI never got as far as being constructed.
    private StatusReadModel? _statusReadModel;

    // bs-ww9.3 / bs-ww9.5 / ADR-018: constructed in InitializeUserInterface, once the host has
    // started successfully. Null if the host failed to start (nothing to show), or if UI
    // construction itself failed -- see InitializeUserInterface's own try/catch. Bosun keeps
    // running headless (mounting and probing unaffected) in either case; a UI failure must never
    // take the supervisor down with it.
    private MainWindow? _mainWindow;
    private MainWindowController? _mainWindowController;
    private TrayIconController? _trayIconController;

    public App()
    {
        _singleInstanceGuard = new MutexSingleInstanceGuard();
        SingleInstance = new SingleInstanceOrchestrator(_singleInstanceGuard, new EventWaitHandleActivationChannel());
        _shutdownGuard = new ShutdownGuard(
            TimeProvider.System,
            new EnvironmentProcessExiter(),
            () => _logger,
            message => _bootstrap?.RecordPreLoggerFailure(message, null));
        _bootstrap = new BootstrapOrchestrator(
            () => BosunHostFactory.CreateHost(
                _hostOptions with { OpenAutostartTerminalTabs = _launchContext.OpensAutostartTerminalTabs() },
                shutdownGuard: _shutdownGuard),
            new MessageBoxCatastrophicStartupNotifier(),
            new BootstrapDiagnosticSink(),
            _singleInstanceGuard);
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _launchContext = LaunchContextDetector.Detect(e.Args);

        // bs-v7f3: the handlers go on before anything that can fail, the single-instance lock included. They
        // need only _bootstrap, and a failure of the lock used to be an exception out of OnStartup that nothing
        // recorded.
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        // bs-6to / ADR-020 Consequences: a Bosun that the watchdog launched to replace a stalled one
        // starts while the old one still holds the single-instance mutex, so it waits -- boundedly --
        // for the old process to be gone BEFORE trying to take it. Nothing else has happened yet (no
        // host, no log directory), which is what lets this sit ahead of TryBecomePrimary. If the old
        // process outlives the wait nothing is killed: TryBecomePrimary decides as the mutex allows
        // (a held mutex means this launch just activates the running instance and exits), and the
        // overrun is recorded.
        // Either restart flag (the watchdog's, or the user's own "Restart Bosun", bs-aoz) names a
        // process to wait for.
        if (RestartHandoffArguments.TryGetHandoff(e.Args, out var restartKind, out var oldProcessId))
        {
            try
            {
                var handoff = await new OldInstanceWaiter(new SystemProcessExitProbe(), TimeProvider.System)
                    .WaitForExitAsync(oldProcessId, OldInstanceWaiter.DefaultTimeout);
                if (handoff == HandoffWaitResult.TimedOut)
                {
                    _bootstrap.RecordPreLoggerFailure(
                        $"Bosun was restarted ({(restartKind == RestartKind.Manual ? "at the user's request" : "by its watchdog")}), " +
                        $"but the previous instance (pid {oldProcessId}) was still " +
                        $"running after {OldInstanceWaiter.DefaultTimeout.TotalSeconds:0} s. Nothing was killed; this " +
                        "instance is proceeding as the single-instance lock allows, which usually means it exits.",
                        null);
                }
            }
            catch (Exception ex)
            {
                _bootstrap.RecordPreLoggerFailure("The restart handoff wait failed; proceeding without it.", ex);
            }
        }

        // Must be the first thing this method does with side effects (see the field's doc
        // comment). A second launch has, by the time TryBecomePrimary returns false, already
        // signalled the running instance to activate its window (SingleInstanceOrchestrator's own
        // contract) -- so this launch's job is simply to exit as if it had succeeded: no error
        // dialog, no scary log line, no host built, nothing else touched. The user double-clicked
        // Bosun because they wanted to see it; the running instance coming to the foreground *is*
        // that outcome (ADR-018 "Why one instance becomes load-bearing now").
        switch (_bootstrap.TryBecomePrimary(SingleInstance))
        {
            case PrimaryInstanceOutcome.AlreadyRunning:
                SingleInstance.Dispose();
                ApplicationExit.Current.Shutdown(0);
                return;

            case PrimaryInstanceOutcome.Failed:
                // Recorded and shown by the bootstrap orchestrator (bs-v7f3); nothing is running to stop.
                ApplicationExit.Current.Shutdown(-1);
                return;
        }

        // TryCreateHost covers CreateHost() throwing (bs-ipq): it durably records the failure and
        // blocks on the catastrophic notifier before returning null, so this is the one place in
        // the whole startup contract where a null host means "already reported, just exit".
        _host = _bootstrap.TryCreateHost();
        if (_host is null)
        {
            ApplicationExit.Current.Shutdown(-1);
            return;
        }

        _logger = _host.Services.GetRequiredService<ILogger<App>>();

        // bs-v7f3 / ADR-012 Decision 3: the tray icon is the always-on surface, so it exists before the slow
        // part of startup (rclone's health check, provisioning, one probe after another), with a "starting"
        // tooltip and a working Exit. Nothing here may stop startup.
        try
        {
            _startupTrayIcon = new StartupTrayIcon(() => ApplicationExit.Current.Shutdown(), _logger);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The startup tray icon could not be built; Bosun starts without a tray icon until its own is ready");
        }

        try
        {
            await _host.StartAsync();
            _logger.LogInformation("Bosun host started.");
        }
        catch (Exception ex)
        {
            if (_exitBegan)
            {
                // Exit was chosen while the host was still starting, and the exit path stopped it under this call.
                _logger.LogInformation(ex, "The host's start ended because Bosun is exiting.");
                return;
            }

            _logger.LogCritical(ex, "Bosun host failed to start; shutting down.");
            ApplicationExit.Current.Shutdown(-1);
            return;
        }

        if (_exitBegan)
        {
            return;
        }

        try
        {
            InitializeUserInterface(e.Args);
        }
        catch (Exception ex)
        {
            // The real tray icon was never built (it is the last thing that can fail before the swap): leave the
            // startup icon in place and say what happened, so the user is not left with "starting..." forever.
            _startupTrayIcon?.Show(TrayStatus.WindowUnavailable);

            // ADR-012's fail-soft principle, applied to the UI layer itself: a failure to
            // construct the tray icon or main window must never take the supervisor down with it
            // -- mounting and probing continue headless. There is no catastrophic-failure channel
            // for this (the logger, and therefore normal logging, is already available by this
            // point), so a logged error is the whole response.
            _logger.LogError(ex, "Failed to initialize the tray icon and main window; Bosun continues running headless this session");
        }
    }

    /// <summary>
    /// Constructs the UI layer this epic adds (bs-ww9.3 / bs-ww9.5, ADR-018) and wires it to the
    /// already-running host. Deliberately NOT part of <see cref="Hosting.BosunHostFactory"/> --
    /// see <see cref="IStatusReadModel"/>'s remarks on why UI composition stays out of that file.
    /// </summary>
    /// <remarks>
    /// The read-model (<see cref="StatusReadModel"/>, bs-ww9.6) is started here and stopped in
    /// <see cref="OnExit"/>. It polls rather than subscribing, because the supervisor exposes no
    /// change event -- see its own remarks. Both the window and the tray read from the SAME
    /// instance, which is what guarantees the tray icon and the window can never disagree about
    /// aggregate health (ADR-012 Decision 3).
    /// </remarks>
    private void InitializeUserInterface(string[] args)
    {
        var services = _host!.Services;

        // bs-4js: nothing that can fail to build may stop the tray icon and window from existing.
        // The faults that most need reporting (the supervisor could not be built or started, the
        // config is invalid) are the same ones that make the container throw here, so this used to
        // leave a Bosun with no UI exactly when it had something to say. A service that cannot be
        // resolved is replaced by an inert stand-in; the cause reaches the user through IAppHealth,
        // which the orchestrator fills from the same fault.
        var dependencies = UserInterfaceDependencyResolver.Resolve(services, _logger!);
        var supervisor = dependencies.Supervisor;
        var configStore = dependencies.ConfigStore;

        var readModel = new StatusReadModel(
            supervisor,
            configStore,
            dependencies.TimeProvider,
            services.GetRequiredService<ILogger<StatusReadModel>>(),
            dependencies.ProvisioningFailures);
        readModel.Start();
        _statusReadModel = readModel;
        IStatusReadModel statusReadModel = readModel;
        var launcher = new Win32ExternalLauncher(services.GetRequiredService<ILogger<Win32ExternalLauncher>>());

        // bs-yyg: the one health model the orchestrator pushes into; the window banner and the tray
        // both read it, so they cannot disagree.
        var appHealth = dependencies.AppHealth;

        // bs-aoz: the repair actions. rclone is resolved on demand, not here: RcloneProcessService
        // reads the config when it is first resolved, and if the config never loaded that throws. A
        // Restart rclone click then reports "nothing to restart" instead of this method failing.
        var dialogPrompt = new DispatchedRepairPrompt(
            new WpfUiDispatcher(Dispatcher),
            new MainWindowRepairDialogOwner(() => _mainWindow, () => _mainWindowController),
            new WpfRepairDialogPresenter(),
            services.GetRequiredService<ILogger<DispatchedRepairPrompt>>());

        // bs-6bc: "Copy diagnostics" tells the user a bundle failed through this same prompt (queued, and
        // owned by the main window) instead of an unowned MessageBox shown from the tray click. The
        // command is built by the container before this exists, so its presenter is handed the prompt here.
        services.GetService<DispatchedDiagnosticsPresenter>()?.Attach(dialogPrompt);

        var repairCommands = new RepairCommands(
            supervisor,
            () =>
            {
                try
                {
                    return services.GetService<RcloneProcessService>();
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "rclone's process service could not be resolved for Restart rclone");
                    return null;
                }
            },
            () => services.GetService<IAppRestarter>(),
            // bs-3hx: shown later from the dispatcher and owned by the main window, never inline from the
            // menu's Click. The window and its controller do not exist yet, hence the functions.
            dialogPrompt,
            dependencies.TimeProvider,
            appHealth,
            services.GetRequiredService<ILogger<RepairCommands>>());

        var actionDispatcher = new HostActionDispatcher(
            supervisor,
            launcher,
            services.GetRequiredService<ILogger<HostActionDispatcher>>(),
            dependencies.Diagnostics,
            repairCommands,
            dependencies.RestartNotice,
            // bs-ngo: a refused Mount click says why, through the same queued, window-owned dialog.
            dialogPrompt);

        _mainWindow = new MainWindow { Logger = services.GetRequiredService<ILogger<MainWindow>>() };
        _mainWindow.Configure(statusReadModel, actionDispatcher, appHealth);
        _mainWindow.ConfigureEmptyState(
            Path.GetFullPath(_hostOptions.ConfigPath),
            dependencies.ConfigStoreIsStandIn ? null : configStore);

        // bs-ww9.8 / ADR-019: host create/edit/delete. IHostConfigWriter is registered by the
        // config-writer delivery (bs-ww9.8's other half); resolved here, not constructed, so this
        // class never owns (or reinvents) that seam.
        // The supervisor is passed so DeleteAsync can unmount a host before its definition is
        // removed (Invariant I2). Without it, deleting a mounted host leaves a live drive letter
        // with nothing in hosts.toml describing it -- which is what shipped when the writer and the
        // form each assumed the other did the drain.
        //
        // bs-4js: skipped, not faked, when there is no writer (the config did not load): MainWindow
        // already treats an unconfigured host editor as "no editor", so the buttons that open it do
        // nothing instead of opening a form that cannot save.
        if (dependencies.ConfigWriter is { } hostConfigWriter)
        {
            var hostEditorController = new HostEditorController(
                hostConfigWriter,
                configStore,
                supervisor,
                services.GetRequiredService<ILogger<HostEditorController>>());

            // bs-coy8.3: the Import window. The importers read the user's own files and registry keys and run
            // only when the user picks a source; ssh runs only for the one name they pick. The real readers are
            // built here and nowhere a test can reach (no default-suite test constructs them).
            var importFiles = new ImportFiles();
            var importController = new ImportHostsController(
                new ImportServices
                {
                    OpenSsh = new OpenSshConfigImporter(
                        importFiles,
                        new ProcessSshConfigDumper(),
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
                    FileZilla = new FileZillaSiteImporter(importFiles),
                    Putty = new PuttyRegistryImporter(new CurrentUserRegistryKeyReader()),
                    WinScp = new WinScpImporter(new CurrentUserRegistryKeyReader(), importFiles),
                    Rclone = new RcloneConfigImporter(importFiles),
                    Bitvise = new BitviseProfileParser(),
                    Ppk = new PpkImporter(),
                },
                ImportEnvironment.FromSystem(() => configStore.Current.Global.ResolveRcloneConfigPath()),
                () => configStore.Current,
                services.GetRequiredService<ILogger<ImportHostsController>>());
            _mainWindow.ConfigureHostEditor(
                hostEditorController,
                configStore,
                new Win32IdentityFilePicker(),
                new Win32DriveLetterInspector(),
                importController,
                new Win32ImportFilePicker(),
                new Win32KeyDestinationPicker());
        }
        else
        {
            _logger?.LogWarning("The host editor is unavailable this session: the host config writer could not be built");
        }

        // ADR-018 rule 3: closing the window hides it to tray, never exits. The only way to exit
        // is the tray's "Exit" item (TrayIconController) or a future explicit Exit command, both
        // of which call Application.Shutdown(). Closing IS raised on that path too (bs-8wu8):
        // Shutdown closes every window, and WPF ignores a cancelled Closing while it does. So this
        // handler also runs on exit, when it saves the window's placement while the window still has
        // geometry; by the time OnExit runs the window is closed and cannot report it.
        _mainWindow.Closing += (_, closingArgs) =>
        {
            closingArgs.Cancel = true;
            _mainWindowController?.HideToTray();
        };

        var placementStore = new JsonWindowPlacementStore(
            JsonWindowPlacementStore.GetDefaultFilePath(),
            services.GetRequiredService<ILogger<JsonWindowPlacementStore>>());

        _mainWindowController = new MainWindowController(
            _mainWindow,
            placementStore,
            new WpfVirtualScreenProvider(),
            services.GetRequiredService<ILogger<MainWindowController>>());

        var autostart = new AutostartRegistration(
            new RegistryAutostartStore(),
            logger: services.GetRequiredService<ILogger<AutostartRegistration>>());

        _trayIconController = new TrayIconController(
            statusReadModel,
            appHealth,
            supervisor,
            actionDispatcher,
            _mainWindowController,
            autostart,
            services.GetRequiredService<ILogger<TrayIconController>>());

        // bs-v7f3: the real icon is up; the one that stood in for it goes. Only after it, so there is never a
        // moment with none.
        _startupTrayIcon?.Dispose();
        _startupTrayIcon = null;

        // bs-2wa / ADR-018 Decision 6: a second launch is a user asking to see Bosun. Raised on
        // EventWaitHandleActivationChannel's dedicated listener thread, never the UI thread -- see
        // its class remarks -- so this must marshal back onto the dispatcher before touching any
        // WPF object.
        SingleInstance.ActivationRequested += (_, _) =>
            Dispatcher.BeginInvoke(() => _mainWindowController?.ShowAndActivate());

        // bs-ww9.1.3 / ADR-012: no hosts.toml means the window is shown whatever the launch context.
        // The config step runs first in the startup sequence and the host is already started, so the
        // state is normally final here; the subscription covers the case where it is not (readiness
        // starts as Invalid and is replaced as the sequence publishes). Subscribed BEFORE reading
        // Current, so a change in between is not lost: the event is raised on the orchestrator's
        // thread, and BeginInvoke runs after this method returns, i.e. after Initialize.
        var startup = dependencies.Startup;
        if (startup is not null)
        {
            startup.ReadinessChanged += (_, readinessArgs) =>
            {
                var configState = readinessArgs.Readiness.ConfigState;
                Dispatcher.BeginInvoke(() => _mainWindowController?.OnConfigStateObserved(configState));
            };
        }

        // No orchestrator means no first-run signal: Invalid is "not first run" for the window.
        _mainWindowController.Initialize(
            _launchContext, startup?.Current.ConfigState ?? ConfigReadinessState.Invalid);

#if DEBUG
        // bs-uzk (T13): last, so the UI is fully up before the exception is armed.
        if (_hostOptions.DebugFaults.Has(Diagnostics.FaultInjection.DebugFault.UiException))
        {
            _uiExceptionFault = new Diagnostics.FaultInjection.UiExceptionFault(Dispatcher, _logger!);
            _uiExceptionFault.Arm();
        }
#endif
    }

    // Windows ending the session (logoff, shutdown): WPF calls Application.Shutdown itself right after this,
    // unless the event is cancelled, and Bosun never cancels it. Marking it here is what keeps a window's
    // Closing from asking a question while the system waits (ApplicationExit's remarks; bs-gc9t).
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        ApplicationExit.Current.MarkExiting();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // bs-v7f3: Exit can be chosen while the host is still starting; tell that start's continuation.
        _exitBegan = true;

        // bs-8wu8: every step runs even if an earlier one fails. This used to be a straight line of calls
        // whose first step (saving the window placement) could throw, which skipped the host stop (the
        // unmount), the single-instance release and the shutdown guard's completion.
        new ExitSequence(RecordExitStepFailure)
            // bs-6to / ADR-020 Decision 7: from this step, the process is forced to exit if exit has not
            // finished within ShutdownGuard.DefaultBound, whatever it is stuck on. The UI hung on
            // 2026-10-01 because exit waited on a wedged supervisor and Windows killed the process.
            .Add("arm the shutdown guard", () => _shutdownGuard.BeginShutdown("application exit"))

            // Persists whatever geometry the window currently has, whether or not it is visible right
            // now. Normally the Closing handler has already done this (Shutdown closes the window first),
            // and a closed window may no longer be able to report its geometry; the controller and the
            // store both tolerate that.
            .Add("save the window placement", () => _mainWindowController?.PersistCurrentPlacement())
            .Add("dispose the tray icon", () => _trayIconController?.Dispose())
            .Add("dispose the startup tray icon", () => _startupTrayIcon?.Dispose())

            // Stop polling before the host goes away: the read-model reaches into IMountSupervisor on a
            // timer, and a tick that fires mid-teardown would be reading from services that are already
            // shutting down (bs-ww9.6).
            .Add("stop the status read model", () => _statusReadModel?.Stop())
            .Add("stop the host", StopHost)

            // Releases the named Mutex (so a restart or the next launch acquires cleanly rather than
            // relying on AbandonedMutexException handling) and stops the activation-channel listener
            // thread. Only meaningful when this was the primary instance -- the secondary-launch path
            // above already disposed it before reaching Shutdown().
            .Add("release the single-instance lock", SingleInstance.Dispose)

            // Finished in time: disarm the deadline.
            .Add("complete the shutdown guard", _shutdownGuard.Complete)
            .Run();

        base.OnExit(e);
    }

    private void RecordExitStepFailure(string step, Exception exception)
    {
        if (_logger is { } logger)
        {
            logger.LogError(exception, "Exit step '{Step}' failed; the remaining steps still ran.", step);
        }
        else
        {
            _bootstrap.RecordPreLoggerFailure($"Exit step '{step}' failed; the remaining steps still ran.", exception);
        }
    }

    private void StopHost()
    {
        // Also the path Exit takes while the host is still starting: the start is under way on another
        // thread, and StopAsync is built to run under it (StartupOrchestrator, bs-k4yc).
        if (_host is { } host)
        {
            HostShutdown.StopAndDispose(host, HostStopTimeout, _logger);
        }
    }

    private void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var exception = e.ExceptionObject as Exception;
        if (_logger is { } logger)
        {
            logger.LogCritical(
                exception,
                "Unhandled AppDomain exception (terminating: {IsTerminating}).",
                e.IsTerminating);
        }
        else if (e.IsTerminating)
        {
            // Pre-logger AND fatal: no logger, no tray icon, and in a moment no process either.
            // Recording it durably is necessary but not sufficient -- a record nobody reads is not
            // communication (ADR-012). This is the same catastrophic class as CreateHost() throwing,
            // reached by a different route, so it gets the same channel.
            _bootstrap.ReportTerminalPreLoggerFailure(
                "Bosun could not start: an unrecoverable error occurred during startup.",
                exception);
        }
        else
        {
            // Pre-logger but survivable -- record quietly; the process continues and the normal
            // channels take over once the logger resolves.
            _bootstrap.RecordPreLoggerFailure(
                "Unhandled AppDomain exception before the logger was available (non-terminating).",
                exception);
        }
    }

    // bs-twz: built on the first dispatcher exception, not at startup, so a container that cannot
    // resolve the health reporter (the case bs-4js exists for) cannot stop the handler from existing.
    private DispatcherExceptionPolicy? _dispatcherExceptionPolicy;

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (_logger is not { } logger)
        {
            // Pre-logger: e.Handled stays false, so this terminates the process. Same reasoning as the
            // AppDomain handler above: pre-logger plus fatal must be seen, not merely recorded.
            _bootstrap.ReportTerminalPreLoggerFailure(
                "Bosun could not start: an unrecoverable UI error occurred during startup.",
                e.Exception);
            return;
        }

        // bs-twz (maintainer decision 2026-11-01): once the logger exists, survive and mark red --
        // unless the runaway guard says otherwise. All of the decision lives in
        // DispatcherExceptionPolicy; nothing here may throw, because an exception escaping a
        // DispatcherUnhandledException handler ends the process with no explanation.
        try
        {
            _dispatcherExceptionPolicy ??= new DispatcherExceptionPolicy(
                TimeProvider.System, ResolveHealthReporter(), logger);
            e.Handled = _dispatcherExceptionPolicy.Decide(e.Exception) == DispatcherExceptionDecision.Handle;
        }
        catch (Exception ex)
        {
            // Last resort: we do not know what state the policy is in, so do not claim to have handled it.
            e.Handled = false;
            try
            {
                logger.LogCritical(ex, "The dispatcher exception handler itself failed; Bosun will exit.");
            }
            catch
            {
                // Nothing more can be done; the original exception terminates the process.
            }
        }
    }

    private IAppHealthReporter? ResolveHealthReporter()
    {
        try
        {
            return _host?.Services.GetService<IAppHealthReporter>();
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Could not resolve the application-health reporter for the dispatcher exception handler.");
            return null;
        }
    }
}
