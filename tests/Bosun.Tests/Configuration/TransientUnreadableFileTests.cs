using Bosun.Configuration;
using Bosun.Tests.Configuration.Fakes;
using Bosun.Tests.Configuration.Independent;

namespace Bosun.Tests.Configuration;

/// <summary>
/// bs-425x. An exclusive hold of a few milliseconds (antivirus, the indexer: the reason the replace is
/// retried, bs-8e6) must not fail a save that would succeed on the next attempt; a file that stays
/// unreadable is still refused, once the same bounded delays are used up. The hold is a real exclusive
/// handle, released from the writer's delay hook so no time passes.
/// </summary>
public sealed class TransientUnreadableFileTests
{
    /// <summary>The writer's own retry delays: how many looks a save makes at an unreadable file.</summary>
    private const int Delays = 5;

    private static Task<HostConfigWriteResult> Save(ConfigChangeRig rig) =>
        rig.Writer.SaveHostAsync(ConfigChangeRig.Host("added", "P:"), HostSaveMode.Add);

    private static FileStream Hold(ConfigChangeRig rig) =>
        new(rig.ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    [Fact]
    public async Task AFileUnreadableAtTheFirstLook_ThenReadable_IsSaved()
    {
        using var rig = ConfigChangeRig.Start();
        var before = rig.ConfigBytes;
        var hold = Hold(rig);
        rig.WriterTime.BeforeDelayCompletes = _ => hold.Dispose();

        var result = await Save(rig).WaitAsync(FakeTimeDriver.HangGuard);

        ConfigChangeRig.AssertSucceeded(result);
        Assert.Single(rig.WriterTime.Delays);
        Assert.Equal(before, rig.BackupBytes);
        Assert.Contains("added", rig.ConfigOnDisk.Hosts.Keys);
        Assert.Empty(rig.Strays);
    }

    [Fact]
    public async Task AFileThatStaysUnreadableAtTheFirstLook_IsRefusedAfterTheDelays_AndNothingIsWritten()
    {
        using var rig = ConfigChangeRig.Start();
        var before = rig.ConfigBytes;
        using var hold = Hold(rig);

        var result = await Save(rig).WaitAsync(FakeTimeDriver.HangGuard);

        rig.AssertRefusedClearly(result);
        Assert.Equal(Delays, rig.WriterTime.Delays.Count);
        Assert.Null(rig.BackupBytes);
        Assert.Empty(rig.Strays);
        hold.Dispose();
        Assert.Equal(before, rig.ConfigBytes);
    }

    [Fact]
    public async Task AFileThatBecomesUnreadableBeforeTheReplace_ThenReadable_IsSaved()
    {
        using var rig = ConfigChangeRig.Start();
        var before = rig.ConfigBytes;
        FileStream? hold = null;
        rig.OnceDuringValidation(() => hold = Hold(rig));
        rig.WriterTime.BeforeDelayCompletes = _ => hold!.Dispose();

        var result = await Save(rig).WaitAsync(FakeTimeDriver.HangGuard);

        ConfigChangeRig.AssertSucceeded(result);
        Assert.Single(rig.WriterTime.Delays);
        Assert.Equal(before, rig.BackupBytes);
        Assert.Contains("added", rig.ConfigOnDisk.Hosts.Keys);
        Assert.Empty(rig.Strays);
    }

    [Fact]
    public async Task AFileThatStaysUnreadableBeforeTheReplace_IsRefusedAfterTheDelays_AndKeepsItsContent()
    {
        using var rig = ConfigChangeRig.Start();
        var before = rig.ConfigBytes;
        FileStream? hold = null;
        rig.OnceDuringValidation(() => hold = Hold(rig));

        var result = await Save(rig).WaitAsync(FakeTimeDriver.HangGuard);

        rig.AssertRefusedClearly(result);
        Assert.Equal(Delays, rig.WriterTime.Delays.Count);
        hold!.Dispose();
        Assert.Equal(before, rig.ConfigBytes);
        Assert.Null(rig.BackupBytes);
        Assert.Empty(rig.Strays);
    }

    [Fact]
    public async Task AFileThatIsChangedOrMissing_StillRefusesAtOnce_WithoutRetrying()
    {
        using var rig = ConfigChangeRig.Start();
        rig.OnceDuringValidation(() => File.WriteAllText(rig.ConfigPath, "# edited by hand\n"));

        var changed = await Save(rig).WaitAsync(FakeTimeDriver.HangGuard);

        rig.AssertRefusedClearly(changed);
        Assert.Empty(rig.WriterTime.Delays);
    }
}
