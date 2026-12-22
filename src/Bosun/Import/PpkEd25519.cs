using System.Numerics;
using System.Security.Cryptography;

namespace Bosun.Import;

/// <summary>
/// Derives an Ed25519 public key from its 32-byte seed (RFC 8032 section 5.1.5). .NET has no
/// Ed25519, and the converter needs the derivation to check that a <c>.ppk</c>'s private half
/// belongs to its public half, so this is the textbook algorithm on <see cref="BigInteger"/>.
/// </summary>
/// <remarks>
/// Not constant-time. It runs once, on the user's own machine, on a key file the user chose to
/// convert; no remote party can observe its timing. It must never be reused to sign anything.
/// <see cref="BigInteger"/> values cannot be zeroed, so the scalar derived from the seed lingers
/// on the managed heap until it is collected.
/// </remarks>
internal static class PpkEd25519
{
    private static readonly BigInteger P = (BigInteger.One << 255) - 19;

    // The curve constant d = -121665 / 121666 (mod p).
    private static readonly BigInteger CurveD =
        Mod(-121665 * BigInteger.ModPow(121666, P - 2, P));

    // Base point, RFC 8032 section 5.1.
    private static readonly (BigInteger X, BigInteger Y) Base = (
        BigInteger.Parse("15112221349535400772501151409588531511454012693041857206046113283949847762202"),
        BigInteger.Parse("46316835694926478169428394003475163141307993866256225615783033603165251855960"));

    public const int SeedLength = 32;
    public const int PublicKeyLength = 32;

    public static byte[] DerivePublicKey(ReadOnlySpan<byte> seed)
    {
        if (seed.Length != SeedLength)
        {
            throw new ArgumentException("An Ed25519 seed is 32 bytes.", nameof(seed));
        }

        Span<byte> hash = stackalloc byte[64];
        SHA512.HashData(seed, hash);
        try
        {
            hash[0] &= 248;
            hash[31] &= 127;
            hash[31] |= 64;
            var scalar = new BigInteger(hash[..32], isUnsigned: true, isBigEndian: false);

            var (x, y) = Multiply(scalar, Base);

            var encoded = new byte[PublicKeyLength];
            y.TryWriteBytes(encoded, out _, isUnsigned: true, isBigEndian: false);
            if (!x.IsEven)
            {
                encoded[31] |= 0x80;
            }

            return encoded;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(hash);
        }
    }

    private static (BigInteger X, BigInteger Y) Multiply(BigInteger scalar, (BigInteger X, BigInteger Y) point)
    {
        var result = (X: BigInteger.Zero, Y: BigInteger.One); // the neutral element
        for (var bit = 254; bit >= 0; bit--)
        {
            result = Add(result, result);
            if (!(scalar & (BigInteger.One << bit)).IsZero)
            {
                result = Add(result, point);
            }
        }

        return result;
    }

    // The twisted Edwards addition law for a = -1, which is complete: it needs no special case for
    // doubling or for the neutral element.
    private static (BigInteger X, BigInteger Y) Add((BigInteger X, BigInteger Y) a, (BigInteger X, BigInteger Y) b)
    {
        var xx = Mod(a.X * b.X);
        var yy = Mod(a.Y * b.Y);
        var dxxyy = Mod(CurveD * xx * yy);
        var x = Mod((a.X * b.Y + b.X * a.Y) * Invert(1 + dxxyy));
        var y = Mod((yy + xx) * Invert(1 - dxxyy));
        return (x, y);
    }

    private static BigInteger Invert(BigInteger value) => BigInteger.ModPow(Mod(value), P - 2, P);

    private static BigInteger Mod(BigInteger value)
    {
        var r = value % P;
        return r.Sign < 0 ? r + P : r;
    }
}
