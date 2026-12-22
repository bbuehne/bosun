using Bosun.Configuration;
using Bosun.Tests.Configuration.Fakes;

namespace Bosun.Tests.Configuration.Independent;

/// <summary>
/// bs-425x, written from the requirement "the real watcher reports in-place, rename-over and File.Replace
/// saves, and nothing for hosts.toml.bak or temp files". The production watcher drives the production store
/// on a temp file. Only the arrival of a file-system event is waited for in real time, and that wait is
/// bounded; the debounce runs on fake time.
/// </summary>
public sealed class RealConfigWatcherIndependentTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    public enum SaveStyle
    {
        InPlace,
        RenameOver,
        FileReplace,
        FileReplaceKeepingABackup,
    }

    private static void SaveAs(ConfigChangeRig rig, SaveStyle style, string text)
    {
        if (style == SaveStyle.InPlace)
        {
            File.WriteAllText(rig.ConfigPath, text);
            return;
        }

        var temp = Path.Combine(rig.DirectoryPath, "editor-" + Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllText(temp, text);
        switch (style)
        {
            case SaveStyle.RenameOver:
                File.Move(temp, rig.ConfigPath, overwrite: true);
                break;
            case SaveStyle.FileReplace:
                File.Replace(temp, rig.ConfigPath, destinationBackupFileName: null);
                break;
            default:
                File.Replace(temp, rig.ConfigPath, rig.ConfigPath + "~");
                break;
        }
    }

    /// <summary>Lets each reload an event asks for run, until <paramref name="done"/>. The changes themselves
    /// were complete before this was called, so no reload can see half of one.</summary>
    private static async Task ReloadUntil(ConfigChangeRig rig, Func<bool> done)
    {
        using var timeout = new CancellationTokenSource(Bound);
        while (!done())
        {
            await rig.Time.WhenActiveTimerCountAtLeastAsync(1).WaitAsync(timeout.Token);
            rig.Time.Advance(ConfigChangeRig.WholeReload);
        }
    }

    /// <summary>Catches: a class of saves the watcher does not see, and an undo back to Bosun's own text
    /// taken for the echo of its save.</summary>
    [Theory]
    [InlineData(SaveStyle.InPlace)]
    [InlineData(SaveStyle.RenameOver)]
    [InlineData(SaveStyle.FileReplace)]
    [InlineData(SaveStyle.FileReplaceKeepingABackup)]
    public async Task AnEditAndItsUndo_AreBothLoaded_HoweverTheEditorSaves(SaveStyle style)
    {
        using var rig = ConfigChangeRig.StartWithRealWatcher();
        ConfigChangeRig.AssertSucceeded(await rig.Writer.SaveHostAsync(ConfigChangeRig.Host("added", "P:"), HostSaveMode.Add));
        var written = File.ReadAllText(rig.ConfigPath);

        SaveAs(rig, style, written + ConfigChangeRig.HostToml("outside", "Q:"));
        await ReloadUntil(rig, () => rig.Store.Current.Hosts.ContainsKey("outside"));

        SaveAs(rig, style, written);
        await ReloadUntil(rig, () => !rig.Store.Current.Hosts.ContainsKey("outside"));

        // The save, the edit, the undo: nothing else, however many events they raised.
        Assert.Equal(3, rig.Changes.Count);
        Assert.Empty(rig.Failures);
    }

    /// <summary>Catches: a bad edit whose undo is not seen, or seen and ignored, so that nothing tells the
    /// health issue the failure is over.</summary>
    [Theory]
    [InlineData(SaveStyle.InPlace)]
    [InlineData(SaveStyle.RenameOver)]
    [InlineData(SaveStyle.FileReplace)]
    public async Task ABadEditAndItsUndo_RecordAndThenClearTheFailure(SaveStyle style)
    {
        using var rig = ConfigChangeRig.StartWithRealWatcher();
        ConfigChangeRig.AssertSucceeded(await rig.Writer.SaveHostAsync(ConfigChangeRig.Host("added", "P:"), HostSaveMode.Add));
        var written = File.ReadAllText(rig.ConfigPath);

        SaveAs(rig, style, "not = = toml\n");
        await ReloadUntil(rig, () => rig.Failures.Count > 0);
        SaveAs(rig, style, written);
        await ReloadUntil(rig, () => rig.Changes.Count == 2);

        Assert.Equal(["added", "nas"], rig.Changes[^1].Hosts.Keys.Order());
    }

    /// <summary>
    /// Catches: a watcher filter wide enough to see the backup, Bosun's temp files or an editor's. A second,
    /// unfiltered watcher on the same directory shows when Windows has reported those changes, so the
    /// silence is measured after they happened and not after a guessed delay.
    /// </summary>
    [Fact]
    public async Task ChangesToNeighbouringFiles_AreNotReported()
    {
        var directory = ConfigChangeRig.NewDirectory();
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "hosts.toml");
            File.WriteAllText(path, "# original\n");
            using var watcher = new FileSystemConfigWatcher(path);
            var count = 0;
            var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            watcher.Changed += () =>
            {
                Interlocked.Increment(ref count);
                reported.TrySetResult();
            };
            using var everything = new FileSystemWatcher(directory) { NotifyFilter = NotifyFilters.FileName };
            var lastNeighbour = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            everything.Created += (_, e) =>
            {
                if (e.Name == "last-neighbour")
                {
                    lastNeighbour.TrySetResult();
                }
            };
            everything.EnableRaisingEvents = true;

            string[] neighbours =
                ["hosts.toml.bak", ".hosts.toml.tmp-1", ".hosts.toml.bak-tmp-1", "hosts.toml~", "hosts.toml.tmp", "xhosts.toml"];
            foreach (var name in neighbours)
            {
                var neighbour = Path.Combine(directory, name);
                File.WriteAllText(neighbour + ".new", "1");
                File.Move(neighbour + ".new", neighbour);
                File.AppendAllText(neighbour, "2");
                File.Copy(path, neighbour, overwrite: true);
            }

            File.WriteAllText(Path.Combine(directory, "last-neighbour"), "x");
            await lastNeighbour.Task.WaitAsync(Bound);
            Assert.Equal(0, Volatile.Read(ref count));

            // The watcher was alive all along.
            File.Move(path, path + ".old");
            await reported.Task.WaitAsync(Bound);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
