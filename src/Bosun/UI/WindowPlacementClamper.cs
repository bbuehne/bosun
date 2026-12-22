namespace Bosun.UI;

/// <summary>
/// Pure geometry: produces a sane default placement, and clamps a persisted one to the CURRENT
/// virtual screen (bs-ww9.3 / ADR-018 rule 1). This is the guard against the failure mode named
/// explicitly in the brief: "restoring a window to coordinates on a monitor that is no longer
/// attached puts it off-screen where the user cannot reach it." A laptop docked at one monitor
/// layout yesterday and undocked today, or a monitor simply unplugged, must never produce a
/// window the user cannot see or drag back.
/// </summary>
public static class WindowPlacementClamper
{
    public const double MinWidth = 400;
    public const double MinHeight = 300;
    public const double DefaultWidth = 900;
    public const double DefaultHeight = 600;

    /// <summary>First run, or a corrupt/missing persisted placement: a sensible size, centered on
    /// the current virtual screen.</summary>
    public static WindowPlacement CreateDefault(ScreenBounds virtualScreen)
    {
        var width = SanitizeDimension(DefaultWidth, DefaultWidth, MinWidth, virtualScreen.Width);
        var height = SanitizeDimension(DefaultHeight, DefaultHeight, MinHeight, virtualScreen.Height);

        return new WindowPlacement
        {
            Left = virtualScreen.Left + (virtualScreen.Width - width) / 2,
            Top = virtualScreen.Top + (virtualScreen.Height - height) / 2,
            Width = width,
            Height = height,
            IsMaximized = false,
        };
    }

    /// <summary>
    /// Clamps a persisted placement so it is fully reachable on <paramref name="virtualScreen"/>:
    /// width/height are capped to fit (never below <see cref="MinWidth"/>/<see cref="MinHeight"/>),
    /// and left/top are pulled back inside the screen bounds. A non-finite or non-positive
    /// dimension (a corrupt persisted file) falls back to the default size rather than propagating
    /// NaN/negative geometry into a real <see cref="System.Windows.Window"/>.
    /// </summary>
    public static WindowPlacement Clamp(WindowPlacement placement, ScreenBounds virtualScreen)
    {
        ArgumentNullException.ThrowIfNull(placement);

        var width = SanitizeDimension(placement.Width, DefaultWidth, MinWidth, virtualScreen.Width);
        var height = SanitizeDimension(placement.Height, DefaultHeight, MinHeight, virtualScreen.Height);

        // The window must fit entirely within the virtual screen if at all possible: the maximum
        // allowed Left/Top is "right/bottom edge of the screen minus the window's own size". When
        // the window is wider/taller than the screen (a huge saved size, or a much smaller screen
        // than before), Math.Max below pins it to the screen's own left/top edge instead of letting
        // the max go negative -- clamping to a reachable, if imperfect, position rather than
        // solving an impossible fit.
        var maxLeft = Math.Max(virtualScreen.Left, virtualScreen.Right - width);
        var maxTop = Math.Max(virtualScreen.Top, virtualScreen.Bottom - height);

        var left = double.IsFinite(placement.Left)
            ? Math.Clamp(placement.Left, virtualScreen.Left, maxLeft)
            : virtualScreen.Left;
        var top = double.IsFinite(placement.Top)
            ? Math.Clamp(placement.Top, virtualScreen.Top, maxTop)
            : virtualScreen.Top;

        return placement with { Left = left, Top = top, Width = width, Height = height };
    }

    /// <summary>The part of a window's top edge that must show on a monitor for the user to grab and move it.</summary>
    public const double TitleBandHeight = 40;

    /// <summary>How much of that band, across and down, must be on one monitor for the window to count as reachable.</summary>
    public const double MinVisibleWidth = 100;
    public const double MinVisibleHeight = 30;

