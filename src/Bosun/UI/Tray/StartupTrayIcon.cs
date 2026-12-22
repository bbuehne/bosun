using System.Windows.Controls;
using H.NotifyIcon;
using H.NotifyIcon.Core;
using Microsoft.Extensions.Logging;

namespace Bosun.UI.Tray;

/// <summary>
/// The tray icon Bosun shows while it is still starting (bs-v7f3): a "starting" tooltip and an Exit item, and
/// nothing else. Replaced by <see cref="TrayIconController"/> once the services it reads exist.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a second, smaller icon.</b> ADR-012 makes the tray icon the always-on surface, but the real one reads
/// the config store, the supervisor and the health model, and those cannot be built before the startup sequence
/// has run (the config store's watcher needs the directory the first-run step creates). That sequence waits for
/// rclone's health check, provisioning and one probe after another, so the window with no icon at all lasted
/// exactly as long as startup was slow -- the moment a user most wants to see that Bosun is alive, or to quit it.
/// This icon needs nothing from the container.
/// </para>
/// <para>
/// Exit goes through <c>Application.Shutdown</c>, so <c>App.OnExit</c> stops the host even if its start has not
/// finished (the startup orchestrator is built for that: bs-k4yc). Pure UI wiring; the wording it shows is
/// <see cref="TrayStatus"/>, which is tested.
/// </para>
/// </remarks>
public sealed class StartupTrayIcon : IDisposable
{
    private readonly TaskbarIcon _taskbarIcon;
    private bool _disposed;

    /// <param name="requestExit">What the Exit item does. Runs on the UI thread.</param>
    public StartupTrayIcon(Action requestExit, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(requestExit);

        _taskbarIcon = new TaskbarIcon();
        Show(TrayStatus.Starting);

        var menu = new ContextMenu();
        var exitItem = new MenuItem { Header = "Exit" };
        exitItem.Click += (_, _) => requestExit();
        menu.Items.Add(exitItem);
        _taskbarIcon.ContextMenu = menu;

        // As in TrayIconController: a TaskbarIcon that is never put in a visual tree registers nothing with the
        // shell until it is told to, and efficiency mode would throttle the timers the supervisor runs on.
        _taskbarIcon.ForceCreate(enablesEfficiencyMode: false);

        if (!_taskbarIcon.IsCreated)
        {
            logger?.LogError("The startup tray icon was not created; Bosun has no tray presence until its own icon is built.");
        }
    }

    /// <summary>Replaces the icon and tooltip (e.g. with <see cref="TrayStatus.WindowUnavailable"/>).</summary>
    public void Show(TrayStatus status)
    {
        if (_disposed)
        {
            return;
        }

        var previous = _taskbarIcon.Icon;
        _taskbarIcon.Icon = GeneratedIconSourceFactory.Create(TrayIconAppearanceSelector.Select(status.IconHealth));
        previous?.Dispose();
        _taskbarIcon.ToolTipText = status.Tooltip;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _taskbarIcon.Dispose();
    }
}
