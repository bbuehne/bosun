using System.Windows.Media;

namespace Bosun.Tests.UI.Accessibility;

/// <summary>WCAG 2.x contrast ratio between two opaque colours (bs-4shq).</summary>
internal static class Wcag
{
    /// <summary>The AA minimum for normal-size text.</summary>
    public const double MinimumForText = 4.5;

    public static double Ratio(Color a, Color b)
    {
        var (lighter, darker) = Luminance(a) >= Luminance(b) ? (a, b) : (b, a);
        return (Luminance(lighter) + 0.05) / (Luminance(darker) + 0.05);
    }

    private static double Luminance(Color c) =>
        0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);

    private static double Channel(byte value)
    {
        var v = value / 255.0;
        return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    }

    /// <summary>The colour of a solid brush; fails the test for anything else, so a gradient or a
    /// missing brush cannot slip through a contrast check unmeasured.</summary>
    public static Color SolidColor(Brush? brush, string what)
    {
        var solid = Assert.IsType<SolidColorBrush>(brush, exactMatch: false);
        Assert.True(solid.Opacity >= 1, $"{what} is not opaque");
        return solid.Color;
    }
}
