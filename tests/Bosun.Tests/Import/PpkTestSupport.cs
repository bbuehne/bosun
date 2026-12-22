using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace Bosun.Tests.Import;

/// <summary>
/// Loads the published public test keys in <c>PpkFixtures/</c> (see its README) and offers
/// test-side decoders written independently of the code under test.
/// </summary>
internal static class PpkTestData
{
    public static byte[] Load(string name)
    {
        var resource = "Bosun.Tests.Import.PpkFixtures." + name;
        using var stream = typeof(PpkTestData).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Missing test fixture {name}");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    public static string LoadText(string name) => Encoding.UTF8.GetString(Load(name));

    /// <summary>The public blob of a .ppk, read straight from its Public-Lines.</summary>
    public static byte[] PpkPublicBlob(byte[] ppk) => PpkBase64Section(ppk, "Public-Lines");

    public static string PpkComment(byte[] ppk) =>
        Lines(ppk).First(l => l.StartsWith("Comment: ", StringComparison.Ordinal))["Comment: ".Length..];

    /// <summary>The key blob in an OpenSSH <c>.pub</c> line (<c>type base64 comment</c>).</summary>
    public static byte[] PubLineBlob(string name) => Convert.FromBase64String(LoadText(name).Split(' ')[1]);

    private static byte[] PpkBase64Section(byte[] ppk, string header)
    {
        var lines = Lines(ppk).ToList();
        var at = lines.FindIndex(l => l.StartsWith(header + ": ", StringComparison.Ordinal));
        var count = int.Parse(lines[at][(header.Length + 2)..]);
        return Convert.FromBase64String(string.Concat(lines.Skip(at + 1).Take(count)));
    }

    private static IEnumerable<string> Lines(byte[] ppk) =>
        Encoding.UTF8.GetString(ppk).Split('\n').Select(l => l.TrimEnd('\r'));
}

/// <summary>An <c>openssh-key-v1</c> private key, taken apart the way <c>sshkey.c</c> does.</summary>
internal sealed class DecodedOpenSshKey
{
    public required byte[] PublicBlob { get; init; }

    public required string KeyType { get; init; }

    public required uint CheckInt1 { get; init; }

    public required uint CheckInt2 { get; init; }

    /// <summary>The type-specific private fields, each as its raw string payload, in file order.</summary>
    public required List<byte[]> Fields { get; init; }

    public required string Comment { get; init; }

    public required byte[] Padding { get; init; }

    public required int PrivateSectionLength { get; init; }

    public required string CipherName { get; init; }

    public required string KdfName { get; init; }

    public required int KdfOptionsLength { get; init; }

    public required uint KeyCount { get; init; }

