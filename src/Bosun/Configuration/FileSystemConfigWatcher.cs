using System.IO;

namespace Bosun.Configuration;

/// <summary>
/// Real <see cref="System.IO.FileSystemWatcher"/>-backed <see cref="IConfigFileWatcher"/>.
/// Production only — tests always inject a fake and drive it manually (bs-30b).
/// </summary>
/// <remarks>
/// Watches the containing directory rather than the file directly and reacts to
/// <c>Changed</c>, <c>Created</c>, <c>Deleted</c> and <c>Renamed</c>: editors commonly save by
/// writing a temp file and renaming it over the original (and Bosun's own writer does exactly
/// that, bs-ww9.8).
/// <para>
/// <b><see cref="NotifyFilters.FileName"/> is required (bs-425x).</b> A rename or replace over the
/// file changes the directory entry, not the file's contents, and the watcher reports that only
/// when <c>FileName</c> is in <see cref="FileSystemWatcher.NotifyFilter"/>. Without it a
/// temp-file-plus-rename save raised no event at all (0 of 10 observed), so an outside edit made
/// that way was never loaded and the next host-editor save rebuilt the file from the stale model.
/// </para>
/// <para>
/// The watcher's filter is the file's exact name, so the writer's temp file and its
/// <c>hosts.toml.bak</c> backup, which sit in the same directory, raise nothing. One save can
/// raise several events (a create or rename plus one or more changes); that is fine, because
/// <see cref="HostConfigStore"/> debounces them and treats a read of text it has already loaded
/// as "nothing changed".
/// </para>
/// </remarks>
public sealed class FileSystemConfigWatcher : IConfigFileWatcher
{
    private readonly FileSystemWatcher _watcher;

    public event Action? Changed;

    public FileSystemConfigWatcher(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new ArgumentException($"'{path}' has no containing directory.", nameof(path));
        var fileName = Path.GetFileName(fullPath);

        _watcher = new FileSystemWatcher(directory, fileName)
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
        };
        _watcher.Changed += OnRaised;
        _watcher.Created += OnRaised;
        _watcher.Deleted += OnRaised;
        _watcher.Renamed += OnRaised;
        _watcher.Error += OnError;
        _watcher.EnableRaisingEvents = true;
    }

    private void OnRaised(object sender, FileSystemEventArgs e) => Changed?.Invoke();

    private void OnError(object sender, ErrorEventArgs e) =>
        // A dropped/overflowed watcher is itself a "something changed, go check" signal — we
        // have no diff to react to, so treat it the same as a raw change notification and let
        // HostConfigStore's normal read-and-validate path sort out whether anything is different.
        Changed?.Invoke();

    public void Dispose()
    {
        _watcher.Changed -= OnRaised;
        _watcher.Created -= OnRaised;
        _watcher.Deleted -= OnRaised;
        _watcher.Renamed -= OnRaised;
        _watcher.Error -= OnError;
        _watcher.Dispose();
    }
}
