using Bosun.Configuration;
using Bosun.UI.HostEditor;

namespace Bosun.Tests.UI.HostEditor;

/// <summary>bs-gc9t: Cancel, Esc and the close button ask before discarding only when something was changed.</summary>
public sealed class HostEditorDiscardPromptTests
{
    private static HostFormModel Form() => new()
    {
        Key = "nas",
        IsNewHost = false,
        DisplayName = "NAS",
        Hostname = "nas.example.internal",
        Port = "22",
        User = "someuser",
        IdentityFile = "~/.ssh/id_ed25519",
        Mode = MountMode.Persistent,
        Drive = "P:",
        RemotePath = "/srv",
        VfsCacheMode = "writes",
        IdleUnmountSeconds = "0",
        Autostart = false,
        Reconnect = true,
        Tmux = false,
        TmuxSession = string.Empty,
        TabColor = string.Empty,
        ColorScheme = string.Empty,
        ProbeIntervalSeconds = "60",
        DeepProbe = true,
    };

    [Fact]
    public void A_form_nobody_touched_has_nothing_to_discard()
    {
        Assert.True(HostEditorDiscardPrompt.NothingToDiscard(Form(), Form()));
    }

    public static TheoryData<string, Action<HostFormModel>> Edits => new()
    {
        { "key", f => f.Key = "other" },
        { "is-new", f => f.IsNewHost = true },
        { "display name", f => f.DisplayName = "NAS 2" },
        { "hostname", f => f.Hostname = "elsewhere.example.internal" },
        { "port", f => f.Port = "2222" },
        { "user", f => f.User = "someone" },
        { "identity file", f => f.IdentityFile = "~/.ssh/other" },
        { "mode", f => f.Mode = MountMode.None },
        { "drive", f => f.Drive = "Q:" },
        { "remote path", f => f.RemotePath = "/srv/x" },
        { "cache mode", f => f.VfsCacheMode = "full" },
        { "idle", f => f.IdleUnmountSeconds = "30" },
        { "autostart", f => f.Autostart = true },
        { "reconnect", f => f.Reconnect = false },
        { "tmux", f => f.Tmux = true },
        { "tmux session", f => f.TmuxSession = "main" },
        { "tab colour", f => f.TabColor = "#112233" },
        { "colour scheme", f => f.ColorScheme = "One Half Dark" },
        { "probe interval", f => f.ProbeIntervalSeconds = "30" },
        { "deep probe", f => f.DeepProbe = false },
        { "a stray space", f => f.Hostname += " " },
    };

    [Theory]
    [MemberData(nameof(Edits))]
    public void Changing_any_one_field_means_there_is_something_to_discard(string field, Action<HostFormModel> edit)
    {
        var current = Form();
        edit(current);

        Assert.False(HostEditorDiscardPrompt.NothingToDiscard(Form(), current), field);
    }

    [Fact]
    public void Typing_something_and_then_putting_it_back_leaves_nothing_to_discard()
    {
        var current = Form();
        current.Hostname = "typo";
        current.Hostname = Form().Hostname;

        Assert.True(HostEditorDiscardPrompt.NothingToDiscard(Form(), current));
    }

    [Fact]
    public void The_question_says_nothing_was_saved()
    {
        Assert.Contains("Nothing has been saved", HostEditorDiscardPrompt.Message, StringComparison.Ordinal);
    }
}
