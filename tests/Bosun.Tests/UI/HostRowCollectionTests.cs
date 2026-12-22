using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Bosun.Status;
using Bosun.Tests.UI.Fakes;
using Bosun.UI;

namespace Bosun.Tests.UI;

/// <summary>bs-gc9t: the window's rows are updated in place so a column sort, the selected row and the
/// focus survive a refresh. What matters is which collection operations happen, because the grid's view
/// reacts to those.</summary>
public sealed class HostRowCollectionTests
{
    private static HostRowPresentation Present(string key, string text = "P: is mounted", StatusCategory category = StatusCategory.Healthy) =>
        HostRowPresentation.Create(HostRowFactory.Row(category, key: key, displayName: key, statusText: text));

    private static ObservableCollection<HostRowPresentation> Collection(params HostRowPresentation[] rows) => new(rows);

    private static string[] Keys(ObservableCollection<HostRowPresentation> c) => c.Select(r => r.Row.HostKey).ToArray();

    [Fact]
    public void A_refresh_with_nothing_changed_touches_nothing()
    {
        var target = Collection(Present("a"), Present("b"));
        var events = new List<NotifyCollectionChangedEventArgs>();
        target.CollectionChanged += (_, e) => events.Add(e);

        HostRowCollection.Update(target, [Present("a"), Present("b")]);

        Assert.Empty(events);
    }

    [Fact]
    public void A_row_that_did_not_change_stays_the_same_object_so_its_selection_and_focus_survive()
    {
        var a = Present("a");
        var target = Collection(a, Present("b", "P: is mounted"));

        HostRowCollection.Update(target, [Present("a"), Present("b", "P: is mounted, but the host did not answer its last check")]);

        Assert.Same(a, target[0]);
        Assert.Contains("did not answer", target[1].StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public void A_changed_row_is_replaced_at_its_position_not_removed_and_re_added()
    {
        var target = Collection(Present("a"), Present("b"), Present("c"));
        var events = new List<NotifyCollectionChangedEventArgs>();
        target.CollectionChanged += (_, e) => events.Add(e);

        HostRowCollection.Update(target, [Present("a"), Present("b", "changed"), Present("c")]);

        var change = Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Replace, change.Action);
        Assert.Equal(1, change.NewStartingIndex);
        Assert.Equal(["a", "b", "c"], Keys(target));
    }

    [Fact]
    public void A_removed_host_leaves_and_a_new_host_joins_without_the_others_being_replaced()
    {
        var a = Present("a");
        var c = Present("c");
        var target = Collection(a, Present("b"), c);

        HostRowCollection.Update(target, [Present("a"), Present("c"), Present("d")]);

        Assert.Equal(["a", "c", "d"], Keys(target));
        Assert.Same(a, target[0]);
        Assert.Same(c, target[1]);
    }

    [Fact]
    public void The_order_of_the_incoming_rows_wins_when_hosts_are_reordered()
    {
        var target = Collection(Present("a"), Present("b"), Present("c"));

        HostRowCollection.Update(target, [Present("c"), Present("a"), Present("b")]);

        Assert.Equal(["c", "a", "b"], Keys(target));
    }

    [Fact]
    public void A_reordered_and_changed_row_ends_up_in_the_right_place_with_the_new_content()
    {
        var target = Collection(Present("a"), Present("b"), Present("c"));

        HostRowCollection.Update(target, [Present("c", "new"), Present("a"), Present("b")]);

        Assert.Equal(["c", "a", "b"], Keys(target));
        Assert.Equal("new", target[0].StatusText);
    }

    [Fact]
    public void An_empty_refresh_empties_the_collection_and_a_refresh_into_an_empty_one_fills_it()
    {
        var target = Collection(Present("a"));
        HostRowCollection.Update(target, []);
        Assert.Empty(target);

        HostRowCollection.Update(target, [Present("x"), Present("y")]);
        Assert.Equal(["x", "y"], Keys(target));
    }

    [Fact]
    public void Whatever_the_sequence_of_refreshes_the_collection_matches_the_incoming_rows()
    {
        var random = new Random(12345);
        var target = new ObservableCollection<HostRowPresentation>();
        var universe = new[] { "a", "b", "c", "d", "e", "f" };

        for (var round = 0; round < 200; round++)
        {
            var picked = universe.Where(_ => random.Next(2) == 0).OrderBy(_ => random.Next()).ToArray();
            var incoming = picked.Select(k => Present(k, $"text-{random.Next(3)}")).ToArray();

            HostRowCollection.Update(target, incoming);

            Assert.Equal(picked, Keys(target));
            Assert.All(incoming.Zip(target), pair => Assert.Equal(pair.First, pair.Second));
        }
    }
}
