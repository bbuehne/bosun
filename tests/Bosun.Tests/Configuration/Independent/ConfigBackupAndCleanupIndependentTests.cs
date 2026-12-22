using System.Text;
using Bosun.Configuration;
using Bosun.Tests.Configuration.Fakes;

namespace Bosun.Tests.Configuration.Independent;

/// <summary>
/// bs-425x, written from the requirement "each successful save or delete leaves exactly one
/// <c>hosts.toml.bak</c> with the exact previous bytes; if it cannot be made the save is refused and the
/// file is unchanged; no temp files are left on any path" (ADR-019).
/// </summary>
public sealed class ConfigBackupAndCleanupIndependentTests
{
    private const string NonAscii = "B\u00FCro \u6570\u636E \U0001F680";

    private static HostConfig Added => ConfigChangeRig.Host("added", "P:");

    /// <summary>Catches: a backup written from decoded text (it would lose the byte order mark, the line
    /// endings or the encoding), and non-ASCII text damaged by the save itself.</summary>
    [Theory]
    [InlineData("utf-8", false, "\n")]
    [InlineData("utf-8", true, "\n")]
    [InlineData("utf-8", true, "\r\n")]
    [InlineData("utf-8", false, "\r\n")]
    [InlineData("utf-16", true, "\r\n")]
    public async Task TheBackupIsByteForByteTheFileThatWasReplaced(string encodingName, bool mark, string newline)
    {
        Encoding encoding = encodingName == "utf-8" ? new UTF8Encoding(mark) : new UnicodeEncoding(false, mark);
        var text = (ConfigChangeRig.BaseText + "# " + NonAscii + "\n" + ConfigChangeRig.HostToml("office", "O:", NonAscii))
            .ReplaceLineEndings(newline);
        byte[] original = [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];
        using var rig = ConfigChangeRig.Start(original);

        ConfigChangeRig.AssertSucceeded(await rig.Writer.SaveHostAsync(Added, HostSaveMode.Add));
        Assert.Equal(original, rig.BackupBytes);
        Assert.Equal(NonAscii, rig.ConfigOnDisk.Hosts["office"].DisplayName);

        var saved = rig.ConfigBytes;
        ConfigChangeRig.AssertSucceeded(await rig.Writer.DeleteHostAsync("nas"));
        Assert.Equal(saved, rig.BackupBytes);
        Assert.Equal(["added", "office"], rig.ConfigOnDisk.Hosts.Keys.Order());
        Assert.Empty(rig.Strays);
    }

