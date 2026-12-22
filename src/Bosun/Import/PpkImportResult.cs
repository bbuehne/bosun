namespace Bosun.Import;

/// <summary>
/// The outcome of <see cref="IPpkImporter.Import"/>: what happened, plus what a caller needs to
/// tell the user. Holds no key material at all.
/// </summary>
public sealed class PpkImportResult
{
    public required PpkImportStatus Status { get; init; }

    /// <summary>Plain-language description of the outcome. Never contains key material.</summary>
    public required string Message { get; init; }

    public bool Succeeded => Status == PpkImportStatus.Converted;

    /// <summary>The key algorithm from the file header, when it was read.</summary>
    public string? Algorithm { get; init; }

    /// <summary>The key's comment, when it was read.</summary>
    public string? Comment { get; init; }

    /// <summary>The <c>SHA256:...</c> public-key fingerprint, as <c>ssh-keygen -l</c> prints it.</summary>
    public string? Fingerprint { get; init; }

    /// <summary>Where the OpenSSH key was written. Set only when <see cref="Succeeded"/>.</summary>
    public string? DestinationPath { get; init; }

    internal static PpkImportResult Failure(PpkImportStatus status, string message) =>
        new() { Status = status, Message = message };

    public override string ToString() => $"PpkImportResult {{ Status = {Status} }}";
}
