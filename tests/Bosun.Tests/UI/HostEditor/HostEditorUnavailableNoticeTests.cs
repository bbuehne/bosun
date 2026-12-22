using Bosun.UI.HostEditor;

namespace Bosun.Tests.UI.HostEditor;

public sealed class HostEditorUnavailableNoticeTests
{
    [Fact]
    public void The_message_names_the_file_and_points_at_the_banner()
    {
        var text = HostEditorUnavailableNotice.Message(@"C:\somewhere\hosts.toml");

        Assert.Contains(@"C:\somewhere\hosts.toml", text, StringComparison.Ordinal);
        Assert.Contains("banner", text, StringComparison.Ordinal);
        Assert.Contains("could not be loaded", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Without_a_path_it_still_names_the_file(string? path)
    {
        Assert.Contains("hosts.toml", HostEditorUnavailableNotice.Message(path), StringComparison.Ordinal);
    }

    [Fact]
    public void The_message_does_not_tell_the_user_to_restart_anything()
    {
        Assert.DoesNotContain("restart", HostEditorUnavailableNotice.Message("x"), StringComparison.OrdinalIgnoreCase);
    }
}
