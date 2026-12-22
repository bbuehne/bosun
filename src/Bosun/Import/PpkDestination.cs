using System.IO;

namespace Bosun.Import;

/// <summary>
/// Suggests where to save a converted key: beside the <c>.ppk</c>, under the same name without its
/// extension, falling back to a suffixed or numbered name when that one is taken. Pure: the caller
/// says which names exist, so it does no file I/O of its own and never touches the <c>.ppk</c>.
/// </summary>
public static class PpkDestination
{
    private const string Suffix = "-openssh";
    private const int MaxAttempts = 99;

    /// <summary>Returns the first free of <c>name</c>, <c>name-openssh</c>, <c>name-openssh-2</c>, ...
    /// <c>name-openssh-99</c> in the <c>.ppk</c>'s folder, or <see langword="null"/> if all are taken
    /// or <paramref name="ppkPath"/> has no file name.</summary>
    /// <param name="ppkPath">Path of the <c>.ppk</c>. The folder is taken from it as written.</param>
    /// <param name="exists">True when a file or folder already occupies a path.</param>
    public static string? Suggest(string ppkPath, Func<string, bool> exists)
    {
        ArgumentNullException.ThrowIfNull(exists);
        if (string.IsNullOrWhiteSpace(ppkPath))
        {
            return null;
        }

        var name = Path.GetFileNameWithoutExtension(ppkPath);
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        var folder = Path.GetDirectoryName(ppkPath) ?? string.Empty;

        // The bare name is the source itself when the .ppk had no extension; the exists check
        // then sends that case to the suffixed names.
        if (!exists(Path.Combine(folder, name)) && !SamePath(Path.Combine(folder, name), ppkPath))
        {
            return Path.Combine(folder, name);
        }

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var candidate = Path.Combine(folder, attempt == 1 ? name + Suffix : $"{name}{Suffix}-{attempt}");
            if (!exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
