using Bosun.Configuration;

namespace Bosun.Tests.Configuration;

/// <summary>
/// bs-425x: the REAL <see cref="FileSystemConfigWatcher"/>, in a temp directory, against every way a
/// program can save a file. Everything else about the config store is tested against a fake watcher,
/// which is why a watcher that silently missed a whole class of saves went unnoticed: a temp-file-plus-
/// rename save over <c>hosts.toml</c> raised no event at all (0 of 10 seen) until
/// <see cref="NotifyFilters.FileName"/> was added to the watcher's filter.
/// </summary>
/// <remarks>
/// Each test waits on a signal the watcher's event sets, with a generous timeout that is only ever
/// reached when the event never comes (that is, when the test is going to fail anyway); there are no
/// sleeps. The one test that expects NO event has to wait out a fixed interval, which can only make it
/// pass wrongly, never fail wrongly. Nothing here touches a real <c>hosts.toml</c>.
/// </remarks>
public sealed class FileSystemConfigWatcherTests : IDisposable
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "bosun-tests", "config-watcher", Guid.NewGuid().ToString("N"));

    private readonly string _path;

    public FileSystemConfigWatcherTests()
    {
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, "hosts.toml");
        File.WriteAllText(_path, "# original\n");
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    /// <summary>Completes when the watcher first reports a change.</summary>
    private sealed class Signal
    {
        private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _count;

        public Signal(IConfigFileWatcher watcher) =>
            watcher.Changed += () =>
            {
                Interlocked.Increment(ref _count);
                _first.TrySetResult();
            };

        public int Count => Volatile.Read(ref _count);

        public Task First => _first.Task;

        public Task FirstEventAsync() => _first.Task.WaitAsync(Generous);
    }

    [Fact]
    public async Task ATempFileRenamedOverTheFile_IsReported()
    {
        // The save an editor makes, and the one HostConfigWriter makes: write a sibling, rename over.
        using var watcher = new FileSystemConfigWatcher(_path);
        var signal = new Signal(watcher);

        var temp = Path.Combine(_directory, ".hosts.toml.tmp-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(temp, "# renamed over\n");
        File.Move(temp, _path, overwrite: true);

        await signal.FirstEventAsync();
        Assert.Equal("# renamed over\n", File.ReadAllText(_path));
    }

    [Fact]
    public async Task FileReplace_IsReported()
    {
        // Word processors and some editors save with ReplaceFile, which is neither a plain write nor a rename.
        using var watcher = new FileSystemConfigWatcher(_path);
        var signal = new Signal(watcher);

        var temp = Path.Combine(_directory, "replacement.tmp");
        File.WriteAllText(temp, "# replaced\n");
        File.Replace(temp, _path, destinationBackupFileName: null);

        await signal.FirstEventAsync();
    }

    [Fact]
    public async Task FileReplaceWithABackupName_IsReported()
    {
        using var watcher = new FileSystemConfigWatcher(_path);
        var signal = new Signal(watcher);

        var temp = Path.Combine(_directory, "replacement.tmp");
        File.WriteAllText(temp, "# replaced\n");
        File.Replace(temp, _path, Path.Combine(_directory, "previous.tmp"));

        await signal.FirstEventAsync();
    }

    [Fact]
    public async Task AnInPlaceWrite_IsReported()
    {
        using var watcher = new FileSystemConfigWatcher(_path);
        var signal = new Signal(watcher);

        File.WriteAllText(_path, "# written in place, and longer than before\n");

        await signal.FirstEventAsync();
    }

    [Fact]
    public async Task AnAppend_IsReported()
    {
        using var watcher = new FileSystemConfigWatcher(_path);
        var signal = new Signal(watcher);

        File.AppendAllText(_path, "# appended\n");

        await signal.FirstEventAsync();
    }

    [Fact]
    public async Task ARenameAwayOfTheFile_IsReported()
    {
        using var watcher = new FileSystemConfigWatcher(_path);
        var signal = new Signal(watcher);

        File.Move(_path, Path.Combine(_directory, "hosts.toml.old"));

        await signal.FirstEventAsync();
    }

    [Fact]
    public async Task ADeleteOfTheFile_IsReported()
    {
        using var watcher = new FileSystemConfigWatcher(_path);
        var signal = new Signal(watcher);

        File.Delete(_path);

        await signal.FirstEventAsync();
    }

    [Fact]
    public async Task TheFileReappearingAfterADelete_IsReported()
    {
        File.Delete(_path);
        using var watcher = new FileSystemConfigWatcher(_path);
        var signal = new Signal(watcher);

        File.WriteAllText(_path, "# back\n");

        await signal.FirstEventAsync();
    }

    /// <summary>
    /// The backup (<c>hosts.toml.bak</c>) and the writer's temp files are written next to the file on
    /// every save. If they raised events, every save would trigger a reload of a file that had not
    /// changed. They are created, written, renamed and deleted here, and no event may come; a write to
    /// the real file at the end proves the watcher was live, so silence before it means something.
    /// </summary>
    [Fact]
    public async Task TheBackupAndTempFilesBesideTheFile_RaiseNothing()
    {
        using var watcher = new FileSystemConfigWatcher(_path);
        var signal = new Signal(watcher);

        var backup = _path + ".bak";
        var temp = Path.Combine(_directory, ".hosts.toml.tmp-" + Guid.NewGuid().ToString("N"));
        var backupTemp = Path.Combine(_directory, ".hosts.toml.bak-tmp-" + Guid.NewGuid().ToString("N"));

        File.Copy(_path, backupTemp);
        File.Move(backupTemp, backup, overwrite: true);
        File.WriteAllText(temp, "# a temp file\n");
        File.AppendAllText(backup, "# and more\n");
        File.Delete(temp);
        File.Delete(backup);

        var spurious = signal.First;
        Assert.False(
            await Task.WhenAny(spurious, Task.Delay(TimeSpan.FromSeconds(1))) == spurious,
            "an event was raised for a file other than hosts.toml");
        Assert.Equal(0, signal.Count);

        File.WriteAllText(_path, "# the real change\n");
        await signal.FirstEventAsync();
    }

    [Fact]
    public async Task AnotherFileWithAnUnrelatedName_RaisesNothing()
    {
        using var watcher = new FileSystemConfigWatcher(_path);
        var signal = new Signal(watcher);

        File.WriteAllText(Path.Combine(_directory, "other.toml"), "x = 1\n");
        File.Move(Path.Combine(_directory, "other.toml"), Path.Combine(_directory, "other2.toml"));

        var spurious = signal.First;
        Assert.False(await Task.WhenAny(spurious, Task.Delay(TimeSpan.FromSeconds(1))) == spurious);

        File.WriteAllText(_path, "# real\n");
        await signal.FirstEventAsync();
    }
}
