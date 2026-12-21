using System.IO;
using System.Text;

namespace Bosun.Configuration;

/// <summary>
/// Default <see cref="IHostConfigWriter"/> (bs-ww9.8, ADR-019). Builds the candidate
/// <see cref="BosunConfig"/> from <see cref="HostConfigStore.Current"/> plus the requested
/// change, validates it with the exact same <see cref="ConfigValidator"/> the loader uses,
/// serializes it back to TOML (<see cref="HostConfigTomlWriter"/>), and writes it atomically
/// (temp file in the same directory, then an atomic rename over the original).
/// </summary>
/// <remarks>
/// <para>
/// <b>Depends on the CONCRETE <see cref="HostConfigStore"/>, not just <see cref="IHostConfigStore"/>.</b>
/// Resolving the two-writer hazard ADR-019 calls out (this store's own file watcher reacting to
/// this writer's own write) needs a coordination point neither <see cref="IHostConfigStore"/> nor
/// <see cref="IHostConfigWriter"/> exposes, and those two interfaces are load-bearing seams other
/// components fake in tests -- adding a member to either would force every existing
/// <c>IHostConfigStore</c> fake in the suite to grow a no-op implementation, including ones under
/// <c>tests/Bosun.Tests/**/Independent/</c> that this change must not touch. <see
/// cref="HostConfigStore.AdoptSelfWrite"/> is <see langword="internal"/> instead (visible via
/// <c>InternalsVisibleTo("Bosun.Tests")</c>, same as the rest of this project's internal-seam
/// tests) and this class is the one and only caller.
/// </para>
/// <para>
/// <b>Deleting a mounted host.</b> This writer does not own <c>IMountSupervisor</c> and must not
/// call it -- only <c>IMountSupervisor</c> may call <c>mount/mount</c>/<c>mount/unmount</c>, and
/// draining a host is itself an unmount. So <see cref="DeleteHostAsync"/> does not drain, and does
/// not itself check whether a host is currently mounted (it has no way to: mount state lives in
/// <c>MountSupervisor</c>, not in <see cref="BosunConfig"/>). <b>The contract is that the caller
/// drains first</b>: request an unmount (<c>IMountSupervisor.RequestUnmountAsync</c>) and wait for
/// the host to leave <c>MountState.Mounting</c>/<c>Mounted</c>/<c>Draining</c> (via
/// <c>IMountSupervisor.GetSnapshot()</c>) before calling <see cref="DeleteHostAsync"/>. This keeps
/// Configuration and Supervisor from depending on each other in both directions, at the cost of
/// pushing the sequencing into whichever caller owns both (the tray UI's host-editor
/// view-model) -- see the delivery report for why the alternative (this writer polling or querying
/// supervisor state itself) was rejected.
/// </para>
/// <para>
/// <b>Refusing to write over a file that failed its last reload (bs-kj5).</b> Every write here is
/// built from <see cref="HostConfigStore.Current"/>, which after a failed reload is the previous
/// GOOD config -- not what the file says. A host-editor save would rewrite the whole file from that
/// older model and the user's hand edit, mistake and all, would be gone with no backup. So while the
/// file on disk failed its most recent reload, <see cref="SaveHostAsync"/> and
/// <see cref="DeleteHostAsync"/> write nothing (no file, no <c>.bak</c>) and return
/// <see cref="HostConfigWriteResult.Failed"/> naming the errors; the host editor already shows
/// <see cref="HostConfigWriteResult.Error"/>. Once a later reload succeeds -- the user fixed the file,
/// or the store adopted a write of its own -- writes work again. The check goes through
/// <see cref="HostConfigStore.WaitForSettledStateAsync"/>, which first waits for any change
/// notification whose reload has not finished, so a hand edit saved a moment ago is judged before it
/// can be overwritten rather than missed because <see cref="HostConfigStore.Current"/> is momentarily
/// stale. This applies to every <see cref="ConfigReloadFailureReason"/>, including
/// <see cref="ConfigReloadFailureReason.ReadFailed"/> (a file that stayed empty or locked): the
/// store cannot tell the writer the file is safe to replace, and the user can resolve it the same way.
/// </para>
/// <para>
/// <b>Refusing to write over settings Bosun does not recognise (bs-0vp).</b> The writer regenerates the
/// whole file from the model, so a table or key the model does not map (a misspelt key, a table from a
/// newer Bosun) would be deleted by the next save. Such a file still loads -- unknown keys are a warning,
/// not a config error -- but while the loaded file has any, <see cref="SaveHostAsync"/> and
/// <see cref="DeleteHostAsync"/> refuse exactly as above: nothing is written, no <c>.bak</c>, and the
/// message lists each with its line. The check shares the settled answer with the reload-failure check.
/// </para>
/// <para>
/// <b>Refusing to write over a file that changed without telling Bosun (bs-425x).</b> The two checks
/// above rely on the file watcher having reported the edit. It does not always: a save that replaces the
/// file's directory entry used to raise no event at all, and a watcher can drop events. So the writer
/// also compares the file on disk with the exact text <see cref="HostConfigStore.Current"/> was built
/// from, once before it builds anything and again just before it replaces the file (after the slow
/// steps, so the window it cannot close is the few instructions between that look and the rename). The
/// configuration it builds from and that text are one snapshot taken under the store's lock, and the
/// last look compares the disk with the snapshot's text, not with whatever the store has loaded by then:
/// an outside edit that lands and is reloaded while the save is being validated and written must refuse
/// the save, not slip past because the store has caught up. Any
/// difference -- changed, missing, or unreadable -- is refused like the other two: nothing is written, no
/// <c>.bak</c>, and the message says what was found. The store also starts a reload when this finds a
/// difference, so the user's next save is judged against what the file now says.
/// </para>
/// <para>
/// <b>One backup (bs-425x).</b> Every successful write first copies the file it is about to replace to
/// <c>hosts.toml.bak</c> beside it, replacing any earlier backup, so the file as it was before the latest
/// save can always be recovered. That matters because the writer regenerates the whole file from the
/// model: comments, ordering and spacing in a hand-written file do not survive a save. The backup is
/// made by copying to a temp name and renaming over <c>.bak</c>, and neither name matches the watcher's
/// filter, so they cause no reload. <b>If the backup cannot be made the save is refused</b> (nothing
/// written, the original untouched, no temp file left): the backup is the user's recovery path for the
/// file's only record of what they asked for, and a save that silently skipped it would remove that
/// protection exactly when something is wrong with the disk. There is no <c>.bak</c> to make when
/// there is no file yet, and the drift check refuses before a missing file reaches this point.
/// </para>
/// </remarks>
public sealed class HostConfigWriter : IHostConfigWriter
{
    /// <summary>
    /// How long to wait before each re-attempt of the final replace, when the destination is
    /// transiently unavailable (see <see cref="AtomicWriteAsync"/>). Bounded: 5 retries, ~385 ms in
    /// total, which is well inside what a person clicking Save notices, and far short of masking a
    /// destination that is locked for real (that still fails, with the original file intact).
    /// </summary>
    private static readonly TimeSpan[] ReplaceRetryDelays =
    [
        TimeSpan.FromMilliseconds(10),
        TimeSpan.FromMilliseconds(25),
        TimeSpan.FromMilliseconds(50),
        TimeSpan.FromMilliseconds(100),
        TimeSpan.FromMilliseconds(200),
    ];

