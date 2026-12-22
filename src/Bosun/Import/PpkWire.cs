using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Bosun.Import;

/// <summary>
/// Reads the SSH wire encodings (RFC 4251 section 5) that both PuTTY's key files and OpenSSH's
/// private keys are built from. Every read is bounds-checked and reports failure as
/// <see langword="false"/>; a hostile length prefix cannot cause an exception or an allocation.
/// </summary>
internal ref struct PpkWireReader
{
    private ReadOnlySpan<byte> _rest;

    public PpkWireReader(ReadOnlySpan<byte> data) => _rest = data;

    public readonly int Remaining => _rest.Length;

    /// <summary>Reads a <c>string</c>: a big-endian uint32 length, then that many bytes.</summary>
    public bool TryReadString(out ReadOnlySpan<byte> value)
    {
        value = default;
        if (_rest.Length < 4)
        {
            return false;
        }

        var length = BinaryPrimitives.ReadUInt32BigEndian(_rest);
        if (length > (uint)(_rest.Length - 4))
        {
            return false;
        }

        value = _rest.Slice(4, (int)length);
        _rest = _rest[(4 + (int)length)..];
        return true;
    }

    /// <summary>Reads a non-negative <c>mpint</c> and returns its magnitude with leading zero bytes
    /// removed (empty for zero). A negative value is refused: no key field is negative.</summary>
    public bool TryReadMpint(out ReadOnlySpan<byte> magnitude)
    {
        magnitude = default;
        if (!TryReadString(out var raw))
        {
            return false;
        }

        if (raw.Length > 0 && (raw[0] & 0x80) != 0)
        {
            return false;
        }

        magnitude = raw.TrimStart((byte)0);
        return true;
    }
}

/// <summary>
/// Builds SSH wire data in a buffer that is zeroed when it is disposed or outgrown, because the
/// bytes written here are private key material.
/// </summary>
internal sealed class PpkWireWriter : IDisposable
{
    private byte[] _buffer;
    private int _length;

    public PpkWireWriter(int initialCapacity = 256) => _buffer = new byte[Math.Max(initialCapacity, 16)];

    public ReadOnlySpan<byte> Written => _buffer.AsSpan(0, _length);

    public void WriteBytes(ReadOnlySpan<byte> data)
    {
        Reserve(data.Length);
        data.CopyTo(_buffer.AsSpan(_length));
        _length += data.Length;
    }

    public void WriteByte(byte value)
    {
        Reserve(1);
        _buffer[_length++] = value;
    }

    public void WriteUInt32(uint value)
    {
        Reserve(4);
        BinaryPrimitives.WriteUInt32BigEndian(_buffer.AsSpan(_length), value);
        _length += 4;
    }

    public void WriteString(ReadOnlySpan<byte> data)
    {
        WriteUInt32((uint)data.Length);
        WriteBytes(data);
    }

    public void WriteAscii(string text) => WriteString(Encoding.ASCII.GetBytes(text));

    /// <summary>Writes a non-negative integer, given as big-endian magnitude bytes, as an
    /// <c>mpint</c>: no leading zero bytes, plus one if the top bit would otherwise read as a sign.</summary>
    public void WriteMpint(ReadOnlySpan<byte> magnitude)
    {
        magnitude = magnitude.TrimStart((byte)0);
        var needsSignByte = magnitude.Length > 0 && (magnitude[0] & 0x80) != 0;
        WriteUInt32((uint)(magnitude.Length + (needsSignByte ? 1 : 0)));
        if (needsSignByte)
        {
            WriteByte(0);
        }

        WriteBytes(magnitude);
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_buffer);
        _length = 0;
    }

    private void Reserve(int extra)
    {
        if (_buffer.Length - _length >= extra)
        {
            return;
        }

        var grown = new byte[Math.Max(_buffer.Length * 2, _length + extra)];
        _buffer.AsSpan(0, _length).CopyTo(grown);
        CryptographicOperations.ZeroMemory(_buffer);
        _buffer = grown;
    }
}
