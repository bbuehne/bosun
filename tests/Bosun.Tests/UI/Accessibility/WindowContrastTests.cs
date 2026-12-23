using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Bosun.UI;
using Bosun.UI.Banner;

namespace Bosun.Tests.UI.Accessibility;

/// <summary>
/// Colours stay readable (bs-4shq): text is never set without the background it was chosen for, every
/// colour pair measures at least WCAG AA (4.5:1), and a high-contrast theme replaces every hard-coded
/// colour with the theme's own.
/// </summary>
/// <remarks>
/// What is measured is what WPF resolves on the laid-out windows, not the XAML text. The high-contrast
/// switch itself (<c>SystemParameters.HighContrast</c>) cannot be turned on from a test without changing
/// the user's real Windows theme, which no test may do; the structural test below proves that every
/// hard-coded colour is guarded by it instead, and docs/OPERATIONS.md has the manual check.
/// </remarks>
public sealed class WindowContrastTests
{
    private static readonly Color Window = Colors.White;

    private static bool HighContrastIsOn => SystemParameters.HighContrast;

    // ---- the shared text styles ----------------------------------------------------------------------

    // The dictionary as a window merges it. Loading it on its own needs the application's pack:// scheme,
    // which only exists once WPF has loaded a component, as constructing any window does.
    private static ResourceDictionary SharedStyles() =>
        TestWindows.NewKeyPrompt().Resources.MergedDictionaries.Single(d => d.Contains("ErrorTextStyle"));

    [Theory]
    [InlineData("ErrorTextStyle")]
    [InlineData("HintTextStyle")]
    [InlineData("NoticeTextStyle")]
    public void TextStyles_AreReadableOnTheWindow(string key)
    {
        if (HighContrastIsOn) { return; }

        StaWpf.Run(() =>
        {
            var text = ResolvedTextBlock((Style)SharedStyles()[key]);

            var ratio = Wcag.Ratio(Wcag.SolidColor(text.Foreground, "Foreground"), Window);
            Assert.True(ratio >= Wcag.MinimumForText, $"{key}: {ratio:0.00}:1 on white");
        });
    }

    [Fact]
    public void NoticeBox_IsReadableOnItsOwnBackground()
    {
        if (HighContrastIsOn) { return; }

        StaWpf.Run(() =>
        {
            var text = ResolvedTextBlock((Style)SharedStyles()["NoticeBoxStyle"]);

            var ratio = Wcag.Ratio(Wcag.SolidColor(text.Foreground, "Foreground"), Wcag.SolidColor(text.Background, "Background"));
            Assert.True(ratio >= Wcag.MinimumForText, $"notice on its box: {ratio:0.00}:1");
        });
    }

    [Fact]
    public void ReadOnlyDisplayBox_SetsItsTextColourWithItsBackground()
    {
        if (HighContrastIsOn) { return; }

        StaWpf.Run(() =>
        {
            var box = new TextBox { Style = (Style)SharedStyles()["ReadOnlyDisplayBoxStyle"] };
            box.BeginInit();
            box.EndInit();
            box.ApplyTemplate();

            var ratio = Wcag.Ratio(Wcag.SolidColor(box.Foreground, "Foreground"), Wcag.SolidColor(box.Background, "Background"));
            Assert.True(ratio >= Wcag.MinimumForText, $"{ratio:0.00}:1");
        });
    }

    private static TextBlock ResolvedTextBlock(Style style)
    {
        var text = new TextBlock { Style = style };
        text.BeginInit();
        text.EndInit();
        text.Measure(new Size(100, 100));
        AutomationAudit.Layout(new Window { Content = text }, 100, 100);
        return text;
    }

    // ---- the main window -----------------------------------------------------------------------------