    /// <summary>Catches: a save that goes ahead without a backup, or damages the old one, when the old
    /// backup cannot be replaced.</summary>
    [Theory]
    [InlineData("locked")]
    [InlineData("held without delete sharing")]
    [InlineData("read-only")]
    public async Task WhenTheOldBackupCannotBeReplaced_NothingChanges(string how)
    {
        using var rig = ConfigChangeRig.Start();
        File.WriteAllText(rig.BackupPath, "# an earlier backup\n");
        var file = rig.ConfigBytes;
        var backup = rig.BackupBytes;
        FileStream? holder = null;
        switch (how)
        {
            case "locked":
                holder = new FileStream(rig.BackupPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                break;
            case "read-only":
                File.SetAttributes(rig.BackupPath, FileAttributes.ReadOnly);
                break;
            default:
                holder = new FileStream(rig.BackupPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                break;
        }

        var save = await rig.Writer.SaveHostAsync(Added, HostSaveMode.Add);
        var delete = await rig.Writer.DeleteHostAsync("nas");
        holder?.Dispose();

        rig.AssertRefusedClearly(save);
        rig.AssertRefusedClearly(delete);
        Assert.Contains(".bak", save.Error, StringComparison.Ordinal);
        Assert.Equal(file, rig.ConfigBytes);
        Assert.Equal(backup, rig.BackupBytes);
        Assert.Equal(["nas"], rig.Store.Current.Hosts.Keys);
        Assert.Empty(rig.Changes);
        Assert.Empty(rig.Strays);
    }

    /// <summary>Catches: reporting success, or damaging the file, when hosts.toml itself is read-only.</summary>
    [Fact]
    public async Task WhenTheFileIsReadOnly_ASaveEitherFailsCleanlyOrWorksCompletely()
    {
        using var rig = ConfigChangeRig.Start();
        var file = rig.ConfigBytes;
        File.SetAttributes(rig.ConfigPath, FileAttributes.ReadOnly);

        var result = await rig.Writer.SaveHostAsync(Added, HostSaveMode.Add);

        Assert.Empty(rig.Strays);
        if (result.Succeeded)
        {
            Assert.Equal(file, rig.BackupBytes);
            Assert.True(rig.ConfigOnDisk.Hosts.ContainsKey("added"));
        }
        else
        {
            rig.AssertRefusedClearly(result);
            Assert.Equal(file, rig.ConfigBytes);
            Assert.Equal(["nas"], rig.Store.Current.Hosts.Keys);
        }
    }

    /// <summary>Copying a read-only file copies the attribute, and a read-only file can be neither replaced
    /// nor deleted. Catches: temp copies of the config piling up with each try.</summary>
    [Fact]
    public async Task RepeatedSavesOfAReadOnlyFile_LeaveNoTempFiles()
    {
        using var rig = ConfigChangeRig.Start();
        File.SetAttributes(rig.ConfigPath, FileAttributes.ReadOnly);

        for (var i = 0; i < 3; i++)
        {
            await rig.Writer.SaveHostAsync(Added, HostSaveMode.Add);
        }

        Assert.Empty(rig.Strays);
    }

    /// <summary>Catches: a failed save leaving behind a read-only backup of Bosun's own making that then
    /// refuses every later save.</summary>
    [Fact]
    public async Task OnceTheFileIsNoLongerReadOnly_SavesWork()
    {
        using var rig = ConfigChangeRig.Start();
        var file = rig.ConfigBytes;
        File.SetAttributes(rig.ConfigPath, FileAttributes.ReadOnly);
        await rig.Writer.SaveHostAsync(Added, HostSaveMode.Add);
        File.SetAttributes(rig.ConfigPath, FileAttributes.Normal);

        ConfigChangeRig.AssertSucceeded(await rig.Writer.SaveHostAsync(ConfigChangeRig.Host("second", "S:"), HostSaveMode.Add));
        Assert.True(rig.ConfigOnDisk.Hosts.ContainsKey("second"));
        Assert.NotEqual(file, rig.ConfigBytes);
    }

    /// <summary>
    /// ADR-019: the backup "holds the file as it was before the latest save". Catches: a save that then
    /// fails replacing that backup with a copy of the current file, which throws away the only copy of the
    /// version before the latest save that did succeed.
    /// </summary>
    [Fact]
    public async Task ASaveThatCannotReplaceTheFile_LeavesTheEarlierBackupAlone()
    {
        using var rig = ConfigChangeRig.Start();
        ConfigChangeRig.AssertSucceeded(await rig.Writer.SaveHostAsync(Added, HostSaveMode.Add));
        var file = rig.ConfigBytes;
        HostConfigWriteResult result;
        using (new FileStream(rig.ConfigPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            result = await rig.Writer.SaveHostAsync(ConfigChangeRig.Host("second", "S:"), HostSaveMode.Add);
        }

        rig.AssertRefusedClearly(result);
        Assert.Equal(file, rig.ConfigBytes);
        Assert.Empty(rig.Strays);
        Assert.Equal(ConfigChangeRig.BaseText, File.ReadAllText(rig.BackupPath));
    }

    public enum Stage
    {
        BeforeItStarts,
        Validation,
        LastLook,
        BackupRetry,
        ReplaceRetry,
    }

    /// <summary>Catches: a cancelled save leaving a temp file or a changed file, updating the store without
    /// the file, or blocking the next save.</summary>
    [Theory]
    [InlineData(Stage.BeforeItStarts)]
    [InlineData(Stage.Validation)]
    [InlineData(Stage.LastLook)]
    [InlineData(Stage.BackupRetry)]
    [InlineData(Stage.ReplaceRetry)]
    public async Task CancellingASaveMidway_IsAllOrNothing(Stage stage)
    {
        using var rig = ConfigChangeRig.Start();
        File.WriteAllText(rig.BackupPath, "# an earlier backup\n");
        var file = rig.ConfigBytes;
        var backup = rig.BackupBytes;
        using var cancel = new CancellationTokenSource();
        FileStream? holder = null;
        rig.Reader.ResetCount();
        switch (stage)
        {
            case Stage.BeforeItStarts:
                cancel.Cancel();
                break;
            case Stage.Validation:
                rig.OnceDuringValidation(cancel.Cancel);
                break;
            case Stage.LastLook:
                rig.Reader.BeforeRead(2, cancel.Cancel);
                break;
            default:
                holder = new FileStream(
                    stage == Stage.BackupRetry ? rig.BackupPath : rig.ConfigPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                rig.WriterTime.BeforeDelayCompletes = _ => cancel.Cancel();
                break;
        }

        var succeeded = false;
        try
        {
            succeeded = (await rig.Writer.SaveHostAsync(Added, HostSaveMode.Add, cancel.Token)).Succeeded;
        }
        catch (OperationCanceledException)
        {
        }

        holder?.Dispose();
        rig.WriterTime.BeforeDelayCompletes = null;
        Assert.True(cancel.IsCancellationRequested, "the stage was never reached");
        Assert.Empty(rig.Strays);
        Assert.Equal(succeeded, rig.Store.Current.Hosts.ContainsKey("added"));
        if (succeeded)
        {
            Assert.Equal(file, rig.BackupBytes);
            Assert.True(rig.ConfigOnDisk.Hosts.ContainsKey("added"));
            return;
        }

        Assert.Equal(file, rig.ConfigBytes);
        if (stage != Stage.ReplaceRetry)
        {
            // For the replace, see ASaveThatCannotReplaceTheFile_LeavesTheEarlierBackupAlone.
            Assert.Equal(backup, rig.BackupBytes);
        }

        ConfigChangeRig.AssertSucceeded(await rig.Writer.SaveHostAsync(Added, HostSaveMode.Add));
        Assert.Equal(file, rig.BackupBytes);
        Assert.Empty(rig.Strays);
    }

    /// <summary>Catches: a save cancelled while it waits for a reload writing anyway, or staying stuck.</summary>
    [Fact]
    public async Task CancellingASaveThatIsWaitingForAReload_WritesNothing()
    {
        using var rig = ConfigChangeRig.Start();
        var edit = ConfigChangeRig.BaseText + ConfigChangeRig.HostToml("outside", "Q:");
        File.WriteAllText(rig.ConfigPath, edit);
        rig.Watcher.RaiseChanged();
        using var cancel = new CancellationTokenSource();
        var save = rig.Writer.SaveHostAsync(Added, HostSaveMode.Add, cancel.Token);
        Assert.False(save.IsCompleted);

        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => save.WaitAsync(FakeTimeDriver.HangGuard));
        rig.Time.Advance(ConfigChangeRig.WholeReload);
        Assert.Equal(edit, File.ReadAllText(rig.ConfigPath));
        Assert.Null(rig.BackupBytes);
        Assert.Empty(rig.Strays);
    }
}
