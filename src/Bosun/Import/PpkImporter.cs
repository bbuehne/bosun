using System.IO;
using System.Security.Cryptography;

namespace Bosun.Import;

/// <summary>
/// Real <see cref="IPpkImporter"/>: size-limited read of the <c>.ppk</c>, <see cref="PpkKeyConverter"/>,
/// then <see cref="PpkKeyFileWriter"/>. The <c>.ppk</c> is opened read-only and is never changed.
/// Key bytes live in buffers that are zeroed before this returns, on every path.
/// </summary>
public sealed class PpkImporter : IPpkImporter
{
    public PpkImportResult Import(string ppkPath, string destinationPath)
    {
        if (string.IsNullOrWhiteSpace(ppkPath) || string.IsNullOrWhiteSpace(destinationPath))
        {
            return PpkImportResult.Failure(PpkImportStatus.InvalidDestination, "Both a key file and a destination are needed.");
        }

        // Cheap refusals first, so an existing destination costs no key handling at all.
        if (File.Exists(destinationPath))
        {
            return PpkImportResult.Failure(PpkImportStatus.DestinationExists, PpkKeyFileWriter.ExistsMessage);
        }

        var buffer = ReadLimited(ppkPath, out var failure);
        if (buffer is null)
        {
            return failure!;
        }

        try
        {
            using var conversion = PpkKeyConverter.Convert(buffer);
            if (conversion.Status != PpkImportStatus.Converted)
            {
                return From(conversion, destinationPath: null);
            }

            var written = PpkKeyFileWriter.WriteNew(destinationPath, conversion.OpenSshKey);
            return written.Status == PpkImportStatus.Converted
                ? From(conversion, destinationPath)
                : new PpkImportResult
                {
                    Status = written.Status,
                    Message = written.Message,
                    Algorithm = conversion.Algorithm,
                    Comment = conversion.Comment,
                    Fingerprint = conversion.Fingerprint,
                };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    public PpkImportResult Inspect(string ppkPath)
    {
        if (string.IsNullOrWhiteSpace(ppkPath))
        {
            return PpkImportResult.Failure(PpkImportStatus.ReadFailed, "No key file was given.");
        }

        var buffer = ReadLimited(ppkPath, out var failure);
        if (buffer is null)
        {
            return failure!;
        }

        try
        {
            // The same conversion Import runs, kept in memory and disposed (zeroed) here: nothing is written.
            using var conversion = PpkKeyConverter.Convert(buffer);
            return From(conversion, destinationPath: null);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    public Task<PpkImportResult> InspectAsync(string ppkPath, CancellationToken cancellationToken = default) =>
        Task.Run(() => Inspect(ppkPath), cancellationToken);

    public Task<PpkImportResult> ImportAsync(string ppkPath, string destinationPath, CancellationToken cancellationToken = default) =>
        Task.Run(() => Import(ppkPath, destinationPath), cancellationToken);

    private static PpkImportResult From(PpkConversion conversion, string? destinationPath) =>
        new()
        {
            Status = conversion.Status,
            Message = conversion.Message,
            Algorithm = conversion.Algorithm,
            Comment = conversion.Comment,
            Fingerprint = conversion.Fingerprint,
            DestinationPath = destinationPath,
        };

    /// <summary>Reads at most <see cref="PpkKeyConverter.MaxFileBytes"/> bytes; a longer file is
    /// refused without being read to the end.</summary>
    private static byte[]? ReadLimited(string path, out PpkImportResult? failure)
    {
        failure = null;
        try
        {
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, FileOptions.SequentialScan);
            if (stream.Length > PpkKeyConverter.MaxFileBytes)
            {
                failure = TooLarge();
                return null;
            }

            var buffer = new byte[(int)stream.Length];
            stream.ReadExactly(buffer);

            // A file that grew after the length check is still bounded: one extra byte means too large.
            if (stream.ReadByte() >= 0)
            {
                CryptographicOperations.ZeroMemory(buffer);
                failure = TooLarge();
                return null;
            }

            return buffer;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or System.Security.SecurityException)
        {
            failure = PpkImportResult.Failure(PpkImportStatus.ReadFailed, $"The key file could not be read: {ex.Message}");
            return null;
        }
    }

    private static PpkImportResult TooLarge() =>
        PpkImportResult.Failure(
            PpkImportStatus.TooLarge,
            $"The file is larger than {PpkKeyConverter.MaxFileBytes / 1024} KB, which is more than any PuTTY key file needs.");
}
