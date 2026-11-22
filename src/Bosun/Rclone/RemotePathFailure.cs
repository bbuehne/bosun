namespace Bosun.Rclone;

/// <summary>
/// Recognises, in the text of a failed pre-mount deep probe, that <c>mount.remote_path</c> does not
/// exist on the host (bs-8cm). The pre-mount probe lists the mount's exact fs string, so a missing
/// directory now fails the probe where listing the remote root used to pass it; this is what lets the
/// reason say so instead of the generic deep-probe text.
/// </summary>
/// <remarks>
/// <para>
/// <b>Where the text comes from.</b> Read from rclone v1.75.0 source, not observed from a live rclone.
/// <c>fs.ErrorDirNotFound</c> is <c>errors.New("directory not found")</c> (<c>fs/fs.go</c>);
/// <c>operations/list</c> (<c>operations/rc.go</c> <c>rcList</c> via <c>ListJSON</c>) returns it for a
/// directory the backend reports missing; the rc server answers HTTP 404 with the error's own text
/// as <c>error</c> (<c>fs/rc/params.go</c> <c>Error</c>); and <see cref="RcloneClient"/> carries that
/// text, after its <c>rc call to 'operations/list' failed: </c> prefix, into the exception message
/// that becomes the probe's <c>Detail</c>.
/// </para>
/// <para>
/// <b>Inferred, not read:</b> that the sftp backend reports a missing directory as
/// <c>ErrorDirNotFound</c> for this listing. If it words it differently the match fails and the user
/// sees the generic deep-probe reason with rclone's text, which is still correct, only less specific.
/// The match is on the <em>end</em> of the text, so a host or path that happens to contain the phrase
/// cannot trigger it.
/// </para>
/// </remarks>
public static class RemotePathFailure
{
    private const string NotFoundText = "directory not found";

    /// <summary>True when <paramref name="detail"/> (a failed deep probe's detail) ends with rclone's
    /// directory-not-found text.</summary>
    public static bool IsNotFound(string? detail) =>
        detail is not null && detail.TrimEnd().EndsWith(NotFoundText, StringComparison.OrdinalIgnoreCase);

    /// <summary>The user-facing sentence for a missing <c>remote_path</c>. States the fact and the
    /// setting involved; the host answered, so it says nothing about reachability.</summary>
    public static string Describe(string remotePath) =>
        $"remote path '{remotePath}' (mount.remote_path) was not found on the host";
}
