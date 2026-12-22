using System.Text;
using Bosun.Configuration;
using Bosun.Tests.Configuration.Fakes;

namespace Bosun.Tests.Configuration.Independent;

/// <summary>
/// bs-425x, written from the requirement "a save is refused when the disk differs from the exact text it
/// was built from; no outside edit may ever be lost silently" (ADR-019). The outside edit is landed at
/// every point of a save that can be reached without a race.
/// </summary>
public sealed class OutsideEditDuringSaveIndependentTests
{
    private static readonly string OutsideEdit = ConfigChangeRig.BaseText + ConfigChangeRig.HostToml("outside", "Q:");

    public enum Operation
    {
        Save,
        Delete,
    }

    public enum Edit
    {
        Valid,
        Invalid,
        UnknownKey,
        Emptied,
        Deleted,
    }

    private static Task<HostConfigWriteResult> Run(ConfigChangeRig rig, Operation operation) =>
        operation == Operation.Save
            ? rig.Writer.SaveHostAsync(ConfigChangeRig.Host("added", "P:"), HostSaveMode.Update)
            : rig.Writer.DeleteHostAsync("nas");

    private static byte[]? Apply(ConfigChangeRig rig, Edit edit)
    {
        if (edit == Edit.Deleted)
        {
            File.Delete(rig.ConfigPath);
            return null;
        }

        File.WriteAllText(rig.ConfigPath, edit switch
        {
            Edit.Valid => OutsideEdit,
            Edit.Invalid => OutsideEdit.Replace("\"Q:\"", "\"N:\"", StringComparison.Ordinal),
            Edit.UnknownKey => OutsideEdit + "\n[newer_table]\nx = 1\n",
            _ => string.Empty,
        });
        return File.ReadAllBytes(rig.ConfigPath);
    }

    /// <summary>A rig whose file is <see cref="ConfigChangeRig.BaseText"/> as an outside edit left it, with a
    /// backup already there from an earlier save, so a refused save can be seen to leave it alone.</summary>
    private static async Task<ConfigChangeRig> StartWithABackup()
    {
        var rig = ConfigChangeRig.Start();
        ConfigChangeRig.AssertSucceeded(await rig.Writer.SaveHostAsync(ConfigChangeRig.Host("first", "F:"), HostSaveMode.Add));
        File.WriteAllText(rig.ConfigPath, ConfigChangeRig.BaseText + "# later\n");
        rig.RaiseAndReload();
        return rig;
    }

    /// <summary>The one rule: a refused operation leaves the edit and the backup exactly as they were; a
    /// successful one contains the edit and has backed it up.</summary>
    private static void AssertEditSurvived(
        ConfigChangeRig rig, Operation operation, Edit edit, byte[]? edited, byte[]? backupBefore, HostConfigWriteResult result)
    {
        Assert.Empty(rig.Strays);
        if (!result.Succeeded)
        {
            rig.AssertRefusedClearly(result);
            Assert.Equal(edited, rig.ConfigBytes);
            Assert.Equal(backupBefore, rig.BackupBytes);
            return;
        }

        Assert.Equal(Edit.Valid, edit);
        var onDisk = rig.ConfigOnDisk;
        Assert.Contains("outside", onDisk.Hosts.Keys);
        Assert.Equal(operation == Operation.Save, onDisk.Hosts.ContainsKey("added"));
        Assert.Equal(operation == Operation.Save, onDisk.Hosts.ContainsKey("nas"));
        Assert.Equal(edited, rig.BackupBytes);
    }

    public static TheoryData<Operation, Edit, bool> EveryEdit()
    {
        var data = new TheoryData<Operation, Edit, bool>();
        foreach (var operation in Enum.GetValues<Operation>())
        {
            foreach (var edit in Enum.GetValues<Edit>())
            {
                data.Add(operation, edit, false);
                data.Add(operation, edit, true);
            }
        }

        return data;
    }

