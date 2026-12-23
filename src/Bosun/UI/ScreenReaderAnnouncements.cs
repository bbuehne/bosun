using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Threading;

namespace Bosun.UI;

/// <summary>
/// Tells a screen reader that the text of a live region has changed (bs-4shq). A text block marked
/// <c>AutomationProperties.LiveSetting</c> is only spoken when someone raises the change; WPF does not
/// raise it when the text is set.
/// </summary>
internal static class ScreenReaderAnnouncements
{
    /// <summary>Raises <see cref="AutomationEvents.LiveRegionChanged"/> for <paramref name="region"/> once
    /// the layout caused by the change has run, so a block that has only just become visible is in the
    /// automation tree when the event arrives. Does nothing, and costs nothing, when no screen reader or
    /// other automation client is listening.</summary>
    public static void TextChanged(UIElement region)
    {
        if (!AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
        {
            return;
        }

        region.Dispatcher.BeginInvoke(
            DispatcherPriority.Background,
            () => UIElementAutomationPeer.CreatePeerForElement(region)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged));
    }
}