    [Fact]
    public void HostRows_PairEveryTintWithATextColourThatReadsOnIt()
    {
        if (HighContrastIsOn) { return; }

        StaWpf.Run(() =>
        {
            var window = TestWindows.MainWindowWithHostsAndBanner();
            AutomationAudit.Layout(window);

            var rows = RowsOf(window);
            Assert.Equal(4, rows.Count);
            foreach (var (row, stateText) in rows)
            {
                var item = (HostRowPresentation)row.Item;
                var background = row.Background is SolidColorBrush { Color.A: > 0 } tint ? tint.Color : Window;
                var foreground = Wcag.SolidColor(stateText.Foreground, $"{item.StateLabel} State text");

                var ratio = Wcag.Ratio(foreground, background);
                Assert.True(ratio >= Wcag.MinimumForText, $"{item.StateLabel} ({item.Tone}): State text {ratio:0.00}:1");

                if (item.Tone is HostRowTone.Warning or HostRowTone.Error)
                {
                    Assert.IsType<SolidColorBrush>(row.Background);

                    // Set by the style, not left to whatever the row inherits: the tint and its text colour travel together.
                    var source = DependencyPropertyHelper.GetValueSource(row, Control.ForegroundProperty).BaseValueSource;
                    Assert.True(source is BaseValueSource.StyleTrigger or BaseValueSource.Style or BaseValueSource.Local,
                        $"{item.Tone} row text colour comes from {source}, not from the row's style");
                    var rowRatio = Wcag.Ratio(Wcag.SolidColor(row.Foreground, "row Foreground"), background);
                    Assert.True(rowRatio >= Wcag.MinimumForText, $"{item.Tone} row text {rowRatio:0.00}:1");
                }
            }

            window.Close();
        });
    }

    [Fact]
    public void ASelectedRow_DoesNotKeepItsToneColourOnTheSelectionColour()
    {
        if (HighContrastIsOn) { return; }

        StaWpf.Run(() =>
        {
            var window = TestWindows.MainWindowWithHostsAndBanner();
            AutomationAudit.Layout(window);
            var before = RowsOf(window);
            var tone = before.Select(r => ((SolidColorBrush)r.State.Foreground).Color).Distinct().ToList();

            window.HostsGrid.SelectedIndex = 0;
            AutomationAudit.Layout(window);

            var selected = RowsOf(window).Single(r => r.Row.IsSelected);
            var source = DependencyPropertyHelper.GetValueSource(selected.State, TextBlock.ForegroundProperty);
            Assert.NotEqual(BaseValueSource.StyleTrigger, source.BaseValueSource);
            Assert.True(tone.Count > 1, "the rows should have shown more than one tone colour before one was selected");

            window.Close();
        });
    }