    private readonly string _path;
    private readonly HostConfigStore _store;
    private readonly Func<string, bool>? _identityFileExists;
    private readonly TimeProvider _timeProvider;

    /// <param name="path">Path to <c>hosts.toml</c> -- must be the same path
    /// <paramref name="store"/> was loaded from and watches.</param>
    /// <param name="store">The store this writer coordinates with to avoid the two-writer hazard
    /// (see class remarks). Its <see cref="HostConfigStore.Current"/> is the base every write is
    /// built from.</param>
    /// <param name="identityFileExists">Passed straight through to <see cref="ConfigValidator.Validate"/>.
    /// Production callers may omit it (defaults to a real <see cref="File.Exists(string)"/> check);
    /// tests should pass whatever fake the same-process <see cref="HostConfigStore"/> was given, so
    /// validation here agrees with what the store would decide on its own next reload.</param>
    /// <param name="timeProvider">Used only for the short waits between re-attempts of the final
    /// replace. Defaults to <see cref="TimeProvider.System"/>; tests inject one so no test ever
    /// really waits.</param>
    public HostConfigWriter(
        string path,
        HostConfigStore store,
        Func<string, bool>? identityFileExists = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(store);

        _path = path;
        _store = store;
        _identityFileExists = identityFileExists;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<HostConfigWriteResult> SaveHostAsync(HostConfig host, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);

        var settled = await SettleAsync(cancellationToken).ConfigureAwait(false);
        if (settled.Refusal is { } refusal)
        {
            return refusal;
        }

        var current = settled.Config;
        var hosts = new Dictionary<string, HostConfig>(current.Hosts, StringComparer.Ordinal)
        {
            [host.Key] = host,
        };
        var candidate = current with { Hosts = hosts };

        return await WriteAsync(candidate, settled.LoadedText, cancellationToken).ConfigureAwait(false);
    }

