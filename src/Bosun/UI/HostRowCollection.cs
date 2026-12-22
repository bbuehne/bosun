using System.Collections.ObjectModel;

namespace Bosun.UI;

/// <summary>
/// Brings the window grid's rows up to date in place (bs-gc9t). The grid used to be handed a brand-new list
/// every two seconds; a new <c>ItemsSource</c> is a new collection view, so the user's column sort, the
/// selected row and the keyboard focus were all thrown away on every refresh. Keeping one collection for the
/// life of the window and changing only what differs keeps the view, and with it the sort, and a row that did
/// not change is not touched at all, so its selection and focus survive.
/// </summary>
public static class HostRowCollection
{
    /// <summary>
    /// Makes <paramref name="target"/> hold exactly <paramref name="incoming"/>, in that order, by the host
    /// key: rows that disappeared are removed, new ones inserted, a row whose content changed is replaced at
    /// its position, an unchanged row is left alone.
    /// </summary>
    public static void Update(ObservableCollection<HostRowPresentation> target, IReadOnlyList<HostRowPresentation> incoming)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(incoming);

        var wanted = new HashSet<string>(incoming.Select(r => r.Row.HostKey), StringComparer.Ordinal);
        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(target[i].Row.HostKey))
            {
                target.RemoveAt(i);
            }
        }

        for (var i = 0; i < incoming.Count; i++)
        {
            var row = incoming[i];
            if (i < target.Count && target[i].Row.HostKey == row.Row.HostKey)
            {
                if (!target[i].Equals(row))
                {
                    target[i] = row;
                }

                continue;
            }

            var existing = IndexOfKey(target, row.Row.HostKey, from: i + 1);
            if (existing < 0)
            {
                target.Insert(i, row);
                continue;
            }

            target.Move(existing, i);
            if (!target[i].Equals(row))
            {
                target[i] = row;
            }
        }
    }

    private static int IndexOfKey(ObservableCollection<HostRowPresentation> target, string hostKey, int from)
    {
        for (var i = from; i < target.Count; i++)
        {
            if (target[i].Row.HostKey == hostKey)
            {
                return i;
            }
        }

        return -1;
    }
}
