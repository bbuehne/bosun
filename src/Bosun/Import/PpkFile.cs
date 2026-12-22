using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Bosun.Import;

/// <summary>
/// A PuTTY <c>.ppk</c> file split into its fields, with nothing yet checked cryptographically.
/// Parsing works on bytes, not strings, so the private section never becomes a managed string and
/// the comment is kept exactly as written -- the file's MAC covers its raw bytes.
/// </summary>
/// <remarks>
/// Layout, from PuTTY's <c>sshpubk.c</c> (header comment above <c>read_header</c>): a first line
/// <c>PuTTY-User-Key-File-N: algorithm</c>, then <c>Name: value</c> lines (<c>Encryption</c>,
/// <c>Comment</c>, <c>Public-Lines: n</c> followed by n base64 lines, <c>Private-Lines: n</c> and its
/// base64 lines, and for version 3 encrypted keys a block of <c>Key-Derivation</c> / <c>Argon2-*</c>
/// lines), ending with <c>Private-MAC: hex</c>. The value starts after exactly one space following
/// the colon and runs to the end of the line (an editor may have trimmed that space from an empty value).
/// </remarks>
internal sealed class PpkFile : IDisposable
{
    private const int MaxBlobLines = 1024;

    private PpkFile()
    {
    }

    public int Version { get; private set; }

    public byte[] AlgorithmBytes { get; private set; } = [];

    public byte[] EncryptionBytes { get; private set; } = [];

    public byte[] CommentBytes { get; private set; } = [];

    public byte[] PublicBlob { get; private set; } = [];

    /// <summary>The private section as stored. For an unprotected key this is the plaintext.</summary>
    public byte[] PrivateBlob { get; private set; } = [];

    public byte[] Mac { get; private set; } = [];

    public string Algorithm => Encoding.ASCII.GetString(AlgorithmBytes);

    public bool IsProtected => !AsciiEquals(EncryptionBytes, "none");

    /// <summary>The comment for display. Invalid UTF-8 shows as replacement characters; the raw
    /// bytes in <see cref="CommentBytes"/> are what gets written and MACed.</summary>
    public string CommentText => Encoding.UTF8.GetString(CommentBytes);

    public void Dispose() => CryptographicOperations.ZeroMemory(PrivateBlob);

    /// <summary>Parses <paramref name="data"/>. On failure returns <see langword="null"/> with the
    /// status and a message that never quotes file content beyond a version number.</summary>
    public static PpkFile? TryParse(ReadOnlySpan<byte> data, out PpkImportStatus failure, out string error)
    {
        failure = PpkImportStatus.Malformed;
        error = "This is not a readable PuTTY key file.";

        if (data.StartsWith("\uFEFF"u8))
        {
            data = data[3..];
        }

        var file = new PpkFile();
        var ok = false;
        try
        {
            ok = file.Parse(data, out failure, out error);
        }
        finally
        {
            if (!ok)
            {
                file.Dispose();
            }
        }

        return ok ? file : null;
    }

