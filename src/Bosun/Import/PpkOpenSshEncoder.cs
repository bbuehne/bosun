using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Bosun.Import;

/// <summary>
/// Writes the <c>openssh-key-v1</c> private key format (OpenSSH <c>PROTOCOL.key</c>), unencrypted.
/// </summary>
/// <remarks>
/// <para>Layout, checked against OpenSSH's <c>sshkey.c</c> (<c>sshkey_private_to_blob2</c>):</para>
/// <list type="bullet">
/// <item>magic <c>openssh-key-v1</c> followed by a NUL byte (the magic is 15 bytes);</item>
/// <item>string cipher name <c>none</c>, string KDF name <c>none</c>, string KDF options (empty);</item>
/// <item>uint32 key count, always 1; string public key (the SSH wire public blob);</item>
/// <item>string private section: two identical uint32 check integers, string key type, the
/// type-specific private fields, string comment, then padding bytes 1, 2, 3, ... up to a multiple of
/// the cipher block size, which is 8 for cipher <c>none</c>.</item>
/// </list>
/// <para>Armored as <c>-----BEGIN OPENSSH PRIVATE KEY-----</c>, base64 in 70-column lines, LF only.</para>
/// </remarks>
internal static class PpkOpenSshEncoder
{
    private const int BlockSize = 8;
    private const int LineWidth = 70;
    private const string Begin = "-----BEGIN OPENSSH PRIVATE KEY-----";
    private const string End = "-----END OPENSSH PRIVATE KEY-----";

    private static readonly byte[] Magic = "openssh-key-v1\0"u8.ToArray();

    /// <param name="publicBlob">The SSH wire public key.</param>
    /// <param name="keyType">The key type string, e.g. <c>ssh-ed25519</c>.</param>
    /// <param name="privateFields">The already-encoded, type-specific private fields.</param>
    /// <param name="comment">The comment, as raw bytes.</param>
    /// <param name="checkInt">The check integer (random in production; fixed in tests).</param>
    public static byte[] Encode(
        ReadOnlySpan<byte> publicBlob, string keyType, ReadOnlySpan<byte> privateFields,
        ReadOnlySpan<byte> comment, uint checkInt)
    {
        using var section = new PpkWireWriter(privateFields.Length + 128);
        section.WriteUInt32(checkInt);
        section.WriteUInt32(checkInt);
        section.WriteAscii(keyType);
        section.WriteBytes(privateFields);
        section.WriteString(comment);
        for (byte pad = 1; section.Written.Length % BlockSize != 0; pad++)
        {
            section.WriteByte(pad);
        }

        using var blob = new PpkWireWriter(section.Written.Length + publicBlob.Length + 128);
        blob.WriteBytes(Magic);
        blob.WriteAscii("none");
        blob.WriteAscii("none");
        blob.WriteString([]);
        blob.WriteUInt32(1);
        blob.WriteString(publicBlob);
        blob.WriteString(section.Written);

        return Armor(blob.Written);
    }

    private static byte[] Armor(ReadOnlySpan<byte> blob)
    {
        var base64 = new byte[Base64.GetMaxEncodedToUtf8Length(blob.Length)];
        try
        {
            Base64.EncodeToUtf8(blob, base64, out _, out var encoded);

            var lines = (encoded + LineWidth - 1) / LineWidth;
            var output = new byte[Begin.Length + 1 + encoded + lines + End.Length + 1];
            var at = 0;

            at += Encoding.ASCII.GetBytes(Begin, output.AsSpan(at));
            output[at++] = (byte)'\n';
            for (var offset = 0; offset < encoded; offset += LineWidth)
            {
                var take = Math.Min(LineWidth, encoded - offset);
                base64.AsSpan(offset, take).CopyTo(output.AsSpan(at));
                at += take;
                output[at++] = (byte)'\n';
            }

            at += Encoding.ASCII.GetBytes(End, output.AsSpan(at));
            output[at++] = (byte)'\n';
            return output;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(base64);
        }
    }
}
