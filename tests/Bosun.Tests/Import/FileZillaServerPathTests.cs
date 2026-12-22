using Bosun.Import;

namespace Bosun.Tests.Import;

/// <summary><see cref="FileZillaServerPath"/> (bs-coy8.1): FileZilla's "safe path" encoding of a remote directory.</summary>
public sealed class FileZillaServerPathTests
{
    [Theory]
    [InlineData("1 0 4 home 2 me", "/home/me")]
    [InlineData("1 0 3 srv", "/srv")]
    [InlineData("1 0", "/")]
    [InlineData("0 0 3 srv", "/srv")]
    [InlineData("1 0 9 my folder", "/my folder")]
    [InlineData("1 0 3 a b 1 c", "/a b/c")]
    public void Decode_ReadsAUnixPath(string safePath, string expected)
    {
        Assert.Equal(expected, FileZillaServerPath.Decode(safePath));
    }

    [Fact]
    public void Decode_CountsLengthsInUtf16Units()
    {
        Assert.Equal("/z\u00fcrich", FileZillaServerPath.Decode("1 0 6 z\u00fcrich"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/home/me")]                  // a plain path is not the encoding
    [InlineData("2 0 4 home")]                // another server type (VMS): its separators differ
    [InlineData("3 0 4 home")]                // DOS
    [InlineData("11 0 4 home")]               // beyond the last known type
    [InlineData("1 3 abc 4 home")]            // a prefix is a VMS/MVS thing
    [InlineData("1 0 5 home")]                // segment longer than the text
    [InlineData("1 0 3 home")]                // segment not followed by a space or the end
    [InlineData("1 0 0  ")]                   // zero length segment
    [InlineData("1 0 3 a/b")]                 // a slash inside a segment is ambiguous
    [InlineData("1 0 4 home 3")]              // truncated
    [InlineData("1 0 4 home x me")]           // non-numeric length
    [InlineData("1 0 4home")]                 // missing separator
    [InlineData("1 0 3Xabc")]                 // a length not followed by a space
    [InlineData("1 1 5 3 abc")]               // a one-character prefix that would otherwise read as a segment length
    [InlineData("1")]
    [InlineData("1 ")]
    [InlineData("1 0 3 a\tb")]                // control character
    [InlineData("1 0 99999999 x")]            // absurd length
    public void Decode_ReturnsNull_WhenNotCertain(string? safePath)
    {
        Assert.Null(FileZillaServerPath.Decode(safePath));
    }
}
