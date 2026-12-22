using Bosun.Configuration;
using Bosun.Tests.Configuration.Fakes;

namespace Bosun.Tests.Configuration.Independent;

/// <summary>
/// bs-425x, written from the requirement "Bosun's own save is not reprocessed, however many events it
/// raises; undoing an outside edit back to the text Bosun last wrote reloads, and clears a reload failure",
/// and from the older bs-kj5 and bs-0vp protections, which must still hold.
/// </summary>
public sealed class ConfigReloadAfterSaveIndependentTests
{
    private static HostConfig Added => ConfigChangeRig.Host("added", "P:");

    /// <summary>An edit, its undo and a save inside one debounce window. Catches: the save being refused for
    /// a change that no longer exists, or answered before the pending reload is.</summary>
    [Fact]
    public async Task ASaveRightAfterAnEditAndItsUndo_WaitsAndThenSucceeds()
    {
        using var rig = ConfigChangeRig.Start();
        ConfigChangeRig.AssertSucceeded(await rig.Writer.SaveHostAsync(Added, HostSaveMode.Add));
        var written = File.ReadAllText(rig.ConfigPath);
        File.WriteAllText(rig.ConfigPath, written + "\n# a thought\n");
        rig.Watcher.RaiseChanged();
        File.WriteAllText(rig.ConfigPath, written);
        rig.Watcher.RaiseChanged();

        var save = rig.Writer.SaveHostAsync(ConfigChangeRig.Host("second", "S:"), HostSaveMode.Add);
        Assert.False(save.IsCompleted, "the save did not wait for the pending reload");
        rig.Time.Advance(ConfigChangeRig.WholeReload);

        ConfigChangeRig.AssertSucceeded(await save.WaitAsync(FakeTimeDriver.HangGuard));
        Assert.Equal(["added", "nas", "second"], rig.ConfigOnDisk.Hosts.Keys.Order());
        Assert.Equal(written, File.ReadAllText(rig.BackupPath));
        Assert.Equal(2, rig.Changes.Count);
    }

    /// <summary>An undo of a bad edit back to the file as loaded, which has a key Bosun does not know.
    /// Catches: the recovery that clears a reload failure also clearing the unknown keys, so that the next
    /// save deletes them (bs-0vp).</summary>
    [Fact]
    public async Task UndoingABadEditBackToAFileWithUnknownKeys_StillRefusesSaves()
    {
        var text = ConfigChangeRig.BaseText + "\n[newer_table]\nx = 1\n";
        using var rig = ConfigChangeRig.Start(text);
        File.WriteAllText(rig.ConfigPath, "this is not toml = = =\n");
        rig.RaiseAndReload();
        Assert.Single(rig.Failures);
        var refused = await rig.Writer.SaveHostAsync(Added, HostSaveMode.Add);
        rig.AssertRefusedClearly(refused);
        Assert.Contains(rig.Failures[0].Errors[0], refused.Error, StringComparison.Ordinal);

        File.WriteAllText(rig.ConfigPath, text);
        rig.RaiseAndReload();
        var result = await rig.Writer.SaveHostAsync(Added, HostSaveMode.Add);

        rig.AssertRefusedClearly(result);
        Assert.Contains("newer_table", result.Error, StringComparison.Ordinal);
        Assert.Equal(text, File.ReadAllText(rig.ConfigPath));
        Assert.Null(rig.BackupBytes);
    }

    /// <summary>
    /// A reload reads the file just before a save replaces it, and finishes just after. Catches: the store
    /// going back to the configuration from before the save, which would drop the new host (and drain a
    /// drive) until another event arrives.
    /// </summary>
    [Fact]
    public async Task AReloadThatReadTheFileBeforeASave_DoesNotUndoTheSaveInTheStore()
    {
        using var rig = ConfigChangeRig.Start();
        using var read = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Task? reload = null;
        rig.OnceDuringValidation(() =>
        {
            // Something touched the file without changing it. The reload makes the next read.
            rig.Reader.ResetCount();
            rig.Reader.AfterRead(1, () =>
            {
                read.Set();
                release.Wait(FakeTimeDriver.HangGuard);
            });
            rig.Watcher.RaiseChanged();
            reload = Task.Run(() => rig.Time.Advance(ConfigChangeRig.WholeReload));
            Assert.True(read.Wait(FakeTimeDriver.HangGuard));
        });

        var result = await rig.Writer.SaveHostAsync(Added, HostSaveMode.Add);
        release.Set();
        await reload!.WaitAsync(FakeTimeDriver.HangGuard);

        ConfigChangeRig.AssertSucceeded(result);
        Assert.Contains("added", rig.ConfigOnDisk.Hosts.Keys);
        Assert.Contains("added", rig.Store.Current.Hosts.Keys);
        Assert.Single(rig.Changes);
    }

    /// <summary>
    /// A program writing in place holds the file, so the reload's read fails, and its next write raises
    /// another event while that read is failing. Catches: the retry cancelling the newer event's timer and
    /// then not counting as its outcome, which leaves every later save waiting for ever.
    /// </summary>
    [Fact]
    public async Task AnEventDuringAFailingRead_DoesNotLeaveSavesWaitingForEver()
    {
        using var rig = ConfigChangeRig.Start();
        rig.Reader.ResetCount();
        rig.Reader.BeforeRead(1, () =>
        {
            rig.Watcher.RaiseChanged();
            throw new IOException("The process cannot access the file because it is being used by another process.");
        });
        rig.RaiseAndReload();
        rig.Time.Advance(ConfigChangeRig.WholeReload);

        using var cancel = new CancellationTokenSource();
        var save = rig.Writer.SaveHostAsync(Added, HostSaveMode.Add, cancel.Token);

        // The delay only bounds a test that is already failing.
        var answered = await Task.WhenAny(save, Task.Delay(FakeTimeDriver.HangGuard)) == save;
        if (!answered)
        {
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => save);
        }

        Assert.True(answered, "the save is still waiting for a reload although no reload is scheduled");
        ConfigChangeRig.AssertSucceeded(await save);
    }
}
