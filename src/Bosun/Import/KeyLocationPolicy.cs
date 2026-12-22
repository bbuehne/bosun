using System.IO;
using Bosun.Configuration;

namespace Bosun.Import;

/// <summary>
/// Where a key file may be read from and where a converted key may be written (bs-coy8.3). Pure: the
/// current configuration, the drive-type check and the "does this path exist" check are all injected, so
/// the rule is unit-tested without a disk and without a mapped drive.
/// </summary>
/// <remarks>
/// <para>
/// <b>The rule.</b> A key must live on this PC's own disk: not on a UNC or device path, not on a network
/// drive, and not on a drive letter that a configured host mounts. A key needed to make a mount cannot
/// live on a drive that mount provides, and looking at a drive whose host is unreachable can hang the
/// caller. The last test is <see cref="ConfigValidator"/>'s own (<c>identity-file-on-mounted-drive</c>),
/// reused rather than copied, so the two cannot drift. Save would refuse such a key anyway; refusing it
/// here, before a private key is written to the wrong place, is the point.
/// </para>
/// <para>
/// This is enforced here and not only in the save dialog: the dialog is a convenience, and a rule that
/// guards where a private key is written belongs where a test can pin it.
/// </para>
/// </remarks>
public sealed class KeyLocationPolicy(
    Func<BosunConfig> currentConfig,
    Func<char, bool> isNetworkDrive,
    Func<string, bool> pathExists,
    string userProfileDirectory,
    string? fallbackFolder)
{
    /// <summary>Why a key file may not be read from, or written to, <paramref name="path"/>, as a
    /// sentence for the user; null when the place is fine. Looks at the path text only.</summary>
    public string? LocationProblem(string path)
    {
        var expanded = ConfigValidator.ExpandHome(path);
        if (ConfigValidator.IsUncOrDevicePath(expanded))
        {
            return "That is a network or device path. A key file has to be on this PC's own disk.";
        }

        if (expanded.Length >= 2 && char.IsAsciiLetter(expanded[0]) && expanded[1] == ':')
        {
            var letter = char.ToUpperInvariant(expanded[0]);
            var mounted = ConfigValidator.MountedDriveLetters(currentConfig().Hosts);
            if (ConfigValidator.IsOnMountedDrive(expanded, mounted))
            {
                return $"Drive {letter}: is a drive that one of your hosts mounts, and a key needed to make a mount cannot be kept on it. Choose a folder on this PC's own disk.";
            }

            if (isNetworkDrive(letter))
            {
                return $"Drive {letter}: is a network drive. A key file has to be on this PC's own disk.";
            }
        }

        return null;
    }

    /// <summary>Why <paramref name="path"/> cannot be the new key file, or null when it can: the place
    /// rule, then that it is a full path Bosun can put in a host's key setting, then that nothing is
    /// there already (a converted key never replaces a file).</summary>
    public string? DestinationProblem(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "No file name was chosen.";
        }

        var expanded = ConfigValidator.ExpandHome(path.Trim());
        if (LocationProblem(expanded) is { } place)
        {
            return place;
        }

        if (!Path.IsPathFullyQualified(expanded) || string.IsNullOrEmpty(Path.GetFileName(expanded)))
        {
            return "Choose a full file path, such as C:\\Users\\you\\keys\\mykey.";
        }

        // The path becomes the host's key setting, which the save check rejects for these characters.
        if (ConfigValidator.HasUnsafeIdentityFileCharacters(expanded))
        {
            return "That name has a character Bosun cannot use in a key path (a double quote, %, !, $, or a backslash at the end). Choose another name.";
        }

        if (pathExists(expanded))
        {
            return "A file or folder with that name already exists. Choose another name; Bosun never replaces a file.";
        }

        return null;
    }

    /// <summary>Where to offer to save the converted copy of <paramref name="ppkPath"/>: beside it, under
    /// <see cref="PpkDestination"/>'s name, unless that place breaks the rule or is the user's
    /// <c>~/.ssh</c> folder (which Bosun does not write into by default). Then a folder under the user's
    /// profile instead. Null when neither works; the user then names a place.</summary>
    public string? SuggestDestination(string ppkPath)
    {
        var beside = PpkDestination.Suggest(ppkPath, pathExists);
        if (beside is not null && !IsInSshFolder(beside) && DestinationProblem(beside) is null)
        {
            return beside;
        }

        if (string.IsNullOrWhiteSpace(fallbackFolder))
        {
            return null;
        }

        var name = Path.GetFileName(ppkPath);
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        var inFallback = PpkDestination.Suggest(Path.Combine(fallbackFolder, name), pathExists);
        return inFallback is not null && DestinationProblem(inFallback) is null ? inFallback : null;
    }

    private bool IsInSshFolder(string path)
    {
        var folder = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(folder) || string.IsNullOrWhiteSpace(userProfileDirectory))
        {
            return false;
        }

        var ssh = Path.Combine(userProfileDirectory, ".ssh");
        return string.Equals(Normalize(folder), Normalize(ssh), StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalize(string path) => path.Replace('/', '\\').TrimEnd('\\');
}
