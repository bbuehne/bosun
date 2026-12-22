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

    /// <summary>True when closing loses nothing: <paramref name="current"/> still holds what the form opened with.</summary>
    public static bool NothingToDiscard(HostFormModel opened, HostFormModel current)
    {
        ArgumentNullException.ThrowIfNull(opened);
        ArgumentNullException.ThrowIfNull(current);

        return opened.HasSameValuesAs(current);
    }
}
