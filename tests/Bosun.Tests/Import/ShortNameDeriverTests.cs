using Bosun.Import;

namespace Bosun.Tests.Import;

/// <summary>
/// <see cref="ShortNameDeriver"/> (bs-ww9.9, generalised by bs-coy8.3): a label such as "Home Server"
/// becomes "home-server". The label is passed whole; nothing is stripped as an extension.
/// </summary>
public sealed class ShortNameDeriverTests
{
    [Theory]
    [InlineData("HomeServer", "homeserver")]
    [InlineData("mediaserver", "mediaserver")]
    [InlineData("Media Server", "media-server")]
    [InlineData("UPPER_CASE-Name123", "upper-case-name123")]
    [InlineData("  spaced out  ", "spaced-out")]
    [InlineData("web.example.net", "web-example-net")]
    public void Derive_LowercasesAndCleansTheLabel(string label, string expected)
    {
        Assert.Equal(expected, ShortNameDeriver.Derive(label));
    }

    [Fact]
    public void Derive_KeepsTheWholeLabel_NotTreatingADotAsAnExtension()
    {
        // The Bitvise-only version ran the argument through Path.GetFileNameWithoutExtension, which
        // turned "web.example" into "web" and made two different connections suggest the same name.
        Assert.Equal("web-example", ShortNameDeriver.Derive("web.example"));
        Assert.NotEqual(ShortNameDeriver.Derive("web.example"), ShortNameDeriver.Derive("web.other"));
    }

    [Fact]
    public void Derive_FallsBackToAPlaceholder_WhenNothingAlphanumericSurvives()
    {
        Assert.Equal("imported-host", ShortNameDeriver.Derive("----"));
        Assert.Equal("imported-host", ShortNameDeriver.Derive("!!!"));
        Assert.Equal("imported-host", ShortNameDeriver.Derive("\u00e9\u00e8"));
    }

    [Fact]
    public void Derive_NeverProducesLeadingOrTrailingHyphens()
    {
        var result = ShortNameDeriver.Derive("-- weird -- name --");

        Assert.False(result.StartsWith('-'));
        Assert.False(result.EndsWith('-'));
    }

    [Fact]
    public void Derive_ThrowsArgumentNullException_ForNullLabel()
    {
        Assert.Throws<ArgumentNullException>(() => ShortNameDeriver.Derive(null!));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Derive_ThrowsArgumentException_ForBlankLabel(string label)
    {
        Assert.Throws<ArgumentException>(() => ShortNameDeriver.Derive(label));
    }
}
