using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace Bosun.Import;

/// <summary>
/// Converts an <b>unprotected</b> PuTTY <c>.ppk</c> private key (file format versions 2 and 3;
/// <c>ssh-rsa</c>, <c>ecdsa-sha2-nistp256/384/521</c>, <c>ssh-ed25519</c>) into the unencrypted
/// <c>openssh-key-v1</c> private key file that OpenSSH and rclone (Go's <c>x/crypto/ssh</c>) read.
/// Pure and in-memory: it touches no file. See <see cref="PpkImporter"/> for the file-to-file path.
/// </summary>
/// <remarks>
/// <para>
/// <b>What is checked, in order.</b> The file parses; the algorithm is one of the five supported;
/// the key is not passphrase-protected (that case is recognised and refused, never decrypted); the
/// <c>Private-MAC</c> matches; the public and private halves parse; and the private values really
/// belong to the public key (RSA: <c>n = p*q</c>, <c>e*d = 1 mod (p-1)</c> and <c>mod (q-1)</c>,
/// <c>iqmp*q = 1 mod p</c>; ECDSA and Ed25519: the public point is re-derived from the private
/// scalar or seed). Only then is anything written out, so a damaged or inconsistent file can never
/// become an OpenSSH key that would sign with a different identity than the public key it claims.
/// </para>
/// <para>
/// <b>The MAC</b> (PuTTY <c>sshpubk.c</c>, read and write paths) is HMAC over five SSH strings:
/// the algorithm name, the encryption name, the comment, the public blob and the private
/// plaintext. Version 2 keys the HMAC-SHA-1 with SHA-1 of <c>putty-private-key-file-mac-key</c>
/// followed by the passphrase (empty here); version 3 uses HMAC-SHA-256 with an empty key for
/// unprotected files. The MAC is an integrity check only: with no secret in the key it proves
/// nothing about who wrote the file.
/// </para>
/// <para>
/// <b>Private encodings</b> (PuTTY <c>sshecc.c</c>, <c>sshrsa.c</c>): RSA is four <c>mpint</c>s
/// <c>d, p, q, iqmp</c>; ECDSA is one <c>mpint</c> <c>d</c>; Ed25519 is one SSH <i>string</i> of the
/// 32-byte seed, stored fixed-length in the order OpenSSH keeps it (PuTTY's
/// <c>eddsa_private_blob</c> writes the little-endian key integer at its full field width).
/// </para>
/// </remarks>
public static class PpkKeyConverter
{
    /// <summary>The largest <c>.ppk</c> accepted. A 16384-bit RSA key file is under 10 KB.</summary>
    public const int MaxFileBytes = 64 * 1024;

    private const int MinRsaBits = 1024;
    private const int MaxRsaBits = 16384;

    private const string CertificateSuffix = "-cert-v01@openssh.com";

