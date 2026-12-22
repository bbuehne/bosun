using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace Bosun.Import;

/// <summary>
/// Creates a new file holding a private key that only the current Windows user can read, with the
/// restriction applied by <c>CreateFile</c> itself, so there is no moment at which the file exists
/// with the folder's inherited permissions. Never overwrites.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why only the current user.</b> OpenSSH for Windows refuses a private key whose ACL grants
/// access to anyone besides the owner, SYSTEM and Administrators ("Permissions for ... are too
/// open"), and rclone reads the same file. Granting just the current user satisfies that check and
/// is the tightest result; the cost is that SYSTEM-run backup tools cannot read the file, which for a
/// private key is the point.
/// </para>
/// <para>
/// The file's owner is whatever Windows assigns the creating process (the user, or the
/// Administrators group for an elevated process); OpenSSH accepts either. Inheritance is switched
/// off, so moving the file between folders does not change who can read it.
/// </para>
/// </remarks>
public static class PpkKeyFileWriter
{
    /// <summary>Writes <paramref name="data"/> to the new file <paramref name="path"/>. Never throws
    /// for an unusable path or an I/O failure; a partial file is deleted before returning.</summary>
    public static PpkWriteOutcome WriteNew(string path, ReadOnlySpan<byte> data)
    {
        // A span cannot be captured by the callback, so copy it; the copy is zeroed before returning.
        var copy = data.ToArray();
        try
        {
            return WriteNew(path, stream => stream.Write(copy));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(copy);
        }
    }

    /// <summary>The same, with the write itself supplied by the caller. The file already exists,
    /// restricted, by the time <paramref name="write"/> runs; if it throws, the file is removed.
    /// Exists so the cleanup path can be exercised without a real disk fault.</summary>
    internal static PpkWriteOutcome WriteNew(string path, Action<FileStream> write)
    {
        var check = ValidatePath(path);
        if (check is { } refused)
        {
            return refused;
        }

        FileStream? stream = null;
        var created = false;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var user = identity.User;
            if (user is null)
            {
                return new PpkWriteOutcome(PpkImportStatus.WriteFailed, "Could not determine the current Windows user.");
            }

            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));

            stream = new FileInfo(path).Create(
                FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.WriteThrough, security);
            created = true;

            write(stream);
            stream.Flush(flushToDisk: true);
            stream.Dispose();
            stream = null;
            return new PpkWriteOutcome(PpkImportStatus.Converted, "The key file was written.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
                                       or ArgumentException or NotSupportedException or PathTooLongException)
        {
            stream?.Dispose();
            if (!created)
            {
                // CreateNew refused: another file (or a race winner) is already there, or the folder is not usable.
                if (File.Exists(path))
                {
                    return new PpkWriteOutcome(PpkImportStatus.DestinationExists, ExistsMessage);
                }

                return ex is DirectoryNotFoundException
                    ? new PpkWriteOutcome(PpkImportStatus.InvalidDestination, FolderMissingMessage)
                    : new PpkWriteOutcome(PpkImportStatus.WriteFailed, $"The key file could not be created: {ex.Message}");
            }

            var removed = TryDelete(path);
            return new PpkWriteOutcome(
                PpkImportStatus.WriteFailed,
                removed
                    ? $"The key file could not be written: {ex.Message}"
                    : $"The key file could not be written ({ex.Message}) and the partial file could not be removed.");
        }
        catch (Exception) when (created)
        {
            // An exception type nobody anticipated (from the write callback, say): still never leave the
            // partial key behind. It propagates; only the cleanup is guaranteed.
            stream?.Dispose();
            TryDelete(path);
            throw;
        }
    }

    internal const string ExistsMessage = "A file already exists at the destination, so nothing was written.";
    internal const string FolderMissingMessage = "The destination folder does not exist.";

    private static PpkWriteOutcome? ValidatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0
            || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)
            || path.IndexOf(':', 2) >= 0 || string.IsNullOrEmpty(Path.GetFileName(path)))
        {
            return new PpkWriteOutcome(
                PpkImportStatus.InvalidDestination,
                "The destination must be a full path to a file on a local or mapped drive.");
        }

        if (Directory.Exists(path))
        {
            return new PpkWriteOutcome(PpkImportStatus.InvalidDestination, "The destination is a folder, not a file.");
        }

        if (File.Exists(path))
        {
            return new PpkWriteOutcome(PpkImportStatus.DestinationExists, ExistsMessage);
        }

        var folder = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
        {
            return new PpkWriteOutcome(PpkImportStatus.InvalidDestination, FolderMissingMessage);
        }

        return null;
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>The result of <see cref="PpkKeyFileWriter.WriteNew"/>. <see cref="Status"/> is
/// <see cref="PpkImportStatus.Converted"/> when the file was written.</summary>
public readonly record struct PpkWriteOutcome(PpkImportStatus Status, string Message);
