using System.IO;

namespace Bosun.Import;

/// <summary>What reading a Bitvise profile file produced: its bytes, or the reason there are none.</summary>
public sealed record BitviseProfileReadResult
{
    public byte[]? Bytes { get; init; }

    public string? Error { get; init; }

    public bool Succeeded => Bytes is not null;
}

/// <summary>
/// Reads a chosen Bitvise profile off the UI thread, with a size limit (bs-gc9t). The import used to call
/// <c>File.ReadAllBytes</c> from the click handler: a file on a slow or unreachable share froze the window,
/// and a file of any size, even a wrong one picked by mistake, was read whole into memory. A profile is a few
/// kilobytes.
/// </summary>
public static class BitviseProfileFile
{
    /// <summary>Far above any real profile, far below anything that is not one.</summary>
    public const long DefaultMaxBytes = 1024 * 1024;

    public static async Task<BitviseProfileReadResult> ReadAsync(
        string path,
        long maxBytes = DefaultMaxBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        try
        {
            await using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 4096, useAsync: true);

            if (stream.CanSeek && stream.Length > maxBytes)
            {
                return TooLarge(path, maxBytes);
            }

            // Read at most one byte past the limit: a file that grows while it is read, or a stream whose
            // length was not known up front, still stops here.
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            while (true)
            {
                var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                if (buffer.Length + read > maxBytes)
                {
                    return TooLarge(path, maxBytes);
                }

                buffer.Write(chunk, 0, read);
            }

            return new BitviseProfileReadResult { Bytes = buffer.ToArray() };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return new BitviseProfileReadResult { Error = $"Could not read '{path}':{Environment.NewLine}{ex.Message}" };
        }
    }

    private static BitviseProfileReadResult TooLarge(string path, long maxBytes) => new()
    {
        Error = $"'{Path.GetFileName(path)}' is larger than {maxBytes / 1024} KB, which is far more than a Bitvise "
            + "profile holds, so it was not read. Choose the profile file (.bscp) itself.",
    };
}