    /// <summary>Catches: a missing, or wrongly based, check at any read the save makes. The sweep finds the
    /// reads itself, so it does not depend on how many there are.</summary>
    [Theory]
    [MemberData(nameof(EveryEdit))]
    public async Task AnEditBeforeAnyReadTheSaveMakes_IsNeverLost(Operation operation, Edit edit, bool reloaded)
    {
        var reads = 0;
        for (var number = 1; ; number++)
        {
            using var rig = await StartWithABackup();
            var backup = rig.BackupBytes;
            var landed = false;
            byte[]? edited = null;
            rig.Reader.ResetCount();
            rig.Reader.BeforeRead(number, () =>
            {
                landed = true;
                edited = Apply(rig, edit);
                if (reloaded)
                {
                    rig.RaiseAndReload();
                }
            });

            var result = await Run(rig, operation).WaitAsync(FakeTimeDriver.HangGuard);
            if (!landed)
            {
                ConfigChangeRig.AssertSucceeded(result);
                break;
            }

            reads++;
            AssertEditSurvived(rig, operation, edit, edited, backup, result);
        }

        Assert.True(reads >= 2, $"the save read the file {reads} time(s): it must look before building and again before replacing");
    }

    /// <summary>Catches: comparing the disk with what the store holds by then, instead of with the text the
    /// candidate was built from.</summary>
    [Theory]
    [MemberData(nameof(EveryEdit))]
    public async Task AnEditDuringValidation_IsNeverLost(Operation operation, Edit edit, bool reloaded)
    {
        using var rig = await StartWithABackup();
        // A host that a delete leaves behind, so a delete has something to validate.
        File.AppendAllText(rig.ConfigPath, ConfigChangeRig.HostToml("keep", "K:"));
        rig.RaiseAndReload();
        var backup = rig.BackupBytes;
        var landed = false;
        byte[]? edited = null;
        rig.OnceDuringValidation(() =>
        {
            landed = true;
            edited = Apply(rig, edit);
            if (reloaded)
            {
                rig.RaiseAndReload();
            }
        });

        var result = await Run(rig, operation).WaitAsync(FakeTimeDriver.HangGuard);

        Assert.True(landed);
        AssertEditSurvived(rig, operation, edit, edited, backup, result);
    }

    /// <summary>An edit lands, is reloaded, is undone and reloaded again, all while one save is running.
    /// Catches: the store and the file disagreeing afterwards.</summary>
    [Fact]
    public async Task AnEditAndItsUndoDuringOneSave_LeaveTheStoreAndTheFileAgreeing()
    {
        using var rig = ConfigChangeRig.Start();
        rig.OnceDuringValidation(() =>
        {
            Apply(rig, Edit.Valid);
            rig.RaiseAndReload();
            File.WriteAllText(rig.ConfigPath, ConfigChangeRig.BaseText);
            rig.RaiseAndReload();
        });

        var result = await Run(rig, Operation.Save);

        // The disk is back to the text the save was built from, so it may go ahead or not.
        Assert.Equal(ConfigChangeRig.BaseText, File.ReadAllText(result.Succeeded ? rig.BackupPath : rig.ConfigPath));
        Assert.Equal(rig.ConfigOnDisk.Hosts.Keys.Order(), rig.Store.Current.Hosts.Keys.Order());
        Assert.Equal(result.Succeeded, rig.ConfigOnDisk.Hosts.ContainsKey("added"));
    }

