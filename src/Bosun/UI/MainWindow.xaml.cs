using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Bosun.Configuration;
using Bosun.Health;
using Bosun.Import;
using Bosun.Supervisor;
using Bosun.UI.Banner;
using Bosun.UI.HostEditor;
using Bosun.UI.Tray;
using Microsoft.Extensions.Logging;
using Bosun.Status;

namespace Bosun.UI;

/// <summary>
/// The real main window (bs-ww9.3, ADR-018). Implements <see cref="IAppWindow"/> so
/// <see cref="MainWindowController"/> can drive show/hide/activate and geometry without knowing
/// about WPF; this class is the thin, deliberately untested (per CLAUDE.md's XAML/drawing
/// carve-out) adapter between the two.
/// </summary>
/// <remarks>
/// <para>
/// <b>Composition, not construction.</b> The composition root (<c>App.xaml.cs</c>) constructs
/// this with the parameterless constructor <c>InitializeComponent</c> requires, then calls
/// <see cref="Configure"/> once with the real <see cref="IStatusReadModel"/> and
/// <see cref="HostActionDispatcher"/> -- the same two-step "construct, then wire" shape
/// <see cref="MainWindowController"/> itself uses for <see cref="MainWindowController.Initialize"/>.
/// </para>
/// <para>
/// <b>What this window shows, and what it does not.</b> ADR-018's stated reasons for a window at
/// all are a readable status table and a scrollable transition log. The table is here: one
/// <see cref="HostRowPresentation"/> per row of <see cref="IStatusReadModel.Current"/>, refreshed on
/// a timer, with the State column derived from each row's <see cref="StatusCategory"/> (bs-ww9.1.2)
/// and the causal sentence in Details. The application-health banner above it (bs-yyg) carries the
/// app-wide causes. A scrollable transition-log view does not exist yet.
/// </para>
/// </remarks>
public partial class MainWindow : Window, IAppWindow
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(2);

    private readonly DispatcherTimer _refreshTimer;
    private IStatusReadModel? _statusReadModel;

    // bs-gc9t: one collection for the life of the window, updated in place (HostRowCollection), so the
    // grid's view -- and with it the user's column sort, the selected row and the focus -- survives a refresh.
    private readonly ObservableCollection<HostRowPresentation> _rows = [];
    private string? _hostsFilePath;

    // bs-yyg: the banner's view model (always present, so the XAML bindings resolve from the first
    // frame) and the health source it is fed from (null until Configure).
    private readonly HealthBannerViewModel _healthBanner = new();
    private IAppHealth? _appHealth;

    // bs-ww9.1.3: the zero-hosts panel's view model (always present, like the banner's) and the
    // config store it counts hosts from (null when no config is in service, which hides the panel).
    private readonly HostsEmptyStateViewModel _emptyState = new();
    private IHostConfigStore? _emptyStateConfigStore;
    private HostActionDispatcher? _actionDispatcher;

    // bs-ww9.8 / ADR-019: null until ConfigureHostEditor is called. HostEditorController owns all
    // create/edit/delete logic (unit-tested separately, per CLAUDE.md); this window only opens
    // HostEditorWindow/HostKeyPromptWindow and reacts to their results.
    private HostEditorController? _hostEditorController;
    private IHostConfigStore? _hostConfigStore;
    private IIdentityFilePicker? _identityFilePicker;
    private IDriveLetterInspector? _driveLetterInspector;

    // bs-ww9.9 / ADR-019: Bitvise/Tunnelier profile import. Null until ConfigureHostEditor is
    // called, same lifecycle as the fields above.
    private IBitviseProfilePicker? _bitviseProfilePicker;
    private IBitviseProfileParser? _bitviseProfileParser;

    public ILogger<MainWindow>? Logger { get; set; }

    public MainWindow()
    {
        InitializeComponent();

        // Only the banner takes this view model as its DataContext; the grid and the header keep
        // theirs (none) and are populated from code, as before.
        HealthBanner.DataContext = _healthBanner;
        EmptyStatePanel.DataContext = _emptyState;

        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = RefreshInterval };
        _refreshTimer.Tick += (_, _) => RefreshRows();

        HostsGrid.ItemsSource = _rows;
        HostsGrid.ContextMenuOpening += OnHostsGridContextMenuOpening;
        HostsGrid.PreviewMouseRightButtonDown += OnHostsGridPreviewMouseRightButtonDown;
        HostsGrid.PreviewKeyDown += OnHostsGridPreviewKeyDown;
    }

    /// <summary>Wires the real dependencies in and starts the refresh timer. Call once, after
    /// construction and before the window is shown.</summary>
    public void Configure(IStatusReadModel statusReadModel, HostActionDispatcher actionDispatcher, IAppHealth appHealth)
    {
        _statusReadModel = statusReadModel;
        _appHealth = appHealth;
        _actionDispatcher = actionDispatcher;

        // bs-aoz: the banner's repair buttons run through the same dispatcher the tray's Repair menu
        // uses, so the two surfaces cannot behave differently (ADR-018).
        _healthBanner.UseActions(kind => new RelayCommand(() => actionDispatcher.Repair(kind)));
        RefreshRows();
        _refreshTimer.Start();
    }

    /// <summary>Wires host create/edit/delete (bs-ww9.8, ADR-019). Separate from <see cref="Configure"/>
    /// rather than folded into it, to keep that method's existing signature/callers stable.</summary>
    public void ConfigureHostEditor(
        HostEditorController hostEditorController,
        IHostConfigStore hostConfigStore,
        IIdentityFilePicker identityFilePicker,
        IDriveLetterInspector driveLetterInspector,
        IBitviseProfilePicker bitviseProfilePicker,
        IBitviseProfileParser bitviseProfileParser)
    {
        _hostEditorController = hostEditorController;
        _hostConfigStore = hostConfigStore;
        _identityFilePicker = identityFilePicker;
        _driveLetterInspector = driveLetterInspector;
        _bitviseProfilePicker = bitviseProfilePicker;
        _bitviseProfileParser = bitviseProfileParser;
    }

    /// <summary>Wires the zero-hosts panel (bs-ww9.1.3): the full path of <c>hosts.toml</c> to show, and
    /// the config store hosts are counted from -- <see langword="null"/> when no config is in service,
    /// so the panel never claims "no hosts" about a config that did not load.</summary>
    public void ConfigureEmptyState(string hostsFilePath, IHostConfigStore? configStore)
    {
        _emptyState.UseHostsFile(hostsFilePath);
        _hostsFilePath = hostsFilePath;
        _emptyStateConfigStore = configStore;
        RefreshEmptyState();
    }

    private void RefreshEmptyState() =>
        _emptyState.Update(_emptyStateConfigStore?.Current.Hosts.Count, canAddHost: _hostEditorController is not null);

    private void OnCopyDiagnosticsClick(object sender, RoutedEventArgs e) =>
        _actionDispatcher?.CopyDiagnostics();

    // bs-gc9t: the host editor is wired only when hosts.toml loaded; a button that does nothing reads as broken.
    private void ShowHostEditorUnavailable() =>
        MessageBox.Show(
            this,
            HostEditorUnavailableNotice.Message(_hostsFilePath),
            HostEditorUnavailableNotice.Title,
            MessageBoxButton.OK,
            MessageBoxImage.Information);

    private void OnAddHostClick(object sender, RoutedEventArgs e)
    {
        if (_hostEditorController is null || _identityFilePicker is null)
        {
            ShowHostEditorUnavailable();
            return;
        }

        var prompt = new HostKeyPromptWindow(_hostEditorController) { Owner = this };
        if (prompt.ShowDialog() != true)
        {
            return;
        }

        var form = _hostEditorController.CreateNewHostForm(prompt.HostKey);
        new HostEditorWindow(
            _hostEditorController,
            _identityFilePicker!,
            HostEditorController.BuildDriveLetterOptions(
                _hostConfigStore!.Current,
                _driveLetterInspector!.InUseLetters(),
                form.IsNewHost ? null : form.Key),
            form) { Owner = this }.ShowDialog();
    }

    /// <summary>"Import from Bitvise..." (bs-ww9.9, ADR-019): picks a profile file, parses it, and
    /// -- only on success -- opens the ordinary new-host flow with the form pre-filled. Never
    /// writes a host directly; the user still confirms via <see cref="HostEditorWindow"/>'s normal
    /// Save.</summary>
    private async void OnImportBitviseClick(object sender, RoutedEventArgs e)
    {
        if (_hostEditorController is null || _identityFilePicker is null
            || _bitviseProfilePicker is null || _bitviseProfileParser is null || _hostConfigStore is null)
        {
            ShowHostEditorUnavailable();
            return;
        }

        var path = _bitviseProfilePicker.PickProfileFile();
        if (path is null)
        {
            return;
        }

        // bs-gc9t: off the UI thread (a slow share must not freeze the window) and size-limited.
        var read = await BitviseProfileFile.ReadAsync(path);
        if (ApplicationExit.Current.IsExiting)
        {
            // Shutdown began while the file was read; a window cannot be opened once it has.
            return;
        }

        if (!read.Succeeded)
        {
            Logger?.LogWarning("Could not read Bitvise profile {Path}: {Error}", path, read.Error);
            MessageBox.Show(
                this,
                read.Error ?? $"Could not read '{path}'.",
                "Import failed",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return;
        }

        var imported = _bitviseProfileParser.Parse(read.Bytes!);
        if (!imported.Succeeded)
        {
            Logger?.LogInformation("Bitvise import of {Path} did not find a usable hostname: {Error}", path, imported.Error);
            MessageBox.Show(
                this,
                $"Could not import '{Path.GetFileName(path)}':{Environment.NewLine}{imported.Error}",
                "Import failed",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var suggestedKey = BitviseShortNameDeriver.Derive(Path.GetFileName(path));
        var prompt = new HostKeyPromptWindow(_hostEditorController, suggestedKey) { Owner = this };
        if (prompt.ShowDialog() != true)
        {
            return;
        }

        var form = _hostEditorController.CreateImportedHostForm(prompt.HostKey, imported);
        new HostEditorWindow(
            _hostEditorController,
            _identityFilePicker!,
            HostEditorController.BuildDriveLetterOptions(
                _hostConfigStore.Current,
                _driveLetterInspector!.InUseLetters(),
                editingHostKey: null),
            form,
            importNotice:
                "Imported from Bitvise — hostname and username were pre-filled from the profile. "
                + "The port is set to 22, the SSH default: Bosun does not read it from the profile, "
                + "so check it against your Bitvise profile. The key was not imported either. "
                + "Bitvise stores keys in its own store, not as files: choose an OpenSSH private "
                + "key file below, or export one from Bitvise's key manager first.")
        { Owner = this }.ShowDialog();
    }

    private void OpenEditHostDialog(string hostKey)
    {
        if (_hostEditorController is null || _identityFilePicker is null || _hostConfigStore is null)
        {
            return;
        }

        if (!_hostConfigStore.Current.Hosts.TryGetValue(hostKey, out var existing))
        {
            Logger?.LogWarning("Edit requested for {HostKey}, which is no longer in the current config", hostKey);
            return;
        }

        var form = HostEditorController.CreateEditForm(existing);
        new HostEditorWindow(
            _hostEditorController,
            _identityFilePicker!,
            HostEditorController.BuildDriveLetterOptions(
                _hostConfigStore!.Current,
                _driveLetterInspector!.InUseLetters(),
                form.IsNewHost ? null : form.Key),
            form) { Owner = this }.ShowDialog();
    }

    private async void ConfirmAndDeleteHost(string hostKey, string displayName, bool isMounted)
    {
        if (_hostEditorController is null)
        {
            return;
        }

        var mountWarning = isMounted
            ? "\n\nThis host is currently mounted -- its drive will be unmounted first."
            : string.Empty;

        var confirmed = MessageBox.Show(
            this,
            $"Delete host '{displayName}'? This removes it from hosts.toml and cannot be undone.{mountWarning}",
            "Delete host",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (confirmed != MessageBoxResult.Yes)
        {
            return;
        }

        var result = await _hostEditorController.DeleteAsync(hostKey);
        if (!result.Succeeded)
        {
            MessageBox.Show(
                this,
                result.Error ?? "Delete failed.",
                "Delete failed",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void RefreshRows()
    {
        if (_statusReadModel is null)
        {
            return;
        }

        try
        {
            var rows = _statusReadModel.Current.Rows;
            var health = _statusReadModel.Current.Health;

            // In place, keeping the selection by host key: a row whose content changed is replaced, which
            // drops it from the grid's selection, so the selected host is picked again afterwards.
            var selectedKey = (HostsGrid.SelectedItem as HostRowPresentation)?.Row.HostKey;
            HostRowCollection.Update(_rows, rows.Select(HostRowPresentation.Create).ToList());
            if (selectedKey is not null && (HostsGrid.SelectedItem as HostRowPresentation)?.Row.HostKey != selectedKey)
            {
                HostsGrid.SelectedItem = _rows.FirstOrDefault(r => r.Row.HostKey == selectedKey);
            }

            // The header and the banner come from one Update so they cannot disagree.
            _healthBanner.Update(_appHealth?.Current ?? AppHealth.Healthy, health);
            HealthTextBlock.Text = _healthBanner.HeaderText;
            RefreshEmptyState();
        }
        catch (Exception ex)
        {
            // The window's table going stale for one tick beats an exception escaping a
            // DispatcherTimer.Tick handler, which WPF surfaces as an unhandled dispatcher
            // exception and (per App.xaml.cs's handler) can bring the whole process down.
            Logger?.LogWarning(ex, "Failed to refresh the host status table");
        }
    }

    // bs-gc9t: the grid's context menu used to be built and assigned inside ContextMenuOpening. WPF's own
    // handler for that event runs before the grid's, finds no menu on the first right-click (so nothing opens),
    // and on every later one opens the menu left over from the previous click -- built for the previous row.
    // The menu is therefore built for the row under the pointer before the event is raised: on the right
    // button going down (which also selects that row), and on the keyboard's menu key for the selected row.
    private void OnHostsGridPreviewMouseRightButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var rowContainer = FindAncestor<DataGridRow>(e.OriginalSource as DependencyObject);
        if (rowContainer?.Item is HostRowPresentation presentation)
        {
            rowContainer.IsSelected = true;
            HostsGrid.ContextMenu = BuildHostMenu(presentation.Row);
        }
        else
        {
            HostsGrid.ContextMenu = null;
        }
    }

    private void OnHostsGridPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        var isMenuKey = e.Key == System.Windows.Input.Key.Apps
            || (e.Key == System.Windows.Input.Key.F10 && System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Shift);
        if (isMenuKey)
        {
            HostsGrid.ContextMenu = HostsGrid.SelectedItem is HostRowPresentation presentation
                ? BuildHostMenu(presentation.Row)
                : null;
        }
    }

    private void OnHostsGridContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // Nothing to show for a click on empty space, the header, or before the window is wired.
        if (HostsGrid.ContextMenu is null)
        {
            e.Handled = true;
        }
    }

    private ContextMenu? BuildHostMenu(HostStatusRow row)
    {
        if (_actionDispatcher is null)
        {
            return null;
        }

        var menu = new ContextMenu();
        foreach (var action in HostContextMenuBuilder.Build(row))
        {
            var item = new MenuItem { Header = action.Label, IsEnabled = action.IsEnabled };
            item.Click += (_, _) => _actionDispatcher.Dispatch(action.Kind, row);
            menu.Items.Add(item);
        }

        // bs-ww9.8 / ADR-019: Edit/Delete are config operations, not supervisor commands, so they
        // are dispatched straight to HostEditorController rather than through
        // HostContextMenuBuilder/HostActionDispatcher (which exist specifically for the
        // IMountSupervisor-facing actions shared with the tray menu -- Invariant I4's boundary).
        if (_hostEditorController is not null)
        {
            menu.Items.Add(new Separator());

            var editItem = new MenuItem { Header = "Edit Host..." };
            editItem.Click += (_, _) => OpenEditHostDialog(row.HostKey);
            menu.Items.Add(editItem);

            var deleteItem = new MenuItem { Header = "Delete Host..." };
            deleteItem.Click += (_, _) => ConfirmAndDeleteHost(row.HostKey, row.DisplayName, row.State is MountState.Mounted or MountState.Mounting);
            menu.Items.Add(deleteItem);
        }

        return menu;
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    // ------------------------------------------------------------------------------------------
    // IAppWindow
    // ------------------------------------------------------------------------------------------

    public WindowPlacement GetPlacement()
    {
        var isMaximized = WindowState == WindowState.Maximized;
        var declared = new Rect(Left, Top, ActualWidth > 0 ? ActualWidth : Width, ActualHeight > 0 ? ActualHeight : Height);

        // RestoreBounds is Rect.Empty (infinities) for a window that was never shown or is already closed
        // (bs-8wu8); the declared geometry is the best remaining answer, and the store refuses what is unusable.
        // Used for every state but Normal (bs-gc9t): a minimized window reports Left and Top of about -32000,
        // which would be saved and then clamped to a corner of the screen at the next start.
        var bounds = WindowState != WindowState.Normal && !RestoreBounds.IsEmpty ? RestoreBounds : declared;

        return new WindowPlacement
        {
            Left = bounds.Left,
            Top = bounds.Top,
            Width = bounds.Width,
            Height = bounds.Height,
            IsMaximized = isMaximized,
        };
    }

    public void ApplyPlacement(WindowPlacement placement)
    {
        ArgumentNullException.ThrowIfNull(placement);

        Left = placement.Left;
        Top = placement.Top;
        Width = placement.Width;
        Height = placement.Height;
        WindowState = placement.IsMaximized ? WindowState.Maximized : WindowState.Normal;
    }

    public bool IsMinimized => WindowState == WindowState.Minimized;

    // A window minimized from maximized comes back maximized: Normal here only means "not minimized", and the
    // window manager restores the state it had before.
    public void Restore() => SystemCommands.RestoreWindow(this);

    // Explicit implementation: Window.Activate() returns bool (whether the OS honoured the
    // activation request); IAppWindow.Activate() is void -- see that interface's remarks for why
    // the controller has no use for the result.
    void IAppWindow.Activate() => Activate();
}
