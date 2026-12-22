namespace Bosun.Import;

public enum ImportFileStatus
{
    Read,
    NotFound,
    TooLarge,
    Unreadable,
}

/// <summary>The outcome of reading one file. <see cref="Text"/> is set only for <see cref="ImportFileStatus.Read"/>.</summary>
public readonly record struct ImportFileRead(ImportFileStatus Status, string? Text = null);

/// <summary>
/// The only way the importers touch the file system (bs-coy8.1): a seam so that no default-suite test
/// reads <c>~/.ssh</c>, <c>%APPDATA%</c> or any other real location. Read-only by construction; there
/// is no write member.
/// </summary>
public interface IImportFiles
{
    /// <summary>Reads at most <paramref name="maxBytes"/> of the file as UTF-8 text. A larger file is
    /// <see cref="ImportFileStatus.TooLarge"/> and none of it is returned. Never throws for a missing
    /// or unreadable file.</summary>
    Task<ImportFileRead> ReadTextAsync(string path, int maxBytes, CancellationToken cancellationToken);

    /// <summary>Whether a regular file exists at <paramref name="path"/>. Callers never pass a network
    /// (UNC) or device path: looking there can block.</summary>
    bool FileExists(string path);

    /// <summary>The names (not paths) of the files directly inside <paramref name="directory"/>, in
    /// no particular order; empty when the directory is missing or unreadable.</summary>
    IReadOnlyList<string> ListFileNames(string directory);
}