    /// <summary>
    /// The backup step can wait: another program holds <c>hosts.toml.bak</c>, so the rename over it is
    /// retried after a delay. That is after the last look at the disk, and after the backup was copied.
    /// Catches: an edit saved during that wait being in neither the file nor the backup.
    /// </summary>
    [Theory]
    [InlineData(Operation.Save)]
    [InlineData(Operation.Delete)]
    public async Task AnEditWhileTheBackupIsBeingRetried_IsNeverLost(Operation operation)
    {
        using var rig = await StartWithABackup();
        byte[]? edited = null;
        using var holder = new FileStream(rig.BackupPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        rig.WriterTime.BeforeDelayCompletes = index =>
        {
            if (index == 0)
            {
                edited = Apply(rig, Edit.Valid);
                holder.Dispose();
            }
        };

        var result = await Run(rig, operation).WaitAsync(FakeTimeDriver.HangGuard);

        Assert.NotNull(edited);
        if (result.Succeeded)
        {
            Assert.Contains("outside", rig.ConfigOnDisk.Hosts.Keys);
        }
        else
        {
            // The backup may or may not have been replaced by the time the edit was noticed.
            rig.AssertRefusedClearly(result);
            Assert.Equal(edited, rig.ConfigBytes);
        }

        Assert.Empty(rig.Strays);
    }

    /// <summary>
    /// The user's editor opens the file just after the last look and is still writing when Bosun tries to
    /// replace it. The replace fails because of that very handle, and is retried once the editor has closed
    /// it. Catches: the retry overwriting what the editor wrote.
    /// </summary>
    [Theory]
    [InlineData(Operation.Save)]
    [InlineData(Operation.Delete)]
    public async Task AnEditorWritingWhileTheReplaceIsBeingRetried_IsNeverLost(Operation operation)
    {
        using var rig = ConfigChangeRig.Start();
        FileStream? editor = null;
        var written = false;

        void EditorSavesAndCloses()
        {
            if (!written)
            {
                written = true;
                editor!.SetLength(0);
                editor.Write(Encoding.UTF8.GetBytes(OutsideEdit));
                editor.Dispose();
            }
        }

        rig.Reader.ResetCount();
        rig.Reader.AfterRead(2, () =>
            editor = new FileStream(rig.ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite));
        rig.WriterTime.BeforeDelayCompletes = _ => EditorSavesAndCloses();

        var result = await Run(rig, operation).WaitAsync(FakeTimeDriver.HangGuard);

        Assert.NotNull(editor);
        EditorSavesAndCloses(); // if the save was refused without waiting, the editor finishes now
        Assert.Empty(rig.Strays);
        Assert.Contains("outside", rig.ConfigOnDisk.Hosts.Keys);
        if (!result.Succeeded)
        {
            rig.AssertRefusedClearly(result);
            Assert.Equal(OutsideEdit, File.ReadAllText(rig.ConfigPath));
        }
    }

    /// <summary>
    /// ADR-019 accepts the few instructions between the last look and the rename. An edit landing there is
    /// replaced, but the backup is of the file that was replaced, so the edit must be in it. Catches: a
    /// backup made from the text in memory rather than from the file.
    /// </summary>
    [Fact]
    public async Task AnEditInTheInstantAfterTheLastLook_IsAtLeastInTheBackup()
    {
        using var rig = ConfigChangeRig.Start();
        byte[]? edited = null;
        rig.Reader.ResetCount();
        rig.Reader.AfterRead(2, () => edited = Apply(rig, Edit.Valid));

        var result = await Run(rig, Operation.Save);

        Assert.NotNull(edited);
        Assert.Equal(edited, result.Succeeded ? rig.BackupBytes : rig.ConfigBytes);
    }

    /// <summary>Catches: comparing parsed models, sizes or trimmed text instead of the exact text. Each of
    /// these loads to the same model, and a save would drop or rewrite what the user did.</summary>
    [Theory]
    [InlineData("comment")]
    [InlineData("same-length comment")]
    [InlineData("CRLF")]
    [InlineData("trailing newline")]
    [InlineData("table order")]
    public async Task AnEditThatDoesNotChangeTheModel_StillRefusesASaveWithNoEvent(string kind)
    {
        var text = ConfigChangeRig.BaseText;
        var edited = kind switch
        {
            "comment" => text.Replace("# written by hand", "# do not reboot on Sundays", StringComparison.Ordinal),
            "same-length comment" => text.Replace("# written by hand", "# written by HAND", StringComparison.Ordinal),
            "CRLF" => text.ReplaceLineEndings("\r\n"),
            "trailing newline" => text + "\n",
            _ => ConfigChangeRig.HostToml("nas", "N:") + "\n[global]\nrclone_rc_port = 5599\n",
        };
        Assert.NotEqual(text, edited);
        using var rig = ConfigChangeRig.Start(text);
        File.WriteAllText(rig.ConfigPath, edited);

        var result = await Run(rig, Operation.Save);

        rig.AssertRefusedClearly(result);
        Assert.Equal(edited, File.ReadAllText(rig.ConfigPath));
        Assert.Null(rig.BackupBytes);
        Assert.Empty(rig.Strays);
    }

    /// <summary>Catches: unknown keys of the OLD text being reported when the file has already been fixed
    /// without an event, and the retry not being judged against the file as it now is.</summary>
    [Fact]
    public async Task UnknownKeysRemovedFromTheFileWithNoEvent_RefuseAsAChange_ThenTheRetrySucceeds()
    {
        using var rig = ConfigChangeRig.Start(ConfigChangeRig.BaseText + "\n[newer_table]\nx = 1\n");
        File.WriteAllText(rig.ConfigPath, OutsideEdit);

        var refused = await Run(rig, Operation.Save);
        rig.AssertRefusedClearly(refused);
        Assert.DoesNotContain("newer_table", refused.Error, StringComparison.Ordinal);

        rig.Time.Advance(ConfigChangeRig.WholeReload);
        ConfigChangeRig.AssertSucceeded(await Run(rig, Operation.Save).WaitAsync(FakeTimeDriver.HangGuard));
        Assert.Equal(["added", "nas", "outside"], rig.ConfigOnDisk.Hosts.Keys.Order());
        Assert.Equal(OutsideEdit, File.ReadAllText(rig.BackupPath));
    }

    /// <summary>
    /// Another program holds the file for a few seconds. The save is refused with "close whatever has it
    /// open, then save again". Closing a file raises no event, so following that advice must work (ADR-019:
    /// the retry is judged against the file as it now is). Catches: the reload the refusal itself started
    /// recording a read failure that nothing ever clears.
    /// </summary>
    [Fact]
    public async Task OnceAFileThatWasLockedIsReleasedUnchanged_TheNextSaveWorks()
    {
        using var rig = ConfigChangeRig.Start();
        using (new FileStream(rig.ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            rig.AssertRefusedClearly(await Run(rig, Operation.Save));
            rig.Time.Advance(ConfigChangeRig.WholeReload);
        }

        // One more refusal while Bosun catches up would be fair; being refused for good is not.
        await Run(rig, Operation.Save).WaitAsync(FakeTimeDriver.HangGuard);
        rig.Time.Advance(ConfigChangeRig.WholeReload);
        ConfigChangeRig.AssertSucceeded(await Run(rig, Operation.Save).WaitAsync(FakeTimeDriver.HangGuard));
    }

    /// <summary>Catches: a save released by Dispose carrying on with the configuration from before an edit
    /// whose reload it had been waiting for.</summary>
    [Theory]
    [InlineData(Edit.Valid)]
    [InlineData(Edit.Invalid)]
    [InlineData(Edit.UnknownKey)]
    [InlineData(Edit.Deleted)]
    public async Task ASaveReleasedByDispose_WhileAnEditIsPending_DoesNotOverwriteTheEdit(Edit edit)
    {
        using var rig = ConfigChangeRig.Start();
        var edited = Apply(rig, edit);
        rig.Watcher.RaiseChanged();
        var save = Run(rig, Operation.Save);
        Assert.False(save.IsCompleted);

        rig.Store.Dispose();
        var result = await save.WaitAsync(FakeTimeDriver.HangGuard);

        AssertEditSurvived(rig, Operation.Save, edit, edited, null, result);
    }

    /// <summary>Catches: a dispose in the middle of a save (Bosun exiting) leaving a temp file, a half-made
    /// change, or an overwritten edit.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposeDuringValidation_LeavesAWholeFileAndNoLostEdit(bool withEdit)
    {
        using var rig = ConfigChangeRig.Start();
        var before = rig.ConfigBytes;
        rig.OnceDuringValidation(() =>
        {
            if (withEdit)
            {
                before = Apply(rig, Edit.Valid);
            }

            rig.Store.Dispose();
        });

        var result = await Run(rig, Operation.Save).WaitAsync(FakeTimeDriver.HangGuard);

        if (withEdit)
        {
            AssertEditSurvived(rig, Operation.Save, Edit.Valid, before, null, result);
            return;
        }

        Assert.Empty(rig.Strays);
        Assert.Equal(before, result.Succeeded ? rig.BackupBytes : rig.ConfigBytes);
        Assert.Equal(result.Succeeded, rig.ConfigOnDisk.Hosts.ContainsKey("added"));
    }

    /// <summary>Two saves overlap, the second finishing while the first is validating. Catches: the first
    /// one overwriting a host the second one reported as saved.</summary>
    [Fact]
    public async Task TwoOverlappingSaves_NeverLoseAHostThatWasReportedSaved()
    {
        using var rig = ConfigChangeRig.Start();
        Task<HostConfigWriteResult>? second = null;
        rig.OnceDuringValidation(() => second = SaveSecondHost(rig));

        var first = await Run(rig, Operation.Save).WaitAsync(FakeTimeDriver.HangGuard);

        await AssertReportedSavesAreOnDisk(rig, first, second);
    }

    /// <summary>The same overlap, with the first save waiting for its backup to be released.</summary>
    [Fact]
    public async Task ASaveMadeWhileAnotherIsRetryingItsBackup_IsNotLost()
    {
        using var rig = await StartWithABackup();
        using var holder = new FileStream(rig.BackupPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Task<HostConfigWriteResult>? second = null;
        rig.WriterTime.BeforeDelayCompletes = index =>
        {
            if (index == 0)
            {
                holder.Dispose();
                second = SaveSecondHost(rig);
            }
        };

        var first = await Run(rig, Operation.Save).WaitAsync(FakeTimeDriver.HangGuard);

        await AssertReportedSavesAreOnDisk(rig, first, second);
    }

    /// <summary>Starts a second save and lets it finish if it can. If the writer makes saves take turns, it
    /// cannot until the first is done; the wait then just runs out. It is short next to the hang guard, so that
    /// a busy machine does not turn the overlap into a timeout (bs-vavj).</summary>
    private static Task<HostConfigWriteResult> SaveSecondHost(ConfigChangeRig rig)
    {
        var save = Task.Run(() => rig.Writer.SaveHostAsync(ConfigChangeRig.Host("second", "S:"), HostSaveMode.Add));
        save.Wait(TimeSpan.FromSeconds(1));
        return save;
    }

    private static async Task AssertReportedSavesAreOnDisk(
        ConfigChangeRig rig, HostConfigWriteResult first, Task<HostConfigWriteResult>? secondSave)
    {
        Assert.NotNull(secondSave);
        var second = await secondSave.WaitAsync(FakeTimeDriver.HangGuard);
        Assert.True(first.Succeeded || second.Succeeded);
        var keys = rig.ConfigOnDisk.Hosts.Keys.ToArray();
        Assert.True(first.Succeeded == keys.Contains("added"), $"first save reported {first.Succeeded}; on disk: {string.Join(", ", keys)}");
        Assert.True(second.Succeeded == keys.Contains("second"), $"second save reported {second.Succeeded}; on disk: {string.Join(", ", keys)}");
        Assert.Empty(rig.Strays);
    }
}
