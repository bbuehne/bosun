using System.Text.RegularExpressions;
using Bosun.UI;
using Bosun.UI.HostEditor;

namespace Bosun.Tests.UI;

/// <summary>bs-gc9t: an exit never waits for a window's Closing question. The flag is set before the application
/// is asked to shut down, every route goes through the one seam, and the editor's close rules put the exit first.</summary>
public sealed class ApplicationExitTests
{
    [Fact]
    public void Nothing_is_exiting_until_someone_says_so()
    {
        Assert.False(new ApplicationExit(_ => { }).IsExiting);
    }

    [Fact]
    public void Shutdown_marks_the_exit_before_the_application_is_asked_to_close_its_windows()
    {
        ApplicationExit? exit = null;
        bool? flagWhenWindowsWereClosed = null;
        int? code = null;
        exit = new ApplicationExit(c =>
        {
            flagWhenWindowsWereClosed = exit!.IsExiting;
            code = c;
        });

        exit.Shutdown(-1);

        Assert.True(flagWhenWindowsWereClosed);
        Assert.Equal(-1, code);
        Assert.True(exit.IsExiting);
    }

    [Fact]
    public void Shutdown_defaults_to_exit_code_zero()
    {
        int? code = null;
        new ApplicationExit(c => code = c).Shutdown();

        Assert.Equal(0, code);
    }

    [Fact]
    public void The_flag_is_set_even_if_the_shutdown_call_throws()
    {
        var exit = new ApplicationExit(_ => throw new InvalidOperationException("boom"));

        Assert.Throws<InvalidOperationException>(() => exit.Shutdown());

        Assert.True(exit.IsExiting);
    }

    [Fact]
    public void MarkExiting_is_enough_for_the_paths_that_shut_down_some_other_way()
    {
        var shutdowns = 0;
        var exit = new ApplicationExit(_ => shutdowns++);

        exit.MarkExiting();
        exit.MarkExiting();

        Assert.True(exit.IsExiting);
        Assert.Equal(0, shutdowns);
    }

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, true, false)]
    [InlineData(true, false, false, true)]
    public void While_the_application_is_exiting_the_editor_closes_without_asking_or_waiting(
        bool exiting, bool saving, bool saved, bool nothingToDiscard)
    {
        Assert.Equal(
            HostEditorDiscardPrompt.CloseAction.Allow,
            HostEditorDiscardPrompt.DecideOnClose(exiting, saving, saved, nothingToDiscard));
    }

    [Fact]
    public void A_save_in_flight_blocks_the_close_when_nothing_is_exiting()
    {
        Assert.Equal(
            HostEditorDiscardPrompt.CloseAction.Block,
            HostEditorDiscardPrompt.DecideOnClose(false, saveInFlight: true, savedJustNow: false, nothingToDiscard: false));
    }

    [Fact]
    public void Edits_are_asked_about_only_when_nothing_is_exiting_saving_or_saved()
    {
        Assert.Equal(
            HostEditorDiscardPrompt.CloseAction.AskToDiscard,
            HostEditorDiscardPrompt.DecideOnClose(false, false, false, nothingToDiscard: false));
        Assert.Equal(
            HostEditorDiscardPrompt.CloseAction.Allow,
            HostEditorDiscardPrompt.DecideOnClose(false, false, savedJustNow: true, nothingToDiscard: false));
        Assert.Equal(
            HostEditorDiscardPrompt.CloseAction.Allow,
            HostEditorDiscardPrompt.DecideOnClose(false, false, false, nothingToDiscard: true));
    }

    // ------------------------------------------------------------------------------------------
    // The seam cannot be bypassed by a later route
    // ------------------------------------------------------------------------------------------

    // Application.Shutdown, called as Application.Current?.Shutdown(, app.Shutdown(, or bare Shutdown( inside App.
    // BeginShutdown( and RequestShutdown( have a word character before "Shutdown" and do not match.
    private static readonly Regex DirectShutdown = new(@"(?<![\w])(\.|\?\.)?Shutdown\(", RegexOptions.Compiled);

    [Fact]
    public void No_source_file_shuts_the_application_down_except_through_ApplicationExit()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Bosun.sln")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);

        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(dir!.FullName, "src", "Bosun"), "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(dir.FullName, file);
            if (relative.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || relative.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || Path.GetFileName(file) == "ApplicationExit.cs")
            {
                continue;
            }

            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].TrimStart();
                if (line.StartsWith("//", StringComparison.Ordinal) || line.StartsWith('*'))
                {
                    continue;
                }

                if (DirectShutdown.IsMatch(line) && !line.Contains("ApplicationExit.Current.Shutdown(", StringComparison.Ordinal))
                {
                    offenders.Add($"{relative}:{i + 1}: {line}");
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            "Application.Shutdown must be called through ApplicationExit.Current.Shutdown so the editor stands aside:"
            + Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }
}
