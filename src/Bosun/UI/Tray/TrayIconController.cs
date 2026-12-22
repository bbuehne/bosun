using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Bosun.Health;
using Bosun.Repair;
using Bosun.Supervisor;
using Bosun.UI.Autostart;
using Bosun.UI;
using H.NotifyIcon;
using H.NotifyIcon.Core;
using Microsoft.Extensions.Logging;
using Bosun.Status;

namespace Bosun.UI.Tray;

/// <summary>
/// Owns the <c>H.NotifyIcon</c> tray icon (bs-ww9.5, E9b): renders <see cref="AggregateHealth"/>
/// at a glance (ADR-012 Decision 3), builds the per-host context menu, shows/hides the main window,
/// and raises a balloon on an unexpected unmount (ADR-005) and when Bosun enters a Faulted state
/// (ADR-012, <see cref="DegradedStateNotifier"/>). Pure UI wiring -- the logic it calls
/// into (<see cref="TrayIconAppearanceSelector"/>, <see cref="HostContextMenuBuilder"/>,
/// <see cref="HostActionDispatcher"/>, <see cref="UnexpectedUnmountDetector"/>) is what carries the
/// unit tests; this class itself is not unit-tested, matching CLAUDE.md's carve-out for XAML and
/// drawing code and the same shape as <c>App.xaml.cs</c> and <c>Bosun.UI.MainWindow</c>.
/// </summary>
/// <remarks>
/// <b>Why polling, not an event.</b> <c>IMountSupervisor</c> exposes no change event by design (see
/// its remarks, and bs-ww9.6's brief: "the supervisor exposes no change event; polling is
/// deliberate and avoids cross-thread marshalling problems"). This class polls
/// <see cref="IStatusReadModel"/> on its own <see cref="DispatcherTimer"/>, already on the UI
/// thread, so no cross-thread marshalling is needed for the icon/menu updates it drives.
/// </remarks>
public sealed class TrayIconController : IDisposable
{
    /// <summary>
    /// How often the tray icon and its context menu are rebuilt from
    /// <see cref="IStatusReadModel"/>, and how often the transition history is checked for a new
    /// unexpected unmount. Two seconds: frequent enough that an unmount/remount reads as prompt,
    /// infrequent enough that rebuilding a WPF <see cref="ContextMenu"/> on every tick is not
    /// wasted work for a menu that is open only rarely. Independent of whatever cadence
    /// bs-ww9.6's read-model itself uses internally to poll the supervisor -- this timer only
    /// controls how often THIS class re-reads whatever <see cref="IStatusReadModel"/> currently
    /// reports.
    /// </summary>
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(2);

    private readonly TaskbarIcon _taskbarIcon;
    private readonly IStatusReadModel _statusReadModel;
    private readonly IAppHealth _appHealth;
    private readonly IMountSupervisor _supervisor;
    private readonly HostActionDispatcher _actionDispatcher;
    private readonly MainWindowController _windowController;
    private readonly IAutostartRegistration _autostart;
    private readonly ILogger<TrayIconController>? _logger;
    private readonly DispatcherTimer _refreshTimer;
    private readonly DegradedStateNotifier _degradedStateNotifier;

    private TrayStatus? _lastRenderedStatus;
    private DateTimeOffset _lastProcessedTransitionUtc = DateTimeOffset.MinValue;
    private bool _transitionBaselineEstablished;
    private bool _disposed;

    public TrayIconController(
        IStatusReadModel statusReadModel,
        IAppHealth appHealth,
        IMountSupervisor supervisor,
        HostActionDispatcher actionDispatcher,
        MainWindowController windowController,
        IAutostartRegistration autostart,
        ILogger<TrayIconController>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(statusReadModel);
        ArgumentNullException.ThrowIfNull(appHealth);
        ArgumentNullException.ThrowIfNull(supervisor);
        ArgumentNullException.ThrowIfNull(actionDispatcher);
        ArgumentNullException.ThrowIfNull(windowController);
        ArgumentNullException.ThrowIfNull(autostart);

        _statusReadModel = statusReadModel;
        _appHealth = appHealth;
        _supervisor = supervisor;
        _actionDispatcher = actionDispatcher;
        _windowController = windowController;
        _autostart = autostart;
        _logger = logger;

        _taskbarIcon = new TaskbarIcon();
        _taskbarIcon.TrayLeftMouseUp += (_, _) => _windowController.ShowAndActivate();

        // Set the icon BEFORE creating the Win32 notification icon, so it is never briefly blank.
        var initial = _statusReadModel.Current;
        UpdateIcon(TrayStatus.Compose(initial.Health, _appHealth.Current, initial.Rows));

        // TaskbarIcon is a FrameworkElement: declared in XAML it creates the actual Win32
        // notification icon when it is loaded into a visual tree. Bosun constructs it in code and
        // never puts it in one -- the tray is not part of any window -- so without this call it is
        // a live object that has never registered anything with the shell. It SILENTLY does
        // nothing: no exception, no log line, and the app looks fine right up until the window is
        // closed and the user discovers there is nothing to restore it from.
        //
        // enablesEfficiencyMode: false -- that flag opts the process into Windows' efficiency
        // mode, which throttles background work. Bosun's whole job is timers: probe cadences,
        // mounted deep probes, idle unmount, reconciliation. Throttling those is precisely what
        // must not happen (ADR-011: a mounted host is ALWAYS probed).
        _taskbarIcon.ForceCreate(enablesEfficiencyMode: false);

        if (!_taskbarIcon.IsCreated)
        {
            // Fail loudly in the log rather than leaving a tray-less Bosun looking healthy.
            _logger?.LogError(
                "The tray icon was not created. Bosun is running but has no tray presence, so closing " +
                "the window leaves no way to reach it short of restarting.");
        }

        // bs-ww9.1.1: one toast when Bosun enters a Faulted state. IAppHealth.Changed can fire on a
        // timer or worker thread, so the balloon is shown from the dispatcher.
        _degradedStateNotifier = new DegradedStateNotifier(
            _appHealth,
            (title, text) => _taskbarIcon.Dispatcher.InvokeAsync(() => ShowBalloon(title, text, NotificationIcon.Error)));

        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = RefreshInterval,
        };
        _refreshTimer.Tick += (_, _) => Refresh();

