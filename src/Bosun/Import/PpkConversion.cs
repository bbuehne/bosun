using System.Security.Cryptography;

namespace Bosun.Import;

/// <summary>
/// The in-memory outcome of <see cref="PpkKeyConverter.Convert"/>. When
/// <see cref="Status"/> is <see cref="PpkImportStatus.Converted"/> it carries the unencrypted
/// OpenSSH private key; dispose it to zero that buffer as soon as it has been written.
/// </summary>
/// <remarks>
/// <see cref="ToString"/> never includes key bytes. Nothing else on this type is secret: the
/// algorithm, comment and fingerprint are all visible in a PuTTY key's public half.
/// </remarks>
public sealed class PpkConversion : IDisposable
{
    private byte[]? _openSshKey;

    internal PpkConversion(
        PpkImportStatus status, string message, string? algorithm, string? comment,
        string? fingerprint, byte[]? openSshKey)
    {
        Status = status;
        Message = message;
        Algorithm = algorithm;
        Comment = comment;
        Fingerprint = fingerprint;
        _openSshKey = openSshKey;
    }

    public PpkImportStatus Status { get; }

    /// <summary>Plain-language description of the outcome. Never contains key material.</summary>
    public string Message { get; }

    /// <summary>The key algorithm from the file header (e.g. <c>ssh-ed25519</c>), when it was read.</summary>
    public string? Algorithm { get; }

    /// <summary>The key's comment, when it was read. Copied into the OpenSSH key.</summary>
    public string? Comment { get; }

    /// <summary>The <c>SHA256:...</c> fingerprint of the public key, in the form
    /// <c>ssh-keygen -l</c> prints, when the public half was read.</summary>
    public string? Fingerprint { get; }

    /// <summary>The OpenSSH private key file contents (ASCII, LF line endings). Empty unless
    /// <see cref="Status"/> is <see cref="PpkImportStatus.Converted"/>, and empty again after
    /// <see cref="Dispose"/>.</summary>
    public ReadOnlySpan<byte> OpenSshKey => _openSshKey;

    public void Dispose()
    {
        var key = _openSshKey;
        _openSshKey = null;
        if (key is not null)
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public override string ToString() => $"PpkConversion {{ Status = {Status}, Algorithm = {Algorithm} }}";
}