    /// <summary>Converts the contents of a <c>.ppk</c> file. Never throws for bad input; every
    /// failure is a <see cref="PpkConversion"/> with a specific <see cref="PpkConversion.Status"/>.
    /// Dispose the result to zero the key buffer.</summary>
    public static PpkConversion Convert(ReadOnlySpan<byte> fileBytes) =>
        Convert(fileBytes, BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4)));

    internal static PpkConversion Convert(ReadOnlySpan<byte> fileBytes, uint checkInt)
    {
        if (fileBytes.Length > MaxFileBytes)
        {
            return Fail(PpkImportStatus.TooLarge,
                $"The file is larger than {MaxFileBytes / 1024} KB, which is more than any PuTTY key file needs.");
        }

        using var file = PpkFile.TryParse(fileBytes, out var failure, out var error);
        if (file is null)
        {
            return Fail(failure, error);
        }

        var algorithm = file.Algorithm;
        var comment = file.CommentText;

        if (!TryClassify(algorithm, out var kind, out var unsupported))
        {
            return Fail(PpkImportStatus.UnsupportedAlgorithm, unsupported, algorithm, comment);
        }

        if (file.IsProtected)
        {
            return Fail(PpkImportStatus.Protected,
                "This key is protected with a passphrase. Bosun can only convert keys saved without one.",
                algorithm, comment);
        }

        if (!MacMatches(file))
        {
            return Fail(PpkImportStatus.IntegrityCheckFailed,
                "The key file's integrity check failed: the file is damaged or has been edited.",
                algorithm, comment);
        }

        using var fields = new PpkWireWriter(file.PrivateBlob.Length + 256);
        PpkImportStatus status;
        string message;
        switch (kind)
        {
            case Kind.Rsa:
                status = ReadRsa(file, fields, out message);
                break;
            case Kind.Ecdsa:
                status = ReadEcdsa(file, algorithm, fields, out message);
                break;
            default:
                status = ReadEd25519(file, fields, out message);
                break;
        }

        if (status != PpkImportStatus.Converted)
        {
            return Fail(status, message, algorithm, comment);
        }

        var openSsh = PpkOpenSshEncoder.Encode(file.PublicBlob, algorithm, fields.Written, file.CommentBytes, checkInt);
        var fingerprint = "SHA256:" + System.Convert.ToBase64String(SHA256.HashData(file.PublicBlob)).TrimEnd('=');
        return new PpkConversion(PpkImportStatus.Converted, "The key was converted.", algorithm, comment, fingerprint, openSsh);
    }

    private enum Kind
    {
        Rsa,
        Ecdsa,
        Ed25519,
    }

    private static bool TryClassify(string algorithm, out Kind kind, out string unsupported)
    {
        kind = default;
        unsupported = string.Empty;
        switch (algorithm)
        {
            case "ssh-rsa":
                kind = Kind.Rsa;
                return true;
            case "ecdsa-sha2-nistp256" or "ecdsa-sha2-nistp384" or "ecdsa-sha2-nistp521":
                kind = Kind.Ecdsa;
                return true;
            case "ssh-ed25519":
                kind = Kind.Ed25519;
                return true;
        }

        unsupported = algorithm.EndsWith(CertificateSuffix, StringComparison.Ordinal)
            ? "This key file holds an SSH certificate. Only plain private keys can be converted."
            : $"The key type '{algorithm}' cannot be converted. Supported: RSA, ECDSA (nistp256/384/521) and Ed25519.";
        return false;
    }

    private static bool MacMatches(PpkFile file)
    {
        using var macInput = new PpkWireWriter(file.PrivateBlob.Length + file.PublicBlob.Length + 256);
        macInput.WriteString(file.AlgorithmBytes);
        macInput.WriteString(file.EncryptionBytes);
        macInput.WriteString(file.CommentBytes);
        macInput.WriteString(file.PublicBlob);
        macInput.WriteString(file.PrivateBlob);

        byte[] expected;
        if (file.Version == 3)
        {
            expected = HMACSHA256.HashData(ReadOnlySpan<byte>.Empty, macInput.Written);
        }
        else
        {
            // PuTTY's own file format fixes SHA-1 here; it is a file-integrity check, not a design choice of ours.
#pragma warning disable CA5350 // Do Not Use Weak Cryptographic Algorithms
            var macKey = SHA1.HashData("putty-private-key-file-mac-key"u8);
            expected = HMACSHA1.HashData(macKey, macInput.Written);
#pragma warning restore CA5350
        }

        return CryptographicOperations.FixedTimeEquals(expected, file.Mac);
    }

    // ---- ssh-rsa ----------------------------------------------------------------------------

    private static PpkImportStatus ReadRsa(PpkFile file, PpkWireWriter fields, out string message)
    {
        message = "The key file is damaged.";
        var pub = new PpkWireReader(file.PublicBlob);
        if (!pub.TryReadString(out var name) || !name.SequenceEqual("ssh-rsa"u8)
            || !pub.TryReadMpint(out var e) || !pub.TryReadMpint(out var n) || pub.Remaining != 0)
        {
            return PpkImportStatus.Malformed;
        }

        var priv = new PpkWireReader(file.PrivateBlob);
        if (!priv.TryReadMpint(out var d) || !priv.TryReadMpint(out var p)
            || !priv.TryReadMpint(out var q) || !priv.TryReadMpint(out var iqmp))
        {
            return PpkImportStatus.Malformed;
        }

        var nValue = ToBig(n);
        var bits = (long)nValue.GetBitLength();
        if (bits is < MinRsaBits or > MaxRsaBits)
        {
            message = $"RSA keys must be between {MinRsaBits} and {MaxRsaBits} bits; this one is {bits}.";
            return PpkImportStatus.UnsupportedAlgorithm;
        }

        var eValue = ToBig(e);
        var dValue = ToBig(d);
        var pValue = ToBig(p);
        var qValue = ToBig(q);
        var iqmpValue = ToBig(iqmp);

        var consistent = !pValue.IsEven && !qValue.IsEven && pValue > 1 && qValue > 1 && eValue > 1
            && pValue * qValue == nValue
            && (eValue * dValue).Mod(pValue - 1).IsOne
            && (eValue * dValue).Mod(qValue - 1).IsOne
            && (iqmpValue * qValue).Mod(pValue).IsOne;
        if (!consistent)
        {
            message = "The key's private values do not match its public key.";
            return PpkImportStatus.KeyMismatch;
        }

        // OpenSSH order: n, e, d, iqmp, p, q.
        fields.WriteMpint(n);
        fields.WriteMpint(e);
        fields.WriteMpint(d);
        fields.WriteMpint(iqmp);
        fields.WriteMpint(p);
        fields.WriteMpint(q);
        return PpkImportStatus.Converted;
    }

    // ---- ecdsa-sha2-nistp256 / 384 / 521 ------------------------------------------------------

    private static PpkImportStatus ReadEcdsa(PpkFile file, string algorithm, PpkWireWriter fields, out string message)
    {
        message = "The key file is damaged.";
        var curveName = algorithm["ecdsa-sha2-".Length..];
        var (curve, fieldBytes) = curveName switch
        {
            "nistp256" => (ECCurve.NamedCurves.nistP256, 32),
            "nistp384" => (ECCurve.NamedCurves.nistP384, 48),
            _ => (ECCurve.NamedCurves.nistP521, 66),
        };

        var pub = new PpkWireReader(file.PublicBlob);
        if (!pub.TryReadString(out var name) || !name.SequenceEqual(file.AlgorithmBytes)
            || !pub.TryReadString(out var curveField) || !curveField.SequenceEqual(Encoding.ASCII.GetBytes(curveName))
            || !pub.TryReadString(out var point) || pub.Remaining != 0
            || point.Length != 1 + 2 * fieldBytes || point[0] != 0x04)
        {
            return PpkImportStatus.Malformed;
        }

        var priv = new PpkWireReader(file.PrivateBlob);
        if (!priv.TryReadMpint(out var d) || d.IsEmpty || d.Length > fieldBytes)
        {
            return PpkImportStatus.Malformed;
        }

        var scalar = new byte[fieldBytes];
        try
        {
            d.CopyTo(scalar.AsSpan(fieldBytes - d.Length));
            var derivedPoint = DeriveEcPoint(curve, scalar);
            if (derivedPoint is null || !derivedPoint.AsSpan().SequenceEqual(point))
            {
                message = "The key's private value does not match its public key.";
                return PpkImportStatus.KeyMismatch;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(scalar);
        }

        fields.WriteString(Encoding.ASCII.GetBytes(curveName));
        fields.WriteString(point);
        fields.WriteMpint(d);
        return PpkImportStatus.Converted;
    }

    /// <summary>Returns the uncompressed SEC1 point <c>04 || X || Y</c> for <paramref name="scalar"/>,
    /// or null when .NET rejects the scalar (zero, or not below the group order).</summary>
    private static byte[]? DeriveEcPoint(ECCurve curve, byte[] scalar)
    {
        try
        {
            using var ecdsa = ECDsa.Create(new ECParameters { Curve = curve, D = scalar });
            var q = ecdsa.ExportParameters(includePrivateParameters: false).Q;
            if (q.X is null || q.Y is null)
            {
                return null;
            }

            var point = new byte[1 + q.X.Length + q.Y.Length];
            point[0] = 0x04;
            q.X.CopyTo(point, 1);
            q.Y.CopyTo(point, 1 + q.X.Length);
            return point;
        }
        catch (CryptographicException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    // ---- ssh-ed25519 ------------------------------------------------------------------------

    private static PpkImportStatus ReadEd25519(PpkFile file, PpkWireWriter fields, out string message)
    {
        message = "The key file is damaged.";
        var pub = new PpkWireReader(file.PublicBlob);
        if (!pub.TryReadString(out var name) || !name.SequenceEqual("ssh-ed25519"u8)
            || !pub.TryReadString(out var publicKey) || pub.Remaining != 0
            || publicKey.Length != PpkEd25519.PublicKeyLength)
        {
            return PpkImportStatus.Malformed;
        }

        var priv = new PpkWireReader(file.PrivateBlob);
        if (!priv.TryReadString(out var seed) || seed.Length != PpkEd25519.SeedLength)
        {
            return PpkImportStatus.Malformed;
        }

        var derived = PpkEd25519.DerivePublicKey(seed);
        if (!derived.AsSpan().SequenceEqual(publicKey))
        {
            message = "The key's private value does not match its public key.";
            return PpkImportStatus.KeyMismatch;
        }

        // OpenSSH: string public key, then string (seed || public key).
        var combined = new byte[PpkEd25519.SeedLength + PpkEd25519.PublicKeyLength];
        try
        {
            seed.CopyTo(combined);
            publicKey.CopyTo(combined.AsSpan(PpkEd25519.SeedLength));
            fields.WriteString(publicKey);
            fields.WriteString(combined);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(combined);
        }

        return PpkImportStatus.Converted;
    }

    // ---- helpers ------------------------------------------------------------------------------

    private static BigInteger ToBig(ReadOnlySpan<byte> magnitude) =>
        new(magnitude, isUnsigned: true, isBigEndian: true);

    private static BigInteger Mod(this BigInteger value, BigInteger modulus)
    {
        var r = value % modulus;
        return r.Sign < 0 ? r + modulus : r;
    }

    private static PpkConversion Fail(
        PpkImportStatus status, string message, string? algorithm = null, string? comment = null) =>
        new(status, message, algorithm, comment, fingerprint: null, openSshKey: null);
}
