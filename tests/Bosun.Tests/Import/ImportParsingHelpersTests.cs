using Bosun.Import;

namespace Bosun.Tests.Import;

/// <summary>The small shared helpers (bs-coy8.1): registry-key unescaping, %VAR% expansion, ini reading.</summary>
public sealed class ImportParsingHelpersTests
{
    [Theory]
    [InlineData("My%20Server", "My Server")]
    [InlineData("Default%20Settings", "Default Settings")]
    [InlineData("plain", "plain")]
    [InlineData("a%2Fb", "a/b")]
    [InlineData("100%25", "100%")]
    [InlineData("bad%zzescape", "bad%zzescape")]
    [InlineData("tail%2", "tail%2")]
    [InlineData("tail%", "tail%")]
    [InlineData("%2Ehidden", ".hidden")]
    public void Unescape_UndoesPuttysPercentEscaping(string escaped, string expected)
    {
        Assert.Equal(expected, RegistryKeyEscaping.Unescape(escaped));
    }

    [Fact]
    public void Unescape_ReadsUtf8BehindTheByteOrderMark()
    {
        // WinSCP writes a non-ASCII name as BOM + UTF-8 bytes, each escaped: "Zürich" is Z, C3 BC, rich.
        Assert.Equal("Z\u00fcrich", RegistryKeyEscaping.Unescape("%EF%BB%BFZ%C3%BCrich"));
    }

    [Fact]
    public void Unescape_FallsBackToLatin1_WhenTheBytesAreNotUtf8()
    {
        Assert.Equal("Z\u00fcrich", RegistryKeyEscaping.Unescape("Z%FCrich"));
    }

    [Fact]
    public void Expand_ReplacesDefinedVariablesAndLeavesTheRest()
    {
        string? Env(string name) => name == "USERPROFILE" ? @"C:\Users\test" : null;

        Assert.Equal(@"C:\Users\test\key", EnvironmentVariableExpander.Expand(@"%USERPROFILE%\key", Env));
        Assert.Equal(@"%MISSING%\key", EnvironmentVariableExpander.Expand(@"%MISSING%\key", Env));
        Assert.Equal("50%", EnvironmentVariableExpander.Expand("50%", Env));
        Assert.Equal("%%", EnvironmentVariableExpander.Expand("%%", Env));
    }

    [Fact]
    public void IniSections_KeepsOnlyWantedKeysOfWantedSections()
    {
        var text = "\uFEFF; comment\n[Keep]\nhost = a\nPASS = SECRET-VALUE\nuser: bob\n[Drop]\nhost = z\n[Keep]\nport = 22\n";

        var (sections, truncated, any) = IniSections.Parse(
            text, "=:", name => name == "Keep",
            new HashSet<string>(["host", "user", "port"], StringComparer.OrdinalIgnoreCase), stripBackticks: false);

        Assert.False(truncated);
        Assert.True(any);
        var section = Assert.Single(sections);
        Assert.Equal(["host", "port", "user"], section.Values.Keys.Order(StringComparer.Ordinal).ToArray());
        Assert.DoesNotContain("SECRET-VALUE", section.Values.Values);
    }

    [Fact]
    public void IniSections_ReportsAFileWithNoSections()
    {
        var (sections, _, any) = IniSections.Parse(
            "just some text\nwith = lines\n", "=", _ => true, new HashSet<string>(), stripBackticks: false);

        Assert.Empty(sections);
        Assert.False(any);
    }
}
