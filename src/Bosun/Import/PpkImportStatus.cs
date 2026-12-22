namespace Bosun.Import;

/// <summary>
/// How a PuTTY <c>.ppk</c> conversion ended (bs-coy8.2). Every way the conversion can fail is a
/// value here, never an exception, so a caller can show a specific message for each.
/// </summary>
public enum PpkImportStatus
{
    /// <summary>The key was converted (and, from <see cref="PpkImporter"/>, written).</summary>
    Converted,

    /// <summary>The key is passphrase-protected (<c>Encryption</c> is not <c>none</c>). Recognised
    /// and refused: Bosun does not decrypt it. Deliberately its own status so the product decision
    /// about protected keys can be made later without touching the other cases.</summary>
    Protected,

    /// <summary>A key algorithm this converter does not handle: DSA, Ed448, an SSH certificate, an
    /// RSA key outside OpenSSH's accepted size range, or anything unknown.</summary>
    UnsupportedAlgorithm,

    /// <summary>A PuTTY key file format version other than 2 or 3.</summary>
    UnsupportedFormat,

    /// <summary>Not a readable <c>.ppk</c>: truncated, garbled, or structurally invalid.</summary>
    Malformed,

    /// <summary>The file's <c>Private-MAC</c> does not match its contents: damaged or edited.</summary>
    IntegrityCheckFailed,

    /// <summary>The private values do not belong to the public key the file declares.</summary>
    KeyMismatch,

    /// <summary>The file is larger than the size limit; it was not read in full.</summary>
    TooLarge,

    /// <summary>A file already exists at the destination. Nothing was overwritten.</summary>
    DestinationExists,

    /// <summary>The destination path cannot be used (not a local absolute path, folder missing,
    /// names a folder, and so on).</summary>
    InvalidDestination,

    /// <summary>The <c>.ppk</c> file could not be opened or read.</summary>
    ReadFailed,

    /// <summary>The converted key could not be written. Any partial file was removed.</summary>
    WriteFailed,
}
