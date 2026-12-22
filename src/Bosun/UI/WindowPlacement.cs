namespace Bosun.UI;

/// <summary>
/// Persisted window geometry (ADR-018 rule 1: "remembers its size and position across runs").
/// <see cref="Left"/>/<see cref="Top"/>/<see cref="Width"/>/<see cref="Height"/> are always the
/// RESTORED (non-maximized) bounds, even when <see cref="IsMaximized"/> is true -- mirroring
/// <see cref="System.Windows.Window.RestoreBounds"/> -- so restoring to a maximized window still
/// has somewhere sane to go if the user later un-maximizes it.
/// </summary>
public sealed record WindowPlacement
{
    public required double Left { get; init; }
    public required double Top { get; init; }
    public required double Width { get; init; }
    public required double Height { get; init; }
    public required bool IsMaximized { get; init; }

    /// <summary>
    /// Whether this is geometry worth saving (bs-8wu8): every number finite and the size positive. A window that
    /// was never shown, or is already closed, reports <c>Rect.Empty</c> for its restore bounds -- infinities and a
    /// negative size -- and JSON cannot hold those, so the store refuses them rather than throwing.
    /// </summary>
    public bool HasUsableBounds() =>
        double.IsFinite(Left) && double.IsFinite(Top) && double.IsFinite(Width) && double.IsFinite(Height)
        && Width > 0 && Height > 0;
}
