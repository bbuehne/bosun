namespace Bosun.Import;

/// <summary>
/// Converts a PuTTY <c>.ppk</c> file into an OpenSSH private key file at a caller-chosen path
/// (bs-coy8.2). Behind an interface so a view model can be tested against a fake, the same seam
/// pattern as <see cref="IBitviseProfileParser"/>. Both methods may be called from any thread.
/// </summary>
public interface IPpkImporter
{
    /// <summary>Reads <paramref name="ppkPath"/>, converts it, and writes the result to the new file
    /// <paramref name="destinationPath"/>. Never modifies the <c>.ppk</c> and never overwrites an
    /// existing file. Never throws for a bad key, bad path or I/O failure; see
    /// <see cref="PpkImportResult.Status"/>.</summary>
    PpkImportResult Import(string ppkPath, string destinationPath);

    /// <summary>Runs <see cref="Import"/> on a thread-pool thread so the caller's thread (typically
    /// the UI thread) is never blocked on disk or CPU. Cancellation is honoured only before the
    /// work starts; once the destination file has been created it is always finished or removed.</summary>
    Task<PpkImportResult> ImportAsync(string ppkPath, string destinationPath, CancellationToken cancellationToken = default);
}
