using System.Windows;
using Bosun.Watchdog;

namespace Bosun.UI;

/// <summary>
/// <see cref="IApplicationShutdown"/> over WPF: posts <see cref="Application.Shutdown()"/> to the
/// UI thread -- the same call (<see cref="ApplicationExit.Shutdown"/>) the tray's Exit item makes, so a watchdog restart exits through the
/// ordinary <c>App.OnExit</c> path. Posted rather than called, because the watchdog calls from a
/// timer thread and <c>Shutdown</c> must run on the dispatcher's.
/// </summary>
public sealed class WpfApplicationShutdown : IApplicationShutdown
{
    public void RequestShutdown()
    {
        var application = Application.Current;
        if (application is null)
        {
            return;
        }

        // Marked now, from the calling thread, not when the posted call runs: a window that is in the middle of
        // asking the user something must already stand aside by then (bs-gc9t).
        ApplicationExit.Current.MarkExiting();
        application.Dispatcher.BeginInvoke(() => ApplicationExit.Current.Shutdown());
    }
}
