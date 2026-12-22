namespace Bosun.UI.Autostart;

/// <summary>
/// What the tray says when "Start with Windows" could not be switched (bs-gc9t). The menu item is rebuilt from
/// the real registration state every couple of seconds, so a failed toggle used to show a tick that flipped and
/// then silently flipped back, with only a log line to say why.
/// </summary>
public static class AutostartFailureMessage
{
    public static string For(bool wantedEnabled) => wantedEnabled
        ? "Could not turn on Start with Windows, so Bosun will not start when you sign in. The log has the reason."
        : "Could not turn off Start with Windows, so Bosun will still start when you sign in. The log has the reason.";
}
