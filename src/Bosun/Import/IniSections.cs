using System.IO;

namespace Bosun.Import;

/// <summary>One <c>[section]</c> of an ini file with only the keys the caller asked to keep.</summary>
internal sealed class IniSection(string name)
{
    public string Name { get; } = name;

    public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// A small ini reader for <c>WinSCP.ini</c> and <c>rclone.conf</c> (bs-coy8.1). It keeps only the
/// values whose key the caller names, so a saved password or key never gets into memory here: every
/// other line is dropped as it is read. Lenient by design: a line it cannot make sense of is ignored,
/// and the caller decides what an unrecognisable file means (no sections).
/// </summary>
internal static class IniSections
{
    private const int MaxSections = 20000;

    /// <param name="separators">The characters that end a key: <c>=</c> for WinSCP.ini; rclone's parser
    /// (goconfig) accepts <c>=</c> and <c>:</c>, whichever comes first.</param>
    /// <param name="sectionWanted">Sections to keep; others are skipped without reading their lines.</param>
    /// <param name="keysWanted">Keys to keep, compared ignoring case.</param>
    /// <param name="stripBackticks">rclone's parser lets a value be wrapped in backticks.</param>
    /// <returns>The kept sections in file order (a section that appears twice is merged), and whether
    /// the cap on sections was hit.</returns>
    public static (List<IniSection> Sections, bool Truncated, bool AnySection) Parse(
        string text,
        string separators,
        Func<string, bool> sectionWanted,
        ISet<string> keysWanted,
        bool stripBackticks)
    {
        var sections = new List<IniSection>();
        var byName = new Dictionary<string, IniSection>(StringComparer.Ordinal);
        IniSection? current = null;
        var anySection = false;
        var truncated = false;
        var separatorChars = separators.ToCharArray();

        using var reader = new StringReader(text);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            var line = rawLine.Trim().TrimStart('\uFEFF');
            if (line.Length == 0 || line[0] is '#' or ';')
            {
                continue;
            }

            if (line[0] == '[' && line[^1] == ']')
            {
                anySection = true;
                var name = line[1..^1].Trim();
                current = null;
                if (sectionWanted(name))
                {
                    if (!byName.TryGetValue(name, out current))
                    {
                        if (sections.Count >= MaxSections)
                        {
                            truncated = true;
                            continue;
                        }

                        current = new IniSection(name);
                        byName[name] = current;
                        sections.Add(current);
                    }
                }

                continue;
            }

            if (current is null)
            {
                continue;
            }

            var split = line.IndexOfAny(separatorChars);
            if (split <= 0)
            {
                continue;
            }

            var key = line[..split].Trim();
            if (!keysWanted.Contains(key))
            {
                continue;
            }

            var value = line[(split + 1)..].Trim();
            if (stripBackticks && value.Length >= 2 && value[0] == '`' && value[^1] == '`')
            {
                value = value[1..^1];
            }

            current.Values[key] = value;
        }

        return (sections, truncated, anySection);
    }
}
