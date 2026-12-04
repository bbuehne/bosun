namespace Bosun.Rclone;

/// <summary>
/// Recognises, in the text of a failed <c>mount/mount</c>, that the drive letter is already taken by
/// something else on this PC (a USB disk, a <c>subst</c> or <c>net use</c> drive), and supplies the
/// sentence that says so (bs-7nc). Without it the window shows rclone's raw text.
/// </summary>
/// <remarks>
/// <para>
/// <b>Where the text comes from.</b> Read from rclone's source on 2026-12-04, <b>not observed from a live
/// rclone</b> on this machine. <c>getMountpoint</c> in <c>cmd/cmount/mountpoint_windows.go</c> calls
/// <c>handleLocalMountpath</c> for any mount point that is not <c>*</c>, empty or a UNC share, and that
/// function's first act is <c>os.Stat(mountpath)</c>: if the path exists (a drive letter that is in use
/// does) it returns <c>"mountpoint path already exists: " + mountpath</c>, with <c>mountpath</c> as given,
/// so <c>P:</c> here. The rc <c>mount/mount</c> call can wrap it (<c>mountlib.Mount</c> adds
/// <c>failed to mount FUSE fs: </c> in some versions) and <see cref="RcloneClient"/> prefixes
/// <c>rc call to 'mount/mount' failed: </c>, so only the END of the text is matched. The source was read
/// from the master branch through a page summariser, not checked against the installed rclone's version;
/// if the installed rclone words it differently the match fails and the window shows the generic
/// "mount failed" text with rclone's own, which is still correct, only less helpful.
/// </para>
/// <para>
/// <b>Narrow on purpose.</b> The phrase must be followed by exactly the drive Bosun asked for and nothing
/// else, so a path or host name that happens to contain the phrase, or a failure about a different
/// letter, is not taken for this. Bosun deliberately does not look for the letter itself before mounting:
/// asking Windows whether a disconnected <c>net use</c> letter exists can block (Invariant I1's
/// neighbourhood), and rclone refuses a taken letter anyway.
/// </para>
/// </remarks>
public static class DriveLetterInUseFailure
{
    private const string Phrase = "mountpoint path already exists:";

    /// <summary>True when <paramref name="errorText"/> ends with rclone's "mountpoint path already
    /// exists" followed by <paramref name="drive"/> (for example <c>P:</c>).</summary>
    public static bool IsInUse(string? errorText, string? drive)
    {
        if (errorText is null || string.IsNullOrWhiteSpace(drive))
        {
            return false;
        }

        var at = errorText.LastIndexOf(Phrase, StringComparison.OrdinalIgnoreCase);
        if (at < 0)
        {
            return false;
        }

        var named = errorText[(at + Phrase.Length)..].Trim().TrimEnd('\\', '/', '.').Trim();
        return string.Equals(named, drive.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The user-facing sentence. Says what is true and what to do; blames no one.</summary>
    public static string Describe(string drive) =>
        $"{drive} is already in use by something else on this PC. Free the letter or choose another drive for this host.";
}