    /// <remarks>
    /// See the class remarks: this method trusts the caller has already drained the host if it
    /// was mounted. It does not check live mount state and does not call
    /// <c>IMountSupervisor</c> -- it removes the host from the candidate config, validates, and
    /// writes, exactly like <see cref="SaveHostAsync"/> does for an add/edit.
    /// </remarks>
    public async Task<HostConfigWriteResult> DeleteHostAsync(string hostKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostKey);

        var settled = await SettleAsync(cancellationToken).ConfigureAwait(false);
        if (settled.Refusal is { } refusal)
        {
            return refusal;
        }

        var current = settled.Config;
        if (!current.Hosts.ContainsKey(hostKey))
        {
            return HostConfigWriteResult.Failed($"host '{hostKey}' is not configured");
        }

        var hosts = new Dictionary<string, HostConfig>(current.Hosts, StringComparer.Ordinal);
        hosts.Remove(hostKey);
        var candidate = current with { Hosts = hosts };

        return await WriteAsync(candidate, settled.LoadedText, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>What <see cref="SettleAsync"/> hands back: either a refusal, or the configuration to build
    /// the write from together with the exact text of the file that configuration was loaded from
    /// (bs-425x). Both are one snapshot, taken under the store's lock.</summary>
    private sealed record Settled(HostConfigWriteResult? Refusal, BosunConfig Config, string LoadedText);

    /// <summary>
    /// Waits for the store to settle and returns the snapshot to build a write from, with the refusal to
    /// hand back when a write built from it would lose something the file says (bs-kj5, bs-0vp, bs-425x;
    /// see the class remarks). Writes nothing and creates no backup. A failed last reload is reported
    /// first: the file is then not what the snapshot's configuration was built from, so its unknown keys
    /// are not the file's either.
    /// <para>
    /// <b>Build from the snapshot, not from <see cref="HostConfigStore.Current"/>.</b> Reading
    /// <c>Current</c> later could pair a configuration from before an outside edit with a last look that
    /// compares the disk against the text after it, and so let the edit be overwritten (bs-425x).
    /// </para>
    /// </summary>
    private async Task<Settled> SettleAsync(CancellationToken cancellationToken)
    {
        var state = await _store.WaitForSettledStateAsync(cancellationToken).ConfigureAwait(false);
        return new Settled(RefusalFor(state), state.Config, state.LoadedText);
    }

    private HostConfigWriteResult? RefusalFor(HostConfigStore.SettledConfigFile state)
    {
        if (state.Failure is not null)
        {
            return HostConfigWriteResult.Failed(DescribeRefusal(_path, state.Failure));
        }

        if (state.Drift is not null)
        {
            return HostConfigWriteResult.Failed(DescribeDriftRefusal(_path, state.Drift));
        }

        if (state.UnknownKeys.Count > 0)
        {
            return HostConfigWriteResult.Failed(DescribeUnknownKeysRefusal(_path, state.UnknownKeys));
        }

        return null;
    }

    /// <summary>The text the host editor shows when a save or delete is refused because the file has
    /// tables or keys Bosun does not recognise (bs-0vp). Names the file and every one, with its line.</summary>
    internal static string DescribeUnknownKeysRefusal(string path, IReadOnlyList<UnknownConfigKey> unknownKeys) =>
        $"Nothing was saved. '{path}' has settings Bosun does not recognise: {UnknownConfigKey.Describe(unknownKeys)}. " +
        "Saving from here would delete them. Fix or remove them in the file, then save again.";

    /// <summary>The text the host editor shows when a save or delete is refused because the file on disk
    /// is not the one Bosun last loaded and no reload had reported it (bs-425x).</summary>
    internal static string DescribeDriftRefusal(string path, HostConfigStore.DiskDrift drift) => drift.Kind switch
    {
        HostConfigStore.DiskDriftKind.Missing =>
            $"Nothing was saved. '{path}' no longer exists, and Bosun will not re-create it from what it last " +
            "loaded. Restore the file (hosts.toml.bak beside it, if there is one, is the version from before " +
            "Bosun's last save), then save again.",
        HostConfigStore.DiskDriftKind.Unreadable =>
            $"Nothing was saved. '{path}' could not be read to check that it is unchanged ({drift.Detail}). " +
            "Close whatever has it open, then save again.",
        _ =>
            $"Nothing was saved. '{path}' was changed outside Bosun after Bosun read the version this save is " +
            "based on, and saving now would overwrite that change. Bosun is loading the new version; save " +
            "again in a moment and the save will be built from it.",
    };

    /// <summary>The text the host editor shows when a save or delete is refused because the file has
    /// errors from its last edit. Names the file and every error, says nothing was written, and says
    /// what to do next.</summary>
    internal static string DescribeRefusal(string path, ConfigReloadFailedEventArgs failure)
    {
        var errors = failure.Errors.Count == 0
            ? string.Empty
            : $" Errors: {string.Join("; ", failure.Errors)}.";

        return $"Nothing was saved. '{path}' has errors from its last edit, and saving now would overwrite " +
               $"that edit.{errors} Fix the file, then save again.";
    }

    private async Task<HostConfigWriteResult> WriteAsync(BosunConfig candidate, string builtFromText, CancellationToken cancellationToken)
    {
        // ADR-019 Decision 3 / IHostConfigWriter's remarks: validate BEFORE writing a byte. The
        // exact same gate HostConfigStore uses at load time, so nothing this method writes can be
        // rejected by the loader on next start.
        var validation = ConfigValidator.Validate(candidate, _identityFileExists);
        if (!validation.IsValid)
        {
            return HostConfigWriteResult.Invalid(validation.Errors);
        }

        var text = HostConfigTomlWriter.Write(candidate);

        try
        {
            if (await AtomicWriteAsync(text, builtFromText, cancellationToken).ConfigureAwait(false) is { } refusal)
            {
                return refusal;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return HostConfigWriteResult.Failed($"could not write '{_path}': {ex.Message}");
        }

        // Must happen only after the write to disk actually succeeds -- adopting the config in
        // memory before the bytes are safely on disk would let Current say one thing while a
        // crash leaves hosts.toml saying another.
        _store.AdoptSelfWrite(candidate, text);

        return HostConfigWriteResult.Ok();
    }

    /// <summary>
    /// Writes <paramref name="text"/> to a temp file in the target's own directory, then
    /// atomically replaces the target with it. On Windows/NTFS,
    /// <see cref="File.Move(string, string, bool)"/> with <c>overwrite: true</c> between two paths
    /// on the same volume is a single filesystem rename (<c>MoveFileEx</c> with
    /// <c>MOVEFILE_REPLACE_EXISTING</c>) -- a crash before it starts leaves the old
    /// <c>hosts.toml</c> completely intact, and a crash after it completes leaves the new one
    /// completely intact. There is no window in which <c>hosts.toml</c> itself is observed
    /// truncated or partially written (IHostConfigWriter's "the write must be atomic";
    /// <c>hosts.toml</c> "is the only record of what the user asked for").
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The replace step is retried briefly (bs-8e6).</b> Replacing an EXISTING file fails with
    /// <see cref="UnauthorizedAccessException"/> ("Access to the path is denied", 0x80070005) if
    /// any other process holds a handle on the destination that does not allow delete-sharing --
    /// which is what an antivirus scanner or the search indexer does to a file that was just
    /// written, including one the user's editor just saved. The hold lasts milliseconds. Measured
    /// in isolation, outside the test suite, with every core saturated: replacing an existing
    /// file failed on its first attempt 11 times in 60,000 and every one succeeded on the next
    /// try about a millisecond later, while a plain rename to a path with no existing file failed
    /// 0 in 60,000. Without a retry, one save in thousands would tell the user "could not write
    /// hosts.toml: Access to the path is denied" for a file that is perfectly writable.
    /// </para>
    /// <para>
    /// Only the replace is retried, never the temp-file write (failing to create the temp file is
    /// a real permission problem, not a transient hold), and only a bounded number of times. A
    /// destination that is genuinely locked still fails, with the original file untouched.
    /// </para>
    /// <para>
    /// <b>The temp file is flushed to disk before the rename (bs-425x).</b>
    /// <see cref="File.WriteAllTextAsync(string, string, CancellationToken)"/> closes the file without
    /// asking the OS to write it out, so a power loss just after the rename could leave a
    /// <c>hosts.toml</c> that is the right size and full of zeros: the rename can reach the disk before
    /// the data does. The stream is flushed with <c>flushToDisk: true</c> (<c>FlushFileBuffers</c>)
    /// before it is closed and renamed.
    /// </para>
    /// <para>
    /// Returns a refusal to hand back, or <see langword="null"/> once the file has been replaced. Throws
    /// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> for the failures
    /// <see cref="WriteAsync"/> reports as "could not write".
    /// </para>
    /// </remarks>
    private async Task<HostConfigWriteResult?> AtomicWriteAsync(string text, string builtFromText, CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(_path);
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new IOException($"'{_path}' has no containing directory.");

        Directory.CreateDirectory(directory);

        var name = Path.GetFileName(fullPath);
        var tempPath = Path.Combine(directory, $".{name}.tmp-{Guid.NewGuid():N}");

        try
        {
            var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text);
            await using (var stream = new FileStream(
                tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 4096, FileOptions.Asynchronous))
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            // The last look before the file is replaced (bs-425x): everything above took time, and the
            // answer SettleAsync got was from before it. Compared with the text the candidate was built
            // from, not with what the store holds by now: an outside edit that has been reloaded since
            // makes the two agree, but the candidate was built without it.
            if (_store.FindDiskDrift(builtFromText) is { } drift)
            {
                return HostConfigWriteResult.Failed(DescribeDriftRefusal(_path, drift));
            }

            var backupError = await BackUpAsync(fullPath, directory, name, cancellationToken).ConfigureAwait(false);
            if (backupError is not null)
            {
                return HostConfigWriteResult.Failed(backupError);
            }

            await MoveWithRetryAsync(tempPath, fullPath, cancellationToken).ConfigureAwait(false);
            return null;
        }
        finally
        {
            // Only reached without a completed Move if the write, the checks or the Move itself threw
            // or refused -- on the success path the temp file no longer exists under tempPath (Move
            // renamed it away), so this is a no-op there.
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    /// <summary>
    /// Copies the file about to be replaced to <c>hosts.toml.bak</c>, replacing any earlier backup
    /// (bs-425x). Copies to a temp name first and renames over the backup, so a failure part way never
    /// leaves a half-written <c>.bak</c> in place of a good one. Returns the message to refuse the save
    /// with when the backup cannot be made, or <see langword="null"/> when it was made or there was no
    /// file to back up.
    /// </summary>
    private async Task<string?> BackUpAsync(string fullPath, string directory, string name, CancellationToken cancellationToken)
    {
        var backupPath = fullPath + BackupSuffix;
        var backupTempPath = Path.Combine(directory, $".{name}{BackupSuffix}-tmp-{Guid.NewGuid():N}");

        try
        {
            if (!File.Exists(fullPath))
            {
                return null;
            }

            File.Copy(fullPath, backupTempPath, overwrite: false);
            await MoveWithRetryAsync(backupTempPath, backupPath, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"Nothing was saved. Bosun could not make its backup copy '{backupPath}' of '{_path}' first " +
                   $"({ex.Message}), and will not replace the file without one. Close whatever has the backup open, " +
                   "or remove it, then save again.";
        }
        finally
        {
            if (File.Exists(backupTempPath))
            {
                File.Delete(backupTempPath);
            }
        }
    }

    /// <summary>The name of the backup, added to <c>hosts.toml</c>: <c>hosts.toml.bak</c>.</summary>
    internal const string BackupSuffix = ".bak";

    /// <summary>Renames <paramref name="source"/> over <paramref name="destination"/>, retrying a bounded
    /// number of times when the destination is transiently held (bs-8e6; see <see cref="AtomicWriteAsync"/>).</summary>
    private async Task MoveWithRetryAsync(string source, string destination, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(source, destination, overwrite: true);
                return;
            }
            catch (Exception ex) when (
                attempt < ReplaceRetryDelays.Length
                && ex is IOException or UnauthorizedAccessException
                && ex is not (FileNotFoundException or DirectoryNotFoundException))
            {
                await Task.Delay(ReplaceRetryDelays[attempt], _timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
