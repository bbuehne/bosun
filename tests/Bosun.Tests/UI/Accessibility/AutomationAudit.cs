using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Bosun.Tests.UI.Accessibility;

/// <summary>
/// Walks a laid-out window the way a screen reader does and lists every control a person can operate
/// whose automation peer would announce nothing useful (bs-4shq).
/// </summary>
internal static class AutomationAudit
{
    /// <summary>Gives the window a size and lays it out, without showing it, so templates and item
    /// containers exist. Bindings and item generation are queued on the dispatcher, which is never run
    /// for real here; its queue is drained between layouts instead.</summary>
    public static void Layout(Window window, double width = 900, double height = 700)
    {
        for (var pass = 0; pass < 3; pass++)
        {
            LayoutOnce(window, width, height);
            DrainDispatcherQueue();
            ResolveBindings(window);
        }

        LayoutOnce(window, width, height);
    }

    // A window that is never shown never raises Loaded, which is when a binding to another element by name
    // (an element's LabeledBy, its HelpText) first finds its source. Asking each binding to read its source
    // now does what showing the window would, and fails nothing that showing it would not.
    private static void ResolveBindings(Window window)
    {
        foreach (var element in Descendants(window))
        {
            var local = element.GetLocalValueEnumerator();
            while (local.MoveNext())
            {
                if (local.Current.Value is System.Windows.Data.BindingExpressionBase expression)
                {
                    expression.UpdateTarget();
                }
            }
        }
    }

    private static void DrainDispatcherQueue()
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }

    private static void LayoutOnce(Window window, double width, double height)
    {
        // A window that has no handle does not lay its content out, so the content is laid out directly.
        window.ApplyTemplate();
        if (window.Content is FrameworkElement content)
        {
            content.Measure(new Size(width, height));
            content.Arrange(new Rect(0, 0, width, height));
            content.UpdateLayout();
        }
    }

    /// <summary>One line per problem; empty when every operable control and every row has a name.</summary>
    public static List<string> Problems(Window window)
    {
        var problems = new List<string>();

        // A control's LabeledBy points at its label through the label's automation peer, which exists once
        // something has walked the tree. A screen reader walks it before it speaks; do the same first.
        foreach (var element in Descendants(window).OfType<UIElement>())
        {
            UIElementAutomationPeer.CreatePeerForElement(element);
        }

        foreach (var element in Descendants(window).OfType<FrameworkElement>())
        {
            if (!IsOperable(element) || IsPartOfAnotherControl(element))
            {
                continue;
            }

            var peer = UIElementAutomationPeer.CreatePeerForElement(element);
            if (peer is null)
            {
                problems.Add($"{Describe(element)}: no automation peer");
                continue;
            }

            var name = NameOf(peer);
            if (string.IsNullOrWhiteSpace(name))
            {
                problems.Add($"{Describe(element)}: no accessible name");
            }

            if (peer is ItemsControlAutomationPeer itemsPeer)
            {
                foreach (var item in (itemsPeer.GetChildren() ?? []).OfType<ItemAutomationPeer>())
                {
                    var itemName = NameOf(item);
                    if (string.IsNullOrWhiteSpace(itemName))
                    {
                        problems.Add($"{Describe(element)}: a row has no accessible name");
                    }
                    else if (LooksLikeATypeName(itemName))
                    {
                        problems.Add($"{Describe(element)}: a row is named \"{itemName}\", which is a type name, not words");
                    }
                }
            }
        }

        return problems;
    }

    /// <summary>The name a screen reader would speak: the peer's own, or that of the element it is
    /// labelled by.</summary>
    public static string NameOf(AutomationPeer peer)
    {
        var name = peer.GetName();
        if (!string.IsNullOrWhiteSpace(name))
        {
            return name;
        }

        return peer.GetLabeledBy()?.GetName() ?? string.Empty;
    }

    public static bool IsOperable(FrameworkElement element) =>
        element is ButtonBase or TextBoxBase or Selector or RangeBase or MenuItem or DataGrid
        && element is not ScrollBar && element is not Thumb;

    // An element made by a control's own template (a combo box's drop-down toggle, a scroll viewer's bars) is
    // named by the control that owns it. One made from a data template (a swatch, a repair button) has the
    // content presenter as its templated parent, is the app's own, and is checked. A column header is made by
    // its presenter's code, not a template, and is named by the column.
    public static bool IsPartOfAnotherControl(FrameworkElement element)
    {
        if (element.TemplatedParent is not null and not ContentPresenter)
        {
            return true;
        }

        for (var parent = VisualTreeHelper.GetParent(element); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is GridViewHeaderRowPresenter or DataGridColumnHeadersPresenter)
            {
                return true;
            }
        }

        return false;
    }

    private static bool LooksLikeATypeName(string name) =>
        name.Contains("Bosun.", StringComparison.Ordinal)
        || name.Contains(" { ", StringComparison.Ordinal)
        || name.StartsWith("System.", StringComparison.Ordinal)
        || name.StartsWith("MS.Internal", StringComparison.Ordinal);

    private static string Describe(FrameworkElement element) =>
        string.IsNullOrEmpty(element.Name) ? element.GetType().Name : $"{element.GetType().Name} \"{element.Name}\"";

    /// <summary>The visual tree, plus the logical children a closed popup keeps out of it.</summary>
    public static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        var seen = new HashSet<DependencyObject>();
        var pending = new Stack<DependencyObject>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (!seen.Add(current))
            {
                continue;
            }

            yield return current;

            if (current is Visual or System.Windows.Media.Media3D.Visual3D)
            {
                for (var i = 0; i < VisualTreeHelper.GetChildrenCount(current); i++)
                {
                    pending.Push(VisualTreeHelper.GetChild(current, i));
                }
            }

            foreach (var child in LogicalTreeHelper.GetChildren(current).OfType<DependencyObject>())
            {
                pending.Push(child);
            }
        }
    }
}
