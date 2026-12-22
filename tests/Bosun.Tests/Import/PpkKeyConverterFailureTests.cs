using System.Security.Cryptography;
using System.Text;
using Bosun.Import;

namespace Bosun.Tests.Import;

/// <summary>
/// Every way <see cref="PpkKeyConverter"/> refuses a file, each with its own status and no key
/// bytes in the outcome (bs-coy8.2).
/// </summary>
public sealed class PpkKeyConverterFailureTests
{
    public static TheoryData<string> ProtectedFixtures => new()
    {
        "sshnet-Key.PuTTY2.Ed25519.Encrypted.12345.ppk",
        "sshnet-Key.PuTTY3.Ed25519.Encrypted.Argon2id.12345.ppk",
        "jsch-ppkv3_ecdsa384_unix_encrypted.ppk",
    };

    [Theory]
    [MemberData(nameof(ProtectedFixtures))]
    public void ProtectedKeys_AreRecognisedAndRefused_NotDecrypted(string file)
    {
        using var result = PpkKeyConverter.Convert(PpkTestData.Load(file));

        Assert.Equal(PpkImportStatus.Protected, result.Status);
        Assert.True(result.OpenSshKey.IsEmpty);
        Assert.Null(result.Fingerprint);
        Assert.NotNull(result.Algorithm);
        Assert.NotNull(result.Comment);
    }

    [Theory]
    [InlineData("jsch-ppkv3_dsa_unix.ppk", "ssh-dss")]
    [InlineData("jsch-ppkv3_ed448_unix.ppk", "ssh-ed448")]
    public void UnsupportedAlgorithms_AreRefusedByName(string file, string algorithm)
    {
        using var result = PpkKeyConverter.Convert(PpkTestData.Load(file));

        Assert.Equal(PpkImportStatus.UnsupportedAlgorithm, result.Status);
        Assert.Equal(algorithm, result.Algorithm);
        Assert.Contains(algorithm, result.Message);
        Assert.True(result.OpenSshKey.IsEmpty);
    }

