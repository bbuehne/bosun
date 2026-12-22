using Bosun.Configuration;
using Bosun.Tests.Configuration.Fakes;
using Bosun.Tests.Configuration.Independent;

namespace Bosun.Tests.Configuration;

/// <summary>
/// bs-425x with bs-2yxh. An add checks that its key is free against the snapshot the save is built from.
/// An outside edit that adds the same key and raised no event is not in that snapshot, so the disk check
/// must refuse the save first, and once the edit has been loaded the add is a duplicate.
/// </summary>
public sealed class OutsideAddedHostKeyTests
{
    [Fact]
    public async Task AnAddWhoseKeyAnOutsideEditTookWithoutAnEvent_IsRefused_ThenIsADuplicateOnceLoaded()
    {
        using var rig = ConfigChangeRig.Start();
        var edited = ConfigChangeRig.BaseText + ConfigChangeRig.HostToml("added", "Q:");
        File.WriteAllText(rig.ConfigPath, edited); // no watcher event
        var bytes = rig.ConfigBytes;

        var first = await rig.Writer.SaveHostAsync(ConfigChangeRig.Host("added", "P:"), HostSaveMode.Add)
            .WaitAsync(FakeTimeDriver.HangGuard);

        rig.AssertRefusedClearly(first);
        Assert.Equal(bytes, rig.ConfigBytes); // the outside host is kept, as the user wrote it
        Assert.Null(rig.BackupBytes);
        Assert.Empty(rig.Strays);

        // The refusal started a reload; the retry waits for it, then meets the loaded host.
        var retry = rig.Writer.SaveHostAsync(ConfigChangeRig.Host("added", "P:"), HostSaveMode.Add);
        Assert.False(retry.IsCompleted, "the retry did not wait for the reload the refusal started");
        rig.Time.Advance(ConfigChangeRig.WholeReload);
        var second = await retry.WaitAsync(FakeTimeDriver.HangGuard);

        Assert.False(second.Succeeded);
        Assert.Contains(second.ValidationErrors, e => e.Rule == "duplicate-host-key");
        Assert.Equal(bytes, rig.ConfigBytes);
        Assert.Equal("Q:", rig.Store.Current.Hosts["added"].Mount.Drive);
        Assert.Null(rig.BackupBytes);
    }
}