    /// <summary>
    /// <see cref="CreateDefault(ScreenBounds)"/> centred on the primary monitor's work area when the monitors are
    /// known (the first of <paramref name="monitors"/>), so a default is never centred in an area of the virtual
    /// screen that no monitor shows. Without monitors it is the single-argument overload.
    /// </summary>
    public static WindowPlacement CreateDefault(ScreenBounds virtualScreen, IReadOnlyList<ScreenBounds> monitors)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        return CreateDefault(monitors.Count > 0 ? monitors[0] : virtualScreen);
    }

    /// <summary>
    /// <see cref="Clamp(WindowPlacement, ScreenBounds)"/> against the real monitors (bs-gc9t). The bounding box of
    /// the monitors contains stretches no monitor shows (a small monitor beside a large one, an unplugged
    /// one in the middle), so a placement inside it can still be out of sight.
    /// <list type="bullet">
    /// <item>A window whose title band is sufficiently visible on some monitor (<see cref="MinVisibleWidth"/> by
    /// <see cref="MinVisibleHeight"/>) is not moved, only its size is sanitised: it may lie partly off a monitor.</item>
    /// <item>Any other is moved onto the monitor nearest to where it was, fully inside that monitor's work area.</item>
    /// <item>With no <paramref name="monitors"/>, this is exactly the bounding-box clamp.</item>
    /// </list>
    /// </summary>
    public static WindowPlacement Clamp(WindowPlacement placement, ScreenBounds virtualScreen, IReadOnlyList<ScreenBounds> monitors)
    {
        ArgumentNullException.ThrowIfNull(placement);
        ArgumentNullException.ThrowIfNull(monitors);

        if (monitors.Count == 0)
        {
            return Clamp(placement, virtualScreen);
        }

        var width = SanitizeDimension(placement.Width, DefaultWidth, MinWidth, virtualScreen.Width);
        var height = SanitizeDimension(placement.Height, DefaultHeight, MinHeight, virtualScreen.Height);

        if (double.IsFinite(placement.Left) && double.IsFinite(placement.Top)
            && monitors.Any(m => IsReachableOn(m, placement.Left, placement.Top, width, height)))
        {
            return placement with { Width = width, Height = height };
        }

        var target = Nearest(monitors, placement.Left, placement.Top, width, height);
        return Clamp(placement with { Width = width, Height = height }, target);
    }

    private static bool IsReachableOn(ScreenBounds monitor, double left, double top, double width, double height)
    {
        var bandHeight = Math.Min(TitleBandHeight, height);
        var visibleWidth = Math.Min(left + width, monitor.Right) - Math.Max(left, monitor.Left);
        var visibleHeight = Math.Min(top + bandHeight, monitor.Bottom) - Math.Max(top, monitor.Top);
        return visibleWidth >= Math.Min(MinVisibleWidth, width) && visibleHeight >= Math.Min(MinVisibleHeight, bandHeight);
    }

    // The monitor closest to the window's centre; the first (primary) one when the position is unusable.
    private static ScreenBounds Nearest(IReadOnlyList<ScreenBounds> monitors, double left, double top, double width, double height)
    {
        if (!double.IsFinite(left) || !double.IsFinite(top))
        {
            return monitors[0];
        }

        var centreX = left + width / 2;
        var centreY = top + height / 2;
        var best = monitors[0];
        var bestDistance = double.MaxValue;
        foreach (var monitor in monitors)
        {
            var dx = centreX - Math.Clamp(centreX, monitor.Left, monitor.Right);
            var dy = centreY - Math.Clamp(centreY, monitor.Top, monitor.Bottom);
            var distance = dx * dx + dy * dy;
            if (distance < bestDistance)
            {
                best = monitor;
                bestDistance = distance;
            }
        }

        return best;
    }

    private static double SanitizeDimension(double value, double fallback, double min, double screenExtent)
    {
        if (!double.IsFinite(value) || value <= 0)
        {
            value = fallback;
        }

        // Never let the screen being smaller than `min` produce an invalid Clamp range (min must
        // be <= max) -- a tiny or misreported virtual screen still gets a window at least `min`
        // in size, even if that means it does not fully fit. Better than a degenerate 0x0 window.
        var upperBound = Math.Max(min, screenExtent);
        return Math.Clamp(value, min, upperBound);
    }
}