    private static List<(DataGridRow Row, TextBlock State)> RowsOf(MainWindow window)
    {
        var result = new List<(DataGridRow, TextBlock)>();
        foreach (var row in AutomationAudit.Descendants(window.HostsGrid).OfType<DataGridRow>())
        {
            var state = AutomationAudit.Descendants(row).OfType<TextBlock>()
                .First(t => t.Text.Length > 0 && ((HostRowPresentation)row.Item).StateDisplay == t.Text);
            result.Add((row, state));
        }

        return result;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HealthBanner_PairsItsBackgroundWithItsTextColour(bool faulted)
    {
        if (HighContrastIsOn) { return; }

        StaWpf.Run(() =>
        {
            var window = TestWindows.MainWindowWithBanner(faulted);
            AutomationAudit.Layout(window);

            var background = Wcag.SolidColor(window.HealthBanner.Background, "banner Background");
            var foreground = Wcag.SolidColor(System.Windows.Documents.TextElement.GetForeground(window.HealthBanner), "banner text");

            var ratio = Wcag.Ratio(foreground, background);
            Assert.True(ratio >= Wcag.MinimumForText, $"banner ({(faulted ? "faulted" : "degraded")}): {ratio:0.00}:1");

            // The smaller "since" line is drawn at 0.75 opacity: measure it blended.
            var since = Blend(foreground, background, 0.75);
            Assert.True(Wcag.Ratio(since, background) >= Wcag.MinimumForText, "the 'since' line at 0.75 opacity");

            window.Close();
        });
    }

    private static Color Blend(Color top, Color under, double opacity) => Color.FromRgb(
        (byte)Math.Round(top.R * opacity + under.R * (1 - opacity)),
        (byte)Math.Round(top.G * opacity + under.G * (1 - opacity)),
        (byte)Math.Round(top.B * opacity + under.B * (1 - opacity)));

    // ---- no colour without a guard -------------------------------------------------------------------

    [Fact]
    public void NoWindowHardCodesATextColourOnAnElement()
    {
        StaWpf.Run(() =>
        {
            var offenders = new List<string>();
            foreach (var window in TestWindows.EveryWindow())
            {
                AutomationAudit.Layout(window);
                foreach (var element in AutomationAudit.Descendants(window).OfType<FrameworkElement>()
                    .Where(e => !AutomationAudit.IsPartOfAnotherControl(e)))
                {
                    var properties = element switch
                    {
                        TextBlock => new[] { TextBlock.ForegroundProperty, TextBlock.BackgroundProperty },
                        Control => new[] { Control.ForegroundProperty, Control.BackgroundProperty },
                        _ => [],
                    };
                    foreach (var property in properties)
                    {
                        var source = DependencyPropertyHelper.GetValueSource(element, property);
                        if (source.BaseValueSource == BaseValueSource.Local && !source.IsExpression && element.GetValue(property) is Brush)
                        {
                            offenders.Add($"{window.GetType().Name}: {element.GetType().Name} \"{element.Name}\" sets {property.Name} directly");
                        }
                    }
                }

                window.Close();
            }

            Assert.True(offenders.Count == 0, string.Join(Environment.NewLine, offenders));
        });
    }

    [Fact]
    public void EveryHardCodedColourInTheStylesIsGuardedByTheHighContrastSwitch()
    {
        StaWpf.Run(() =>
        {
            var problems = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var window in TestWindows.EveryWindow())
            {
                foreach (var (key, style) in StylesOf(window.Resources))
                {
                    // The shared dictionary is merged into every window; one report is enough.
                    foreach (var problem in HighContrastGuards.Problems(key, style))
                    {
                        problems.Add(problem);
                    }
                }

                window.Close();
            }

            Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        });
    }

    private static IEnumerable<(string Key, Style Style)> StylesOf(ResourceDictionary dictionary)
    {
        foreach (var entry in dictionary.Keys)
        {
            if (dictionary[entry] is Style style)
            {
                yield return (entry.ToString() ?? "(unnamed)", style);
            }
        }

        foreach (var merged in dictionary.MergedDictionaries)
        {
            foreach (var inner in StylesOf(merged))
            {
                yield return inner;
            }
        }
    }

    [Fact]
    public void TheGuardCheck_ReportsAColourThatIgnoresHighContrast()
    {
        // The check must be able to fail, or a green run above proves nothing.
        StaWpf.Run(() =>
        {
            var style = new Style(typeof(TextBlock));
            style.Setters.Add(new Setter(TextBlock.ForegroundProperty, Brushes.Firebrick));

            var problems = HighContrastGuards.Problems("test", style).ToList();

            Assert.Single(problems);
        });
    }

    [Fact]
    public void TheHighContrastBinding_ReadsTheSystemSetting()
    {
        // The XAML's own binding, attached to a probe: if its path were wrong, a window would never leave
        // its normal colours however Windows is set.
        StaWpf.Run(() =>
        {
            var style = (Style)SharedStyles()["ErrorTextStyle"];
            var trigger = Assert.IsType<DataTrigger>(Assert.Single(style.Triggers));
            var probe = new FrameworkElement();
            var property = DependencyProperty.RegisterAttached("Probe", typeof(object), typeof(WindowContrastTests));
            var binding = Assert.IsType<Binding>(trigger.Binding);
            BindingOperations.SetBinding(probe, property, binding);
            AutomationAudit.Layout(new Window { Content = probe }, 10, 10);

            Assert.Equal(BindingStatus.Active, BindingOperations.GetBindingExpression(probe, property)!.Status);
            Assert.Equal(SystemParameters.HighContrast, probe.GetValue(property));
        });
    }
}