    public static DecodedOpenSshKey Parse(ReadOnlySpan<byte> file)
    {
        var text = Encoding.ASCII.GetString(file);
        Assert.StartsWith("-----BEGIN OPENSSH PRIVATE KEY-----\n", text, StringComparison.Ordinal);
        Assert.EndsWith("\n-----END OPENSSH PRIVATE KEY-----\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain('\r', text);
        var body = text.Split('\n')[1..^2];
        Assert.All(body[..^1], line => Assert.Equal(70, line.Length));
        Assert.InRange(body[^1].Length, 1, 70);
        var blob = Convert.FromBase64String(string.Concat(body));

        var magic = "openssh-key-v1\0"u8;
        Assert.True(blob.AsSpan().StartsWith(magic), "magic including the trailing NUL");
        var at = magic.Length;

        string ReadText() => Encoding.ASCII.GetString(ReadString());
        byte[] ReadString()
        {
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(blob.AsSpan(at));
            var payload = blob.AsSpan(at + 4, length).ToArray();
            at += 4 + length;
            return payload;
        }

        var cipher = ReadText();
        var kdf = ReadText();
        var kdfOptions = ReadString();
        var keyCount = BinaryPrimitives.ReadUInt32BigEndian(blob.AsSpan(at));
        at += 4;
        var publicBlob = ReadString();
        var section = ReadString();
        Assert.Equal(blob.Length, at);

        blob = section;
        at = 0;
        var check1 = BinaryPrimitives.ReadUInt32BigEndian(blob.AsSpan(at));
        var check2 = BinaryPrimitives.ReadUInt32BigEndian(blob.AsSpan(at + 4));
        at += 8;
        var keyType = ReadText();
        var fieldCount = keyType switch
        {
            "ssh-rsa" => 6,
            "ssh-ed25519" => 2,
            _ => 3,
        };
        var fields = Enumerable.Range(0, fieldCount).Select(_ => ReadString()).ToList();
        var comment = Encoding.UTF8.GetString(ReadString());

        return new DecodedOpenSshKey
        {
            PublicBlob = publicBlob,
            KeyType = keyType,
            CheckInt1 = check1,
            CheckInt2 = check2,
            Fields = fields,
            Comment = comment,
            Padding = blob[at..],
            PrivateSectionLength = section.Length,
            CipherName = cipher,
            KdfName = kdf,
            KdfOptionsLength = kdfOptions.Length,
            KeyCount = keyCount,
        };
    }

    /// <summary>The value of an mpint field, as a non-negative integer.</summary>
    public BigInteger Mpint(int index) => new(Fields[index], isUnsigned: true, isBigEndian: true);
}

/// <summary>
/// Builds a <c>.ppk</c> the way PuTTY's <c>sshpubk.c</c> writes one, MAC included, from blobs the
/// test chooses. Used to make files that are valid except for one deliberate fault.
/// </summary>
internal static class PpkTestWriter
{
    public static byte[] Build(
        int version, string algorithm, string comment, byte[] publicBlob, byte[] privateBlob,
        string encryption = "none", bool corruptMac = false)
    {
        var macInput = new List<byte>();
        foreach (var part in new[]
                 {
                     Encoding.ASCII.GetBytes(algorithm), Encoding.ASCII.GetBytes(encryption),
                     Encoding.UTF8.GetBytes(comment), publicBlob, privateBlob,
                 })
        {
            macInput.AddRange(BitConverter.GetBytes(BinaryPrimitives.ReverseEndianness((uint)part.Length)));
            macInput.AddRange(part);
        }

        byte[] mac;
        if (version == 3)
        {
            using var hmac = new HMACSHA256([]);
            mac = hmac.ComputeHash(macInput.ToArray());
        }
        else
        {
            using var sha1 = SHA1.Create();
            var key = sha1.ComputeHash(Encoding.ASCII.GetBytes("putty-private-key-file-mac-key"));
            using var hmac = new HMACSHA1(key);
            mac = hmac.ComputeHash(macInput.ToArray());
        }

        if (corruptMac)
        {
            mac[0] ^= 0xFF;
        }

        static IEnumerable<string> Wrap(byte[] data)
        {
            var b64 = Convert.ToBase64String(data);
            for (var i = 0; i < b64.Length; i += 64)
            {
                yield return b64.Substring(i, Math.Min(64, b64.Length - i));
            }
        }

        var pub = Wrap(publicBlob).ToList();
        var priv = Wrap(privateBlob).ToList();
        var lines = new List<string>
        {
            $"PuTTY-User-Key-File-{version}: {algorithm}",
            $"Encryption: {encryption}",
            $"Comment: {comment}",
            $"Public-Lines: {pub.Count}",
        };
        lines.AddRange(pub);
        lines.Add($"Private-Lines: {priv.Count}");
        lines.AddRange(priv);
        lines.Add("Private-MAC: " + Convert.ToHexString(mac).ToLowerInvariant());
        return Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n");
    }

    /// <summary>Splits a real fixture's public and private blobs back out.</summary>
    public static (byte[] Public, byte[] Private) Blobs(byte[] ppk)
    {
        var lines = Encoding.UTF8.GetString(ppk).Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        byte[] Section(string header)
        {
            var at = lines.FindIndex(l => l.StartsWith(header + ": ", StringComparison.Ordinal));
            var count = int.Parse(lines[at][(header.Length + 2)..]);
            return Convert.FromBase64String(string.Concat(lines.Skip(at + 1).Take(count)));
        }

        return (Section("Public-Lines"), Section("Private-Lines"));
    }
}
