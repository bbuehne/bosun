using System.IO;
using System.Text;

namespace Bosun.Import;

/// <summary>
/// The real <see cref="IImportFiles"/>. Deliberately thin and not covered by the default suite: it
/// touches the real file system. Opens files read-only and shared, so a tool that has the file open
/// (FileZilla, WinSCP) is not disturbed.
/// </summary>
public sealed class ImportFiles : IImportFiles
{
    public async Task<ImportFileRead> ReadTextAsync(string path, int maxBytes, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
            if (stream.Length > maxBytes)
            {
                return new ImportFileRead(ImportFileStatus.TooLarge);
            }

            // Read one byte past the limit so a file that grew since Length was taken is still caught.
            var buffer = new byte[maxBytes + 1];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            if (total > maxBytes)
            {
                return new ImportFileRead(ImportFileStatus.TooLarge);
            }

            using var reader = new StreamReader(
                new MemoryStream(buffer, 0, total), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return new ImportFileRead(ImportFileStatus.Read, reader.ReadToEnd());
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new ImportFileRead(ImportFileStatus.NotFound);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or NotSupportedException or ArgumentException)
        {
            return new ImportFileRead(ImportFileStatus.Unreadable);
        }
    }

    public bool FileExists(string path)
    {
        try
        {
            return File.Exists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    public IReadOnlyList<string> ListFileNames(string directory)
    {
        try
        {
            return Directory.EnumerateFiles(directory).Select(Path.GetFileName).OfType<string>().ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or ArgumentException)
        {
            return [];
        }
    }
}
