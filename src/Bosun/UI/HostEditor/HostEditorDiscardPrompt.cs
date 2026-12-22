namespace Bosun.UI.HostEditor;

/// <summary>
/// When closing the host editor must ask first, and what it says (bs-gc9t). Cancel, Esc and the window's
/// close button all discard what was typed; asking every time would be noise for a form nobody touched, so
/// the question is put only when a value differs from what the form opened with.
/// </summary>
public static class HostEditorDiscardPrompt
{
    public const string Title = "Discard changes";

    public const string Message = "Discard your changes to this host? Nothing has been saved.";

    /// <summary>What closing the editor window does, decided from the facts about the moment.</summary>
    public enum CloseAction
    {
        /// <summary>Let the window close.</summary>
        Allow,

        /// <summary>Keep the window open: a save is still writing and will report into it.</summary>
        Block,

        /// <summary>Ask whether to discard what was typed, and close only on yes.</summary>
        AskToDiscard,
    }

    /// <summary>
    /// The close rules, in priority order. An exit in progress wins over everything: <c>Application.Shutdown</c>
    /// closes the window whatever it answers (WPF ignores a cancelled Closing then), so asking, or holding the
    /// close for a save, would only delay the exit behind a dialog, before the shutdown guard is armed.
    /// </summary>
    public static CloseAction DecideOnClose(bool applicationIsExiting, bool saveInFlight, bool savedJustNow, bool nothingToDiscard)
    {
        if (applicationIsExiting)
        {
            return CloseAction.Allow;
        }

        if (saveInFlight)
        {
            return CloseAction.Block;
        }

        return savedJustNow || nothingToDiscard ? CloseAction.Allow : CloseAction.AskToDiscard;
    }

    /// <summary>True when closing loses nothing: <paramref name="current"/> still holds what the form opened with.</summary>
    public static bool NothingToDiscard(HostFormModel opened, HostFormModel current)
    {
        ArgumentNullException.ThrowIfNull(opened);
        ArgumentNullException.ThrowIfNull(current);

        return opened.HasSameValuesAs(current);
    }
}
