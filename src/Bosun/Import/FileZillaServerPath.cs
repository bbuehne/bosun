using System.Globalization;
using System.Text;

namespace Bosun.Import;

/// <summary>
/// Decodes the <c>RemoteDir</c> text of a FileZilla site (bs-coy8.1). FileZilla writes a remote
/// directory with <c>CServerPath::GetSafePath()</c>, not as a plain path: <c>"1 0 4 home 2 me"</c> is
/// the Unix path <c>/home/me</c>. Verified against FileZilla 3.72.1 <c>src/engine/serverpath.cpp</c>
/// (<c>GetSafePath</c> / <c>DoSetSafePath</c>) and <c>site_manager.cpp</c> (<c>ReadBookmarkElement</c>
/// calls <c>SetSafePath</c> on the element's text).
/// </summary>
/// <remarks>
/// Format: <c>&lt;type+1&gt; &lt;prefixLength&gt;[ &lt;prefix&gt;]{ &lt;segmentLength&gt; &lt;segment&gt;}</c>,
/// lengths in UTF-16 units (FileZilla on Windows uses 16-bit wide characters), no further quoting.
/// The decoder is stricter than FileZilla's own: anything that is not exactly this shape, or that
/// would need a server-type rule to interpret (a prefix, a non-Unix type, a segment holding '/'),
/// gives null, so a path is never guessed.
/// </remarks>
internal static class FileZillaServerPath
{
    // Types 0 and 1 (stored as type+1, with 0 meaning "default" historically) are the Unix type.
    private const int MaxStoredType = 10;

    /// <summary>The Unix path, <c>/</c> for the root, or null when the text cannot be decoded with certainty.</summary>
    public static string? Decode(string? safePath)
    {
        if (string.IsNullOrEmpty(safePath))
        {
            return null;
        }

        var position = 0;
        if (!TryReadNumber(safePath, ref position, out var storedType) || storedType > MaxStoredType)
        {
            return null;
        }

        if (storedType > 1)
        {
            return null; // Some other server type: its separators and prefix rules are not Unix's.
        }

        if (position >= safePath.Length || safePath[position] != ' ')
        {
            return null;
        }

        position++;
        if (!TryReadNumber(safePath, ref position, out var prefixLength) || prefixLength != 0)
        {
            return null;
        }

        var segments = new List<string>();
        while (position < safePath.Length)
        {
            if (safePath[position] != ' ')
            {
                return null;
            }

            position++;
            if (!TryReadNumber(safePath, ref position, out var segmentLength)
                || segmentLength == 0
                || position >= safePath.Length
                || safePath[position] != ' ')
            {
                return null;
            }

            position++;
            if (segmentLength > safePath.Length - position)
            {
                return null;
            }

            var segment = safePath.Substring(position, segmentLength);
            if (segment.Contains('/') || segment.Any(char.IsControl))
            {
                return null;
            }

            segments.Add(segment);
            position += segmentLength;
        }

        if (segments.Count == 0)
        {
            return "/";
        }

        var path = new StringBuilder();
        foreach (var segment in segments)
        {
            path.Append('/').Append(segment);
        }

        return path.ToString();
    }

    private static bool TryReadNumber(string text, ref int position, out int value)
    {
        var start = position;
        while (position < text.Length && char.IsAsciiDigit(text[position]) && position - start < 6)
        {
            position++;
        }

        if (position == start || (position < text.Length && char.IsAsciiDigit(text[position])))
        {
            value = 0;
            return false;
        }

        value = int.Parse(text.AsSpan(start, position - start), NumberStyles.None, CultureInfo.InvariantCulture);
        return true;
    }
}