    [Fact]
    public void SshCertificates_AreRefusedAsCertificates()
    {
        var text = PpkTestData.LoadText("sshnet-Key.PuTTY3.Ed25519.ppk")
            .Replace("ssh-ed25519", "ssh-ed25519-cert-v01@openssh.com", StringComparison.Ordinal);

        using var result = PpkKeyConverter.Convert(Encoding.UTF8.GetBytes(text));

        Assert.Equal(PpkImportStatus.UnsupportedAlgorithm, result.Status);
        Assert.Contains("certificate", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("PuTTY-User-Key-File-1", PpkImportStatus.UnsupportedFormat)]
    [InlineData("PuTTY-User-Key-File-4", PpkImportStatus.UnsupportedFormat)]
    public void OtherFormatVersions_AreUnsupported(string header, PpkImportStatus expected)
    {
        var text = PpkTestData.LoadText("sshnet-Key.PuTTY3.Ed25519.ppk")
            .Replace("PuTTY-User-Key-File-3", header, StringComparison.Ordinal);

        using var result = PpkKeyConverter.Convert(Encoding.UTF8.GetBytes(text));

        Assert.Equal(expected, result.Status);
    }

    [Theory]
    [InlineData("sshnet-Key.PuTTY2.RSA.ppk")]
    [InlineData("sshnet-Key.PuTTY3.Ed25519.ppk")]
    [InlineData("jsch-ppkv3_ecdsa384_unix.ppk")]
    public void ADamagedMac_IsReportedAsAnIntegrityFailure(string file)
    {
        var text = PpkTestData.LoadText(file);
        var at = text.IndexOf("Private-MAC: ", StringComparison.Ordinal) + "Private-MAC: ".Length;
        var flipped = text[at] == '0' ? '1' : '0';
        var tampered = text[..at] + flipped + text[(at + 1)..];

        using var result = PpkKeyConverter.Convert(Encoding.UTF8.GetBytes(tampered));

        Assert.Equal(PpkImportStatus.IntegrityCheckFailed, result.Status);
        Assert.True(result.OpenSshKey.IsEmpty);
    }

    [Theory]
    [InlineData("sshnet-Key.PuTTY2.Ed25519.ppk")]
    [InlineData("sshnet-Key.PuTTY3.Ed25519.ppk")]
    public void EditingTheComment_BreaksTheMac(string file)
    {
        // The comment is one of the five MACed fields; this is the check that it really is covered.
        var text = PpkTestData.LoadText(file).Replace("Comment: ", "Comment: x", StringComparison.Ordinal);

        using var result = PpkKeyConverter.Convert(Encoding.UTF8.GetBytes(text));

        Assert.Equal(PpkImportStatus.IntegrityCheckFailed, result.Status);
    }

    [Fact]
    public void ChangingASingleBitOfThePrivateBlob_BreaksTheMac()
    {
        var ppk = PpkTestData.Load("sshnet-Key.PuTTY3.RSA.ppk");
        var (pub, priv) = PpkTestWriter.Blobs(ppk);
        priv[^1] ^= 0x01;
        var file = PpkTestWriter.Build(3, "ssh-rsa", PpkTestData.PpkComment(ppk), pub, priv);
        // Same bytes, MAC computed over the original blob instead.
        var original = PpkTestWriter.Build(3, "ssh-rsa", PpkTestData.PpkComment(ppk), pub, PpkTestWriter.Blobs(ppk).Private);
        var macOfOriginal = Encoding.UTF8.GetString(original).Split('\n').First(l => l.StartsWith("Private-MAC", StringComparison.Ordinal));
        var text = string.Join('\n', Encoding.UTF8.GetString(file).Split('\n')
            .Select(l => l.StartsWith("Private-MAC", StringComparison.Ordinal) ? macOfOriginal : l));

        using var result = PpkKeyConverter.Convert(Encoding.UTF8.GetBytes(text));

        Assert.Equal(PpkImportStatus.IntegrityCheckFailed, result.Status);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void HandBuiltFile_WithTheRightMac_Converts_ProvingTheTestWriterAgreesWithTheRealFiles(int version)
    {
        var ppk = PpkTestData.Load(version == 2 ? "sshnet-Key.PuTTY2.Ed25519.ppk" : "sshnet-Key.PuTTY3.Ed25519.ppk");
        var (pub, priv) = PpkTestWriter.Blobs(ppk);

        // Byte-identical re-encoding of a real file must verify, so the "valid except one fault"
        // files below are valid in every other respect.
        var rebuilt = PpkTestWriter.Build(version, "ssh-ed25519", PpkTestData.PpkComment(ppk), pub, priv);
        using var result = PpkKeyConverter.Convert(rebuilt);

        Assert.Equal(PpkImportStatus.Converted, result.Status);
    }

    [Fact]
    public void Ed25519_PrivateSeedOfAnotherKey_IsAKeyMismatch()
    {
        var (pubA, _) = PpkTestWriter.Blobs(PpkTestData.Load("sshnet-Key.PuTTY3.Ed25519.ppk"));
        var (_, privB) = PpkTestWriter.Blobs(PpkTestData.Load("jsch-ppkv3_ed25519_unix.ppk"));

        using var result = PpkKeyConverter.Convert(PpkTestWriter.Build(3, "ssh-ed25519", "mix", pubA, privB));

        Assert.Equal(PpkImportStatus.KeyMismatch, result.Status);
        Assert.True(result.OpenSshKey.IsEmpty);
    }

    [Fact]
    public void Ecdsa_PrivateValueOfAnotherKey_IsAKeyMismatch()
    {
        var (pubA, _) = PpkTestWriter.Blobs(PpkTestData.Load("jsch-ppkv3_ecdsa384_unix.ppk"));
        var (_, privB) = PpkTestWriter.Blobs(PpkTestData.Load("jsch-ppkv2_ecdsa384_unix.ppk"));

        using var result = PpkKeyConverter.Convert(PpkTestWriter.Build(3, "ecdsa-sha2-nistp384", "mix", pubA, privB));

        Assert.Equal(PpkImportStatus.KeyMismatch, result.Status);
    }

    [Fact]
    public void Rsa_PrivateExponentOfAnotherKey_IsAKeyMismatch()
    {
        var (pubA, _) = PpkTestWriter.Blobs(PpkTestData.Load("sshnet-Key.PuTTY3.RSA.ppk"));
        var (_, privB) = PpkTestWriter.Blobs(PpkTestData.Load("jsch-ppkv3_rsa_windows.ppk"));

        using var result = PpkKeyConverter.Convert(PpkTestWriter.Build(3, "ssh-rsa", "mix", pubA, privB));

        Assert.Equal(PpkImportStatus.KeyMismatch, result.Status);
    }

    [Fact]
    public void Rsa_WithACorruptedCrtCoefficient_IsAKeyMismatch()
    {
        // d, p and q are right but iqmp (the last mpint) is altered; the key would otherwise convert.
        var ppk = PpkTestData.Load("sshnet-Key.PuTTY3.RSA.ppk");
        var (pub, priv) = PpkTestWriter.Blobs(ppk);
        priv[^1] ^= 0x02;

        using var result = PpkKeyConverter.Convert(PpkTestWriter.Build(3, "ssh-rsa", "c", pub, priv));

        Assert.Equal(PpkImportStatus.KeyMismatch, result.Status);
    }

    [Fact]
    public void AnEmptyFile_IsMalformed()
    {
        using var result = PpkKeyConverter.Convert([]);

        Assert.Equal(PpkImportStatus.Malformed, result.Status);
    }

    [Fact]
    public void AFileOverTheSizeLimit_IsTooLarge()
    {
        using var result = PpkKeyConverter.Convert(new byte[PpkKeyConverter.MaxFileBytes + 1]);

        Assert.Equal(PpkImportStatus.TooLarge, result.Status);
    }

    [Theory]
    [InlineData("Private-Lines: 1", "Private-Lines: 999999999")]
    [InlineData("Private-Lines: 1", "Private-Lines: -1")]
    [InlineData("Public-Lines: 2", "Public-Lines: 5")]
    [InlineData("Public-Lines: 2", "Public-Lines: abc")]
    [InlineData("Encryption: none", "Encryption:none")]
    public void HostileHeaderValues_AreMalformed_NotExceptions(string from, string to)
    {
        var text = PpkTestData.LoadText("sshnet-Key.PuTTY3.Ed25519.ppk").Replace(from, to, StringComparison.Ordinal);

        using var result = PpkKeyConverter.Convert(Encoding.UTF8.GetBytes(text));

        Assert.Equal(PpkImportStatus.Malformed, result.Status);
    }

    [Fact]
    public void AMacOfTheWrongLength_IsAnIntegrityFailure()
    {
        var text = PpkTestData.LoadText("sshnet-Key.PuTTY3.Ed25519.ppk");
        var shortened = text[..text.IndexOf("Private-MAC: ", StringComparison.Ordinal)] + "Private-MAC: abcd\n";

        using var result = PpkKeyConverter.Convert(Encoding.UTF8.GetBytes(shortened));

        Assert.Equal(PpkImportStatus.IntegrityCheckFailed, result.Status);
    }

    [Fact]
    public void ABlobWithAHostileLengthPrefix_IsMalformed()
    {
        var ppk = PpkTestData.Load("sshnet-Key.PuTTY3.Ed25519.ppk");
        var (pub, _) = PpkTestWriter.Blobs(ppk);
        byte[] hostile = [0xFF, 0xFF, 0xFF, 0xFF, 1, 2, 3];

        using var result = PpkKeyConverter.Convert(PpkTestWriter.Build(3, "ssh-ed25519", "h", pub, hostile));

        Assert.Equal(PpkImportStatus.Malformed, result.Status);
    }

    [Fact]
    public void EveryPrefixOfEveryRealKey_FailsCleanly()
    {
        foreach (var file in new[] { "sshnet-Key.PuTTY2.RSA.ppk", "jsch-ppkv3_ecdsa521_unix.ppk", "sshnet-Key.PuTTY3.Ed25519.ppk" })
        {
            var ppk = PpkTestData.Load(file);
            for (var length = 0; length < ppk.Length; length++)
            {
                using var result = PpkKeyConverter.Convert(ppk.AsSpan(0, length));
                if (result.Status == PpkImportStatus.Converted)
                {
                    // Only the file minus its final newline can still carry a complete MAC line.
                    Assert.True(length >= ppk.Length - 2, $"{file} prefix {length} converted");
                }
            }
        }
    }

    [Fact]
    public void RandomByteDamage_NeverThrowsAndNeverConvertsAChangedKey()
    {
        var random = new Random(20260101);
        foreach (var file in new[] { "sshnet-Key.PuTTY3.RSA.ppk", "jsch-ppkv2_ecdsa256_unix.ppk", "sshnet-Key.PuTTY2.Ed25519.ppk" })
        {
            var original = PpkTestData.Load(file);
            for (var i = 0; i < 400; i++)
            {
                var damaged = (byte[])original.Clone();
                for (var hits = random.Next(1, 4); hits > 0; hits--)
                {
                    damaged[random.Next(damaged.Length)] = (byte)random.Next(256);
                }

                using var result = PpkKeyConverter.Convert(damaged);

                if (result.Status == PpkImportStatus.Converted)
                {
                    // Only damage that left every meaningful byte alone (for example, a newline
                    // character replaced by itself) may still convert.
                    using var clean = PpkKeyConverter.Convert(original, 1);
                    using var again = PpkKeyConverter.Convert(damaged, 1);
                    Assert.Equal(clean.OpenSshKey.ToArray(), again.OpenSshKey.ToArray());
                }
            }
        }
    }

    [Fact]
    public void RandomBinaryGarbage_NeverThrows()
    {
        var random = new Random(7);
        for (var i = 0; i < 200; i++)
        {
            var junk = new byte[random.Next(0, 3000)];
            random.NextBytes(junk);
            using var result = PpkKeyConverter.Convert(junk);
            Assert.NotEqual(PpkImportStatus.Converted, result.Status);
        }
    }

    [Theory]
    [InlineData("sshnet-Key.PuTTY3.RSA.ppk")]
    [InlineData("jsch-ppkv2_ecdsa256_unix.ppk")]
    public void LineEndingsAndAByteOrderMark_DoNotChangeTheResult(string file)
    {
        var lf = PpkTestData.LoadText(file).Replace("\r\n", "\n", StringComparison.Ordinal);
        var crlf = lf.Replace("\n", "\r\n", StringComparison.Ordinal);

        using var fromLf = PpkKeyConverter.Convert(Encoding.UTF8.GetBytes(lf), 5);
        using var fromCrlf = PpkKeyConverter.Convert(Encoding.UTF8.GetBytes(crlf), 5);
        using var fromBom = PpkKeyConverter.Convert([.. "\uFEFF"u8, .. Encoding.UTF8.GetBytes(lf)], 5);

        Assert.Equal(PpkImportStatus.Converted, fromLf.Status);
        Assert.Equal(fromLf.OpenSshKey.ToArray(), fromCrlf.OpenSshKey.ToArray());
        Assert.Equal(fromLf.OpenSshKey.ToArray(), fromBom.OpenSshKey.ToArray());
    }

    [Fact]
    public void ACommentWithNonAsciiText_IsKeptByteForByte()
    {
        var ppk = PpkTestData.Load("sshnet-Key.PuTTY3.Ed25519.ppk");
        var (pub, priv) = PpkTestWriter.Blobs(ppk);
        const string comment = "clé de Zoë — 鍵";

        using var result = PpkKeyConverter.Convert(PpkTestWriter.Build(3, "ssh-ed25519", comment, pub, priv));

        Assert.Equal(PpkImportStatus.Converted, result.Status);
        Assert.Equal(comment, result.Comment);
        Assert.Equal(comment, DecodedOpenSshKey.Parse(result.OpenSshKey).Comment);
    }

    [Fact]
    public void KeyBytes_AreZeroedOnDispose_AndNeverAppearInToString()
    {
        var result = PpkKeyConverter.Convert(PpkTestData.Load("sshnet-Key.PuTTY3.Ed25519.ppk"));
        var text = Encoding.ASCII.GetString(result.OpenSshKey);
        var secretFragment = text.Split('\n')[1];

        Assert.DoesNotContain(secretFragment, result.ToString());
        Assert.DoesNotContain(secretFragment, result.Message);

        result.Dispose();

        Assert.True(result.OpenSshKey.IsEmpty);
    }

    [Fact]
    public void TheCheckInteger_IsRandomPerConversion()
    {
        var ppk = PpkTestData.Load("sshnet-Key.PuTTY3.Ed25519.ppk");
        var seen = new HashSet<uint>();
        for (var i = 0; i < 8; i++)
        {
            using var result = PpkKeyConverter.Convert(ppk);
            seen.Add(DecodedOpenSshKey.Parse(result.OpenSshKey).CheckInt1);
        }

        Assert.True(seen.Count > 1);
    }

    [Fact]
    public void AnInjectedCheckInteger_AppearsTwiceInThePrivateSection()
    {
        using var result = PpkKeyConverter.Convert(PpkTestData.Load("sshnet-Key.PuTTY3.Ed25519.ppk"), 0xDEADBEEF);

        var key = DecodedOpenSshKey.Parse(result.OpenSshKey);

        Assert.Equal(0xDEADBEEF, key.CheckInt1);
        Assert.Equal(0xDEADBEEF, key.CheckInt2);
    }
}
