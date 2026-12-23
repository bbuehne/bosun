using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Bosun.UI;

namespace Bosun.Tests.UI.Accessibility;

/// <summary>
/// Every window loads, lays out, and offers a screen reader a name for each control a person can
/// operate and for each row of a list (bs-4shq). A control added later without a name fails here.
/// </summary>
/// <remarks>
/// Safe by construction: each test builds its window on a thread of its own (<see cref="StaWpf"/>) and
/// never shows it, so no handle exists and nothing reaches the screen. The controllers get fakes
/// (<see cref="TestWindows"/>): no file, registry, process, drive or <c>hosts.toml</c> is touched. The
/// windows' colour rules are in <see cref="WindowContrastTests"/>.
/// </remarks>
public sealed class WindowAccessibilityTests
{
    private static void AssertEveryControlIsNamed(Func<Window> build)
    {
        StaWpf.Run(() =>
        {
            var window = build();
            try
            {
                AutomationAudit.Layout(window);
                var problems = AutomationAudit.Problems(window);
                Assert.True(problems.Count == 0, window.GetType().Name + ":" + Environment.NewLine + string.Join(Environment.NewLine, problems));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void MainWindow_WithHostsAndAnExpandedBanner_NamesEveryControlAndRow() =>
        AssertEveryControlIsNamed(TestWindows.MainWindowWithHostsAndBanner);

    [Fact]
    public void MainWindow_WithNoHosts_NamesEveryControl() =>
        AssertEveryControlIsNamed(TestWindows.MainWindowWithNoHosts);

    [Fact]
    public void HostEditor_ForANewHost_NamesEveryControl() =>
        AssertEveryControlIsNamed(() => TestWindows.NewHostEditor());

    [Fact]
    public void HostEditor_ForAnImportedHost_NamesEveryControl() =>
        AssertEveryControlIsNamed(() => TestWindows.NewHostEditor(notice: "Imported from PuTTY. The key was not converted."));

    [Fact]
    public void HostEditor_ForAnExistingHost_NamesEveryControl() =>
        AssertEveryControlIsNamed(TestWindows.ExistingHostEditor);

    [Fact]
    public void ImportWindow_WithRows_NamesEveryControlAndRow() =>
        AssertEveryControlIsNamed(TestWindows.NewImportWindow);

    [Fact]
    public void HostKeyPrompt_NamesEveryControl() =>
        AssertEveryControlIsNamed(TestWindows.NewKeyPrompt);

    [Fact]
    public void TheAudit_ReportsAControlThatHasNoName()
    {
        // The audit itself must be able to fail, or a green run above proves nothing.
        StaWpf.Run(() =>
        {
            var window = new Window { Content = new StackPanel { Children = { new TextBox(), new Button() } } };
            AutomationAudit.Layout(window, 300, 300);

            var problems = AutomationAudit.Problems(window);

            Assert.Equal(2, problems.Count);
            Assert.All(problems, p => Assert.Contains("no accessible name", p));
            window.Close();
        });
    }

    // ---- messages ------------------------------------------------------------------------------------

    [Fact]
    public void HostEditor_AFieldError_IsTiedToItsFieldAndAnnounced()
    {
        StaWpf.Run(() =>
        {
            var window = TestWindows.NewHostEditor();
            AutomationAudit.Layout(window);
            window.HostnameTextBox.Text = string.Empty;

            window.SaveButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            AutomationAudit.Layout(window);

            Assert.Equal(Visibility.Visible, window.HostnameError.Visibility);
            Assert.False(string.IsNullOrWhiteSpace(window.HostnameError.Text));
            var peer = UIElementAutomationPeer.CreatePeerForElement(window.HostnameTextBox);
            Assert.Equal(window.HostnameError.Text, peer.GetHelpText());
            Assert.Equal(AutomationLiveSetting.Assertive, AutomationProperties.GetLiveSetting(window.HostnameError));
            Assert.Equal(AutomationLiveSetting.Assertive, AutomationProperties.GetLiveSetting(window.ErrorSummaryTextBlock));
            window.Close();
        });
    }

    [Fact]
    public void HostEditor_EveryFieldErrorBlock_IsALiveRegionTiedToAField()
    {
        StaWpf.Run(() =>
        {
            var window = TestWindows.NewHostEditor();
            AutomationAudit.Layout(window);
            var errorBlocks = AutomationAudit.Descendants(window).OfType<TextBlock>()
                .Where(t => t.Name.EndsWith("Error", StringComparison.Ordinal))
                .ToList();

            Assert.NotEmpty(errorBlocks);
            foreach (var block in errorBlocks)
            {
                Assert.Equal(AutomationLiveSetting.Assertive, AutomationProperties.GetLiveSetting(block));
                var field = AutomationAudit.Descendants(window).OfType<FrameworkElement>()
                    .SingleOrDefault(e => e is Control && block.Name == e.Name.Replace("TextBox", "").Replace("ComboBox", "") + "Error");
                Assert.True(field is not null, $"{block.Name} belongs to no field");
                var binding = System.Windows.Data.BindingOperations.GetBinding(field!, AutomationProperties.HelpTextProperty);
                Assert.True(binding?.ElementName == block.Name, $"{field!.Name} does not carry {block.Name} as its HelpText");
            }

            window.Close();
        });
    }

    [Fact]
    public void KeyPrompt_AnErrorIsTiedToTheFieldAndAnnounced()
    {
        StaWpf.Run(() =>
        {
            var (controller, _) = TestWindows.EditorParts(Bosun.Tests.UI.HostEditor.Fakes.ImportRig.Host("nas", "nas.example.test", "alice"));
            var window = new HostKeyPromptWindow(controller);
            AutomationAudit.Layout(window);

            window.KeyTextBox.Text = "nas";
            AutomationAudit.Layout(window);

            Assert.Equal(Visibility.Visible, window.ErrorTextBlock.Visibility);
            var peer = UIElementAutomationPeer.CreatePeerForElement(window.KeyTextBox);
            Assert.Equal(window.ErrorTextBlock.Text, peer.GetHelpText());
            Assert.Equal(AutomationLiveSetting.Assertive, AutomationProperties.GetLiveSetting(window.ErrorTextBlock));
            window.Close();
        });
    }

    [Fact]
    public void ImportWindow_TheStatusLineIsALiveRegion_AndTheBusyBarIsNamedByIt()
    {
        StaWpf.Run(() =>
        {
            var window = TestWindows.NewImportWindow();
            AutomationAudit.Layout(window);

            Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(window.StatusTextBlock));
            Assert.Same(window.StatusTextBlock, AutomationProperties.GetLabeledBy(window.BusyBar));
            window.Close();
        });
    }
}
