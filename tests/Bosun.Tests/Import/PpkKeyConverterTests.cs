using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Bosun.Import;

namespace Bosun.Tests.Import;

/// <summary>
/// <see cref="PpkKeyConverter"/> (bs-coy8.2). The unprotected-key cases run against real
/// <c>.ppk</c> files published by other projects (see <c>PpkFixtures/README.md</c>), so a fault
/// shared by the converter and a hand-rolled test writer cannot hide.
/// </summary>
public sealed class PpkKeyConverterTests
{
    // file, algorithm, version, OpenSSH .pub counterpart of the same key (or "")
    public static TheoryData<string, string, int, string> Unprotected => new()
    {
        { "sshnet-Key.PuTTY2.RSA.ppk", "ssh-rsa", 2, "sshnet-Key.OPENSSH.RSA.pub" },
        { "sshnet-Key.PuTTY3.RSA.ppk", "ssh-rsa", 3, "sshnet-Key.OPENSSH.RSA.pub" },
        { "sshnet-Key.PuTTY2.Ed25519.ppk", "ssh-ed25519", 2, "sshnet-Key.OPENSSH.ED25519.pub" },
        { "sshnet-Key.PuTTY3.Ed25519.ppk", "ssh-ed25519", 3, "sshnet-Key.OPENSSH.ED25519.pub" },
        { "sshnet-Key.PuTTY3.ECDSA.ppk", "ecdsa-sha2-nistp256", 3, "" },
        { "sshnet-Key.PuTTY3.ECDSA.LeadingZero.ppk", "ecdsa-sha2-nistp256", 3, "" },
        { "jsch-ppkv2_rsa_unix.ppk", "ssh-rsa", 2, "" },
        { "jsch-ppkv3_rsa_windows.ppk", "ssh-rsa", 3, "" },
        { "jsch-ppkv2_ecdsa256_unix.ppk", "ecdsa-sha2-nistp256", 2, "" },
        { "jsch-ppkv2_ecdsa384_unix.ppk", "ecdsa-sha2-nistp384", 2, "" },
        { "jsch-ppkv2_ecdsa521_unix.ppk", "ecdsa-sha2-nistp521", 2, "" },
        { "jsch-ppkv3_ecdsa256_windows.ppk", "ecdsa-sha2-nistp256", 3, "" },
        { "jsch-ppkv3_ecdsa384_unix.ppk", "ecdsa-sha2-nistp384", 3, "" },
        { "jsch-ppkv3_ecdsa521_unix.ppk", "ecdsa-sha2-nistp521", 3, "" },
        { "jsch-ppkv2_ed25519_windows.ppk", "ssh-ed25519", 2, "" },
        { "jsch-ppkv3_ed25519_unix.ppk", "ssh-ed25519", 3, "" },
    };

    /// <summary>The unprotected fixture file names, for the manual ssh-keygen export.</summary>
    internal static IEnumerable<string> UnprotectedFiles() => Unprotected.Select(row => (string)row[0]);

    [Theory]
    [MemberData(nameof(Unprotected))]
    public void RealKeys_ConvertToTheOpenSshFormat(string file, string algorithm, int version, string pubCounterpart)
    {
        var ppk = PpkTestData.Load(file);
        Assert.Contains($"PuTTY-User-Key-File-{version}: {algorithm}", Encoding.UTF8.GetString(ppk));

        using var result = PpkKeyConverter.Convert(ppk);

        Assert.Equal(PpkImportStatus.Converted, result.Status);
        Assert.Equal(algorithm, result.Algorithm);
        Assert.Equal(PpkTestData.PpkComment(ppk), result.Comment);

        var key = DecodedOpenSshKey.Parse(result.OpenSshKey);
        Assert.Equal("none", key.CipherName);
        Assert.Equal("none", key.KdfName);
        Assert.Equal(0, key.KdfOptionsLength);
        Assert.Equal(1u, key.KeyCount);
        Assert.Equal(algorithm, key.KeyType);
        Assert.Equal(key.CheckInt1, key.CheckInt2);
        Assert.Equal(PpkTestData.PpkComment(ppk), key.Comment);
        Assert.Equal(0, key.PrivateSectionLength % 8);
        Assert.True(key.Padding.Length < 8);
        Assert.Equal(Enumerable.Range(1, key.Padding.Length).Select(i => (byte)i), key.Padding);

        // The public half is carried over untouched, and matches the OpenSSH counterpart when there is one.
        Assert.Equal(PpkTestData.PpkPublicBlob(ppk), key.PublicBlob);
        if (pubCounterpart.Length > 0)
        {
            Assert.Equal(PpkTestData.PubLineBlob(pubCounterpart), key.PublicBlob);
        }

        var expectedPrint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(key.PublicBlob)).TrimEnd('=');
        Assert.Equal(expectedPrint, result.Fingerprint);

