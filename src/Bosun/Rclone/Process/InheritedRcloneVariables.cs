using System.Collections;

namespace Bosun.Rclone.Process;

/// <summary>
/// Finds the <c>RCLONE_*</c> environment variables that <c>rclone rcd</c> will inherit from Bosun's
/// own environment without Bosun having set them (bs-947m). rclone reads any <c>RCLONE_&lt;FLAG&gt;</c>
/// variable as that flag, so one of these can change how every drive is mounted (cache mode, config
/// path, timeouts) without the config validator seeing it. The maintainer chose to warn about them,
/// not remove them (bs-947m decision B): the launcher still passes the whole environment on.
/// </summary>
internal static class InheritedRcloneVariables
{
    private const string Prefix = "RCLONE_";

    /// <summary>
    /// The names, sorted, of the variables in <paramref name="environment"/> that start with
    /// <c>RCLONE_</c> (ignoring case, as Windows does) and are not in <paramref name="setByBosun"/>.
    /// Only names are returned: a value can be a secret.
    /// </summary>
    public static IReadOnlyList<string> Find(IDictionary environment, IEnumerable<string> setByBosun)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(setByBosun);

        var own = new HashSet<string>(setByBosun, StringComparer.OrdinalIgnoreCase);
        var names = new List<string>();
        foreach (DictionaryEntry entry in environment)
        {
            if (entry.Key is string name
                && name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
                && !own.Contains(name))
            {
                names.Add(name);
            }
        }

        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names;
    }
}