        Refresh();
        _refreshTimer.Start();
    }

    private void Refresh()
    {
        IReadOnlyList<HostStatusRow> rows;
        TrayStatus status;

        try
        {
            // One read, so the rows and the roll-up the tooltip is composed from are one poll.
            var snapshot = _statusReadModel.Current;
            rows = snapshot.Rows;
            status = TrayStatus.Compose(snapshot.Health, _appHealth.Current, rows);
        }
        catch (Exception ex)
        {
            // The read-model must never take the tray icon down with it -- a stale icon/menu is
            // far better than an exception escaping a DispatcherTimer.Tick handler, which WPF
            // treats as an unhandled dispatcher exception.
            _logger?.LogWarning(ex, "Failed to refresh tray status");
            return;
        }

        UpdateIcon(status);
        UpdateContextMenu(rows);
        CheckForUnexpectedUnmounts(rows);
    }

    private void UpdateIcon(TrayStatus status)
    {
        // Record equality: icon level and tooltip text both. The tooltip can change (a different
        // top issue) while the icon colour does not, and the icon is only rebuilt when it must be.
        if (_lastRenderedStatus == status)
        {
            return;
        }

        var iconChanged = _lastRenderedStatus?.IconHealth != status.IconHealth;
        if (iconChanged)
        {
            ReplaceIcon(status.IconHealth);
        }

        _taskbarIcon.ToolTipText = status.Tooltip;
        _lastRenderedStatus = status;
    }

    private void ReplaceIcon(AggregateHealth health)
    {
        var appearance = TrayIconAppearanceSelector.Select(health);

        // Icon, not IconSource: the IconSource path resolves a URI and cannot accept an icon
        // generated at runtime -- see GeneratedIconSourceFactory's remarks. Setting IconSource
        // with a RenderTargetBitmap threw on H.NotifyIcon's own dispatcher continuation, where
        // nothing could catch it, and killed the process with a mount still up.
        var previous = _taskbarIcon.Icon;
        _taskbarIcon.Icon = GeneratedIconSourceFactory.Create(appearance);

        // The Icon property does not take ownership, so the one being replaced is ours to release.
        previous?.Dispose();
    }

    private void UpdateContextMenu(IReadOnlyList<HostStatusRow> rows)
    {
        var menu = new ContextMenu();

        var toggleItem = new MenuItem
        {
            Header = _windowController.IsWindowVisible ? "Hide window" : "Show window",
        };
        toggleItem.Click += (_, _) => _windowController.ToggleVisibility();
        menu.Items.Add(toggleItem);
        menu.Items.Add(new Separator());

        foreach (var row in rows)
        {
            // bs-ww9.1.2: the status is in the header ("Mercury — parked"), not only on hover.
            var hostItem = new MenuItem { Header = HostRowPresentation.Create(row).TrayHeader, ToolTip = row.StatusText };

            foreach (var action in HostContextMenuBuilder.Build(row))
            {
                var actionItem = new MenuItem { Header = action.Label, IsEnabled = action.IsEnabled };
                actionItem.Click += (_, _) => _actionDispatcher.Dispatch(action.Kind, row);
                hostItem.Items.Add(actionItem);
            }

            menu.Items.Add(hostItem);
        }

        menu.Items.Add(new Separator());

        // bs-ojc.1: checked state is re-read from IAutostartRegistration every rebuild (this
        // whole method already re-runs on RefreshInterval), never cached across ticks -- a toggle
        // that remembered its own belief instead of reality is precisely the bug the acceptance
        // criteria call out.
        var autostartItem = new MenuItem
        {
            Header = "Start with Windows",
            IsCheckable = true,
            IsChecked = IsAutostartEnabledSafe(),
        };
        autostartItem.Click += (_, _) => ToggleAutostart(autostartItem.IsChecked);
        menu.Items.Add(autostartItem);

        // bs-aoz / ADR-020 Decision 5: the repair actions. The same dispatcher call the health banner's
        // buttons make, so the two surfaces cannot drift. Always enabled: a repair is exactly what the
        // user reaches for when something is wrong, and each one confirms before doing anything that
        // disconnects a drive.
        var repairMenu = new MenuItem { Header = "Repair" };
        foreach (var kind in RepairActionPlan.TrayOrder)
        {
            var repairItem = new MenuItem { Header = RepairActionPlan.Label(kind) };
            repairItem.Click += (_, _) => _actionDispatcher.Repair(kind);
            repairMenu.Items.Add(repairItem);
        }

        menu.Items.Add(repairMenu);

        // bs-ds3: same dispatcher the window's button uses, so both do exactly the same thing.
        var diagnosticsItem = new MenuItem { Header = "Copy diagnostics" };
        diagnosticsItem.Click += (_, _) => _actionDispatcher.CopyDiagnostics();
        menu.Items.Add(diagnosticsItem);

        var exitItem = new MenuItem { Header = "Exit" };
        exitItem.Click += (_, _) => ApplicationExit.Current.Shutdown();
        menu.Items.Add(exitItem);

        _taskbarIcon.ContextMenu = menu;
    }

    private bool IsAutostartEnabledSafe()
    {
        try
        {
            return _autostart.IsEnabled();
        }
        catch (Exception ex)
        {
            // Defense in depth: IAutostartRegistration's own contract already guarantees it never
            // throws (ADR-012 fail-soft), but this class wraps every other call into its
            // collaborators the same way (see Refresh() and CheckForUnexpectedUnmounts) rather
            // than trusting a contract silently -- a stale, unchecked toggle is a far smaller
            // problem than a WPF ContextMenu rebuild throwing out of a DispatcherTimer.Tick.
            _logger?.LogWarning(ex, "Failed to read autostart registration state for the tray menu");
            return false;
        }
    }

    private void ToggleAutostart(bool wantEnabled)
    {
        try
        {
            var result = wantEnabled ? _autostart.Enable() : _autostart.Disable();
            if (result == AutostartResult.Failed)
            {
                _logger?.LogWarning(
                    "Failed to {Action} autostart from the tray menu", wantEnabled ? "enable" : "disable");
                ReportAutostartFailure(wantEnabled);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to toggle autostart from the tray menu");
            ReportAutostartFailure(wantEnabled);
        }
    }

    // bs-gc9t: the menu rebuilds from the real registration state, so without a message the tick just flips back.
    private void ReportAutostartFailure(bool wantEnabled) =>
        ShowBalloon("Bosun", AutostartFailureMessage.For(wantEnabled), NotificationIcon.Warning);

    /// <summary>
    /// bs-ww9.5: "Balloon notification on UNEXPECTED unmount ... MUST NOT be silent" (ADR-005).
    /// The first call after construction only establishes a baseline timestamp and raises nothing
    /// -- without that, every transition already in the bounded history at startup (including ones
    /// from crash-recovery adoption; see bs-ww9.2) would replay as a fresh balloon the moment
    /// Bosun launches.
    /// </summary>
    private void CheckForUnexpectedUnmounts(IReadOnlyList<HostStatusRow> rows)
    {
        IReadOnlyList<MountTransitionEntry> history;
        try
        {
            history = _supervisor.GetTransitionHistory();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to read transition history for unexpected-unmount notifications");
            return;
        }

        if (!_transitionBaselineEstablished)
        {
            _transitionBaselineEstablished = true;
            _lastProcessedTransitionUtc = history.Count > 0 ? history[0].TimestampUtc : DateTimeOffset.MinValue;
            return;
        }

        var newUnexpected = UnexpectedUnmountDetector.SelectNewUnexpectedUnmounts(history, _lastProcessedTransitionUtc);

        foreach (var entry in newUnexpected)
        {
            var displayName = rows.FirstOrDefault(r => r.HostKey == entry.HostKey)?.DisplayName ?? entry.HostKey;
            ShowBalloon("Bosun", $"{displayName} was unmounted — {entry.Trigger}", NotificationIcon.Warning);
        }

        if (history.Count > 0)
        {
            _lastProcessedTransitionUtc = history[0].TimestampUtc;
        }
    }

    /// <summary>The one place a balloon is shown, for both the unexpected-unmount toast and the
    /// faulted-state toast. UI thread only.</summary>
    private void ShowBalloon(string title, string text, NotificationIcon icon)
    {
        if (_disposed)
        {
            return;
        }

        _taskbarIcon.ShowNotification(title, text, icon);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _degradedStateNotifier.Dispose();
        _refreshTimer.Stop();
        _taskbarIcon.Dispose();
    }
}