        AssertKeyWorks(key);
    }

    [Fact]
    public void AnEcdsaPrivateValueWithLeadingZeroBytes_IsPaddedBackToTheFieldWidth()
    {
        // PuTTY stores d as an mpint, which drops leading zero bytes, so about 1 key in 256 has a
        // 31-byte d (when the next byte has no top bit; otherwise a sign byte refills it). Find one
        // among freshly generated keys: no fixture has this shape.
        for (var attempt = 0; attempt < 20000; attempt++)
        {
            using var generated = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var parameters = generated.ExportParameters(includePrivateParameters: true);
            if (parameters.D![0] != 0 || parameters.D[1] >= 0x80)
            {
                continue;
            }

            using var pub = new PpkWireWriter();
            pub.WriteAscii("ecdsa-sha2-nistp256");
            pub.WriteAscii("nistp256");
            pub.WriteString([0x04, .. parameters.Q.X!, .. parameters.Q.Y!]);
            using var priv = new PpkWireWriter();
            priv.WriteMpint(parameters.D);
            Assert.True(priv.Written.Length < 4 + 32, "the stored private value must be shorter than the field");

            var file = PpkTestWriter.Build(3, "ecdsa-sha2-nistp256", "short-d", pub.Written.ToArray(), priv.Written.ToArray());
            using var result = PpkKeyConverter.Convert(file);

            Assert.Equal(PpkImportStatus.Converted, result.Status);
            AssertKeyWorks(DecodedOpenSshKey.Parse(result.OpenSshKey));
            return;
        }

        Assert.Fail("no short private value found in 20000 generated keys");
    }

    /// <summary>Builds a real .NET key from the converted private fields and checks it signs and
    /// verifies against the public blob: the private half is usable and agrees with the public half.</summary>
    private static void AssertKeyWorks(DecodedOpenSshKey key)
    {
        var data = "bosun"u8.ToArray();
        switch (key.KeyType)
        {
            case "ssh-rsa":
                {
                    var n = key.Mpint(0);
                    var e = key.Mpint(1);
                    var d = key.Mpint(2);
                    var iqmp = key.Mpint(3);
                    var p = key.Mpint(4);
                    var q = key.Mpint(5);
                    var size = (int)((n.GetBitLength() + 7) / 8);
                    byte[] Fixed(BigInteger v, int length)
                    {
                        var raw = v.ToByteArray(isUnsigned: true, isBigEndian: true);
                        var padded = new byte[length];
                        raw.CopyTo(padded, length - raw.Length);
                        return padded;
                    }

                    using var rsa = RSA.Create(new RSAParameters
                    {
                        Modulus = Fixed(n, size),
                        Exponent = Fixed(e, e.GetByteCount(isUnsigned: true)),
                        D = Fixed(d, size),
                        P = Fixed(p, (size + 1) / 2),
                        Q = Fixed(q, (size + 1) / 2),
                        DP = Fixed(d % (p - 1), (size + 1) / 2),
                        DQ = Fixed(d % (q - 1), (size + 1) / 2),
                        InverseQ = Fixed(iqmp, (size + 1) / 2),
                    });
                    var signature = rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

                    var pub = ReadPublicRsa(key.PublicBlob);
                    using var verifier = RSA.Create(pub);
                    Assert.True(verifier.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
                    break;
                }

            case "ssh-ed25519":
                Assert.Equal(key.PublicBlob[^32..], key.Fields[0]);
                Assert.Equal(64, key.Fields[1].Length);
                Assert.Equal(key.Fields[0], key.Fields[1][32..]);
                Assert.Equal(key.Fields[0], PpkEd25519.DerivePublicKey(key.Fields[1].AsSpan(0, 32)));
                break;

            default:
                {
                    var curveName = key.KeyType["ecdsa-sha2-".Length..];
                    Assert.Equal(curveName, Encoding.ASCII.GetString(key.Fields[0]));
                    var curve = curveName switch
                    {
                        "nistp256" => ECCurve.NamedCurves.nistP256,
                        "nistp384" => ECCurve.NamedCurves.nistP384,
                        _ => ECCurve.NamedCurves.nistP521,
                    };
                    var point = key.Fields[1];
                    var half = (point.Length - 1) / 2;
                    var parameters = new ECParameters
                    {
                        Curve = curve,
                        Q = new ECPoint { X = point[1..(1 + half)], Y = point[(1 + half)..] },
                        D = LeftPad(key.Mpint(2).ToByteArray(isUnsigned: true, isBigEndian: true), half),
                    };
                    using var ecdsa = ECDsa.Create(parameters);
                    var signature = ecdsa.SignData(data, HashAlgorithmName.SHA256);
                    using var verifier = ECDsa.Create(new ECParameters { Curve = curve, Q = parameters.Q });
                    Assert.True(verifier.VerifyData(data, signature, HashAlgorithmName.SHA256));
                    break;
                }
        }
    }

    private static byte[] LeftPad(byte[] value, int length)
    {
        var padded = new byte[length];
        value.CopyTo(padded, length - value.Length);
        return padded;
    }

    private static RSAParameters ReadPublicRsa(byte[] blob)
    {
        var at = 0;
        byte[] Next()
        {
            var length = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(blob.AsSpan(at));
            var value = blob.AsSpan(at + 4, length).ToArray();
            at += 4 + length;
            return value;
        }

        _ = Next();
        var e = Next();
        var n = Next();
        return new RSAParameters { Exponent = e.SkipWhile(b => b == 0).ToArray(), Modulus = n.SkipWhile(b => b == 0).ToArray() };
    }

    [Theory]
    [InlineData("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60", "d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a")]
    [InlineData("4ccd089b28ff96da9db6c346ec114e0f5b8a319f35aba624da8cf6ed4fb8a6fb", "3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c")]
    public void Ed25519PublicKeyDerivation_MatchesRfc8032Vectors(string seedHex, string expectedHex)
    {
        // RFC 8032 section 7.1, TEST 1 and TEST 2.
        Assert.Equal(
            expectedHex,
            Convert.ToHexString(PpkEd25519.DerivePublicKey(Convert.FromHexString(seedHex))).ToLowerInvariant());
    }
}
