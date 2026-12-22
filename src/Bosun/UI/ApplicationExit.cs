using System.Windows;

namespace Bosun.UI;

/// <summary>
/// The one way Bosun asks WPF to exit (bs-gc9t), and the flag that says an exit has begun.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why it exists.</b> <c>Application.Shutdown</c> closes every window and raises each one's <c>Closing</c>
/// before <c>App.OnExit</c> runs, and WPF ignores a cancelled <c>Closing</c> while it does. A window that asks a
/// question or blocks in <c>Closing</c> (the host editor does both) would therefore make the exit wait for the
/// user, or for a save, before the shutdown guard is even armed. Such a window asks <see cref="IsExiting"/> and
/// stands aside.
/// </para>
/// <para>
/// <b>Every exit goes through here.</b> The tray's Exit, the startup icon's Exit, the watchdog and manual
/// restarts (<see cref="WpfApplicationShutdown"/>) and App's own exits call <see cref="Shutdown"/>, which sets
/// the flag first. Windows ending the session is the exception: WPF calls <c>Application.Shutdown</c> itself on
/// WM_QUERYENDSESSION, after raising <c>Application.SessionEnding</c>, so <c>App.OnSessionEnding</c> calls
/// <see cref="MarkExiting"/> (Bosun never cancels the session ending, so the exit is certain). A test fails if
/// a source file calls <c>Shutdown(</c> any other way, so a later route cannot forget.
/// </para>
/// </remarks>
public sealed class ApplicationExit
{
    private readonly Action<int> _shutdownApplication;
    private volatile bool _exiting;

    public ApplicationExit(Action<int> shutdownApplication)
    {
        ArgumentNullException.ThrowIfNull(shutdownApplication);
        _shutdownApplication = shutdownApplication;
    }

    /// <summary>The instance the application uses.</summary>
    public static ApplicationExit Current { get; } = new(code => Application.Current?.Shutdown(code));

    /// <summary>True from the moment an exit is requested. Safe to read from any thread.</summary>
    public bool IsExiting => _exiting;

    /// <summary>Records that the application is going to exit. Idempotent, any thread.</summary>
    public void MarkExiting() => _exiting = true;

    /// <summary>Marks the exit, then shuts the application down. On the UI thread.</summary>
    public void Shutdown(int exitCode = 0)
    {
        MarkExiting();
        _shutdownApplication(exitCode);
    }
}
