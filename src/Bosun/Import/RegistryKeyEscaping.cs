using System.Text;

namespace Bosun.Import;

/// <summary>
/// Undoes PuTTY's registry-key escaping, which WinSCP reuses for its own session names and string
/// values (bs-coy8.1). Verified against upstream <c>escape_registry_key</c> /
/// <c>unescape_registry_key</c> (putty/windows/utils, as carried in WinSCP's source) and WinSCP's
/// <c>UnMungeStr</c> in <c>HierarchicalStorage.cpp</c>: a space, backslash, '*', '?', '%', a control
/// character, anything above '~', and a leading '.' are written as <c>%XX</c> (bytes, upper-case hex).
/// WinSCP additionally prefixes the UTF-8 bytes of a non-ASCII name with a byte order mark.
/// </summary>
internal static class RegistryKeyEscaping
{
    private static readonly byte[] Bom = [0xEF, 0xBB, 0xBF];

    /// <summary>The text behind an escaped key name or value. A malformed escape (a '%' not followed by
    /// two hex digits) is kept as written, as upstream does not reject it either. A name with the byte
    /// order mark is UTF-8; one without is UTF-8 when it is valid UTF-8 and Latin-1 otherwise (WinSCP
    /// and PuTTY use the machine's ANSI code page there, which .NET cannot name without a code page
    /// provider; only characters above 0x7F can differ, and only in a label).</summary>
    public static string Unescape(string escaped)
    {
        var bytes = new List<byte>(escaped.Length);
        for (var i = 0; i < escaped.Length; i++)
        {
            var ch = escaped[i];
            if (ch == '%' && i + 2 < escaped.Length && IsHex(escaped[i + 1]) && IsHex(escaped[i + 2]))
            {
                bytes.Add((byte)((HexValue(escaped[i + 1]) << 4) | HexValue(escaped[i + 2])));
                i += 2;
            }
            else if (ch < 0x80)
            {
                bytes.Add((byte)ch);
            }
            else
            {
                bytes.AddRange(Encoding.UTF8.GetBytes(ch.ToString()));
            }
        }

        var array = bytes.ToArray();
        if (array.Length >= 3 && array.AsSpan(0, 3).SequenceEqual(Bom))
        {
            return Encoding.UTF8.GetString(array, 3, array.Length - 3);
        }

        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(array);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(array);
        }
    }

    private static bool IsHex(char c) => char.IsAsciiHexDigit(c);

    private static int HexValue(char c) => Convert.ToInt32(c.ToString(), 16);
}