    private bool Parse(ReadOnlySpan<byte> data, out PpkImportStatus failure, out string error)
    {
        failure = PpkImportStatus.Malformed;
        error = "This is not a readable PuTTY key file.";

        var lines = new LineReader(data);

        // First line: "PuTTY-User-Key-File-<version>: <algorithm>".
        if (!lines.TryNext(out var first) || !TrySplitHeader(first, out var name, out var algorithm)
            || !name.StartsWith("PuTTY-User-Key-File-"u8))
        {
            return false;
        }

        if (!int.TryParse(name["PuTTY-User-Key-File-"u8.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var version))
        {
            return false;
        }

        if (version is not (2 or 3))
        {
            failure = PpkImportStatus.UnsupportedFormat;
            error = version == 1
                ? "This is a version 1 PuTTY key file, which is not supported. Re-save it with a current PuTTYgen."
                : $"PuTTY key file version {version} is not supported (versions 2 and 3 are).";
            return false;
        }

        Version = version;
        AlgorithmBytes = algorithm.ToArray();
        if (AlgorithmBytes.Length == 0 || AlgorithmBytes.Length > 128 || !AllPrintableAscii(AlgorithmBytes))
        {
            return false;
        }

        var haveEncryption = false;
        var haveComment = false;
        var havePublic = false;
        var havePrivate = false;
        var haveMac = false;

        while (!haveMac && lines.TryNext(out var line))
        {
            if (line.IsEmpty)
            {
                continue;
            }

            if (!TrySplitHeader(line, out var key, out var value))
            {
                return false;
            }

            if (key.SequenceEqual("Encryption"u8))
            {
                if (haveEncryption || value.Length == 0 || value.Length > 64 || !AllPrintableAscii(value))
                {
                    return false;
                }

                EncryptionBytes = value.ToArray();
                haveEncryption = true;
            }
            else if (key.SequenceEqual("Comment"u8))
            {
                if (haveComment || value.Length > 4096)
                {
                    return false;
                }

                CommentBytes = value.ToArray();
                haveComment = true;
            }
            else if (key.SequenceEqual("Public-Lines"u8))
            {
                if (havePublic || !TryReadBlob(ref lines, value, out var blob))
                {
                    return false;
                }

                PublicBlob = blob;
                havePublic = true;
            }
            else if (key.SequenceEqual("Private-Lines"u8))
            {
                if (havePrivate || !TryReadBlob(ref lines, value, out var blob))
                {
                    return false;
                }

                PrivateBlob = blob;
                havePrivate = true;
            }
            else if (key.SequenceEqual("Private-MAC"u8))
            {
                if (!TryDecodeHex(value, out var mac))
                {
                    return false;
                }

                Mac = mac;
                haveMac = true;
            }
            else if (key.SequenceEqual("Private-Hash"u8))
            {
                // Version 1 only; version 2 and 3 files always carry a MAC.
                return false;
            }

            // Anything else (Key-Derivation, Argon2-*) belongs to protected keys, which are
            // refused before the key-derivation parameters would matter; ignore it.
        }

        return haveEncryption && haveComment && havePublic && havePrivate && haveMac;
    }

    private static bool TryReadBlob(ref LineReader lines, ReadOnlySpan<byte> countText, out byte[] blob)
    {
        blob = [];
        if (!int.TryParse(countText, NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            || count is < 1 or > MaxBlobLines)
        {
            return false;
        }

        var length = 0;
        var buffer = ArrayPool<byte>.Shared.Rent(1024);
        try
        {
            for (var i = 0; i < count; i++)
            {
                if (!lines.TryNext(out var line) || line.Length > 1024)
                {
                    return false;
                }

                if (length + line.Length > buffer.Length)
                {
                    var bigger = ArrayPool<byte>.Shared.Rent(Math.Max(buffer.Length * 2, length + line.Length));
                    buffer.AsSpan(0, length).CopyTo(bigger);
                    CryptographicOperations.ZeroMemory(buffer);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = bigger;
                }

                line.CopyTo(buffer.AsSpan(length));
                length += line.Length;
            }

            var joined = new byte[Base64.GetMaxDecodedFromUtf8Length(length)];
            var status = Base64.DecodeFromUtf8(buffer.AsSpan(0, length), joined, out var consumed, out var written);
            if (status != OperationStatus.Done || consumed != length)
            {
                CryptographicOperations.ZeroMemory(joined);
                return false;
            }

            blob = joined.AsSpan(0, written).ToArray();
            CryptographicOperations.ZeroMemory(joined);
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Splits <c>Name: value</c> at the first colon, which must be followed by a space.</summary>
    private static bool TrySplitHeader(ReadOnlySpan<byte> line, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        name = value = default;
        var colon = line.IndexOf((byte)':');
        if (colon <= 0)
        {
            return false;
        }

        name = line[..colon];
        if (colon + 1 == line.Length)
        {
            // "Comment:" with its trailing space trimmed away by an editor: an empty value.
            value = default;
            return true;
        }

        if (line[colon + 1] != (byte)' ')
        {
            return false;
        }

        value = line[(colon + 2)..];
        return true;
    }

    private static bool TryDecodeHex(ReadOnlySpan<byte> hex, out byte[] bytes)
    {
        bytes = [];
        if (hex.Length is 0 or > 128 || hex.Length % 2 != 0)
        {
            return false;
        }

        try
        {
            bytes = Convert.FromHexString(Encoding.ASCII.GetString(hex));
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool AllPrintableAscii(ReadOnlySpan<byte> value)
    {
        foreach (var b in value)
        {
            if (b is < 0x21 or > 0x7E)
            {
                return false;
            }
        }

        return true;
    }

    private static bool AsciiEquals(byte[] value, string text) =>
        value.AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(text));

    /// <summary>Splits on LF, dropping a CR before it, so LF and CRLF files read the same.</summary>
    private ref struct LineReader
    {
        private ReadOnlySpan<byte> _rest;

        public LineReader(ReadOnlySpan<byte> data) => _rest = data;

        public bool TryNext(out ReadOnlySpan<byte> line)
        {
            if (_rest.IsEmpty)
            {
                line = default;
                return false;
            }

            var newline = _rest.IndexOf((byte)'\n');
            if (newline < 0)
            {
                line = _rest;
                _rest = default;
            }
            else
            {
                line = _rest[..newline];
                _rest = _rest[(newline + 1)..];
            }

            if (!line.IsEmpty && line[^1] == (byte)'\r')
            {
                line = line[..^1];
            }

            return true;
        }
    }
}
