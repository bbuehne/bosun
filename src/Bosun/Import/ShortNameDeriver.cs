using System.Text;

namespace Bosun.Import;

/// <summary>
/// Derives a new host's short name (the TOML key, ADR-013) from the name the user knows the connection
/// by in the tool it was imported from (bs-ww9.9, generalised in bs-coy8.3): "Home Server" becomes
/// "home-server", because that is usually what the host's ssh-config alias is called too.
/// </summary>
/// <remarks>
/// Pure and deliberately separate from the window: it sees only a name, never a path, and is
/// unit-tested directly. Before bs-coy8.3 this took a Bitvise profile's file name and stripped its
/// extension; the caller now passes the label (for Bitvise, the file name without its extension), so a
/// dot inside a name ("web.example") is kept as a separator instead of being read as an extension.
/// </remarks>
public static class ShortNameDeriver
{
    private const string Fallback = "imported-host";

    /// <summary>Lowercases <paramref name="label"/> and replaces every run of characters that are not
    /// ASCII letters or digits with a single hyphen, trimming leading and trailing hyphens. Falls back
    /// to <c>imported-host</c> if nothing survives. Only has to be a reasonable starting point, not a
    /// guaranteed-unique key: <c>HostKeyPromptWindow</c> still lets the user rename it and rejects it
    /// if it collides with an existing host.</summary>
    public static string Derive(string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);

        var cleaned = new StringBuilder(label.Length);
        var lastWasSeparator = true; // suppresses a leading hyphen

        foreach (var ch in label)
        {
            if (ch < 128 && char.IsLetterOrDigit(ch))
            {
                cleaned.Append(char.ToLowerInvariant(ch));
                lastWasSeparator = false;
            }
            else if (!lastWasSeparator)
            {
                cleaned.Append('-');
                lastWasSeparator = true;
            }
        }

        var result = cleaned.ToString().Trim('-');
        return result.Length > 0 ? result : Fallback;
    }
}
