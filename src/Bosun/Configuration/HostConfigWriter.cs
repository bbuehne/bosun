using System.IO;
using System.Text;

namespace Bosun.Configuration;

/// <summary>
/// Default <see cref="IHostConfigWriter"/> (bs-ww9.8, ADR-019). Builds the candidate
/// <see cref="BosunConfig"/> from the store's settled snapshot of <see cref="HostConfigStore.Current"/>
/// (see <see cref="HostConfigStore.WaitForSettledStateAsync"/>) plus the requested change, validates it with the exact same <see cref="ConfigValidator"/> the loader uses,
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
/// from, once before it builds anything and again before <i>each attempt</i> at replacing the file (after the
/// slow steps; the replace is retried for up to ~385 ms, so a look made before the first attempt would not
/// cover the later ones). What it cannot close is the interval between the last look and the rename inside
/// <c>ReplaceFile</c>, one system call; what lands in it is in <c>hosts.toml.bak</c>. The
/// configuration it builds from and that text are one snapshot taken under the store's lock, and the
/// last look compares the disk with the snapshot's text, not with whatever the store has loaded by then:
/// an outside edit that lands and is reloaded while the save is being validated and written must refuse
/// the save, not slip past because the store has caught up. Any
/// difference -- changed, missing, or unreadable -- is refused like the other two: nothing is written, no
/// <c>.bak</c>, and the message says what was found. The store also starts a reload when this finds a
/// difference, so the user's next save is judged against what the file now says.
/// </para>
/// <para>
/// <b>One save at a time (bs-2yxh, bs-425x).</b> <see cref="SaveHostAsync"/> and
/// <see cref="DeleteHostAsync"/> each hold one write gate for the whole of settle, build and write, so a
/// second call waits for the first to finish and then settles on what the first wrote. The duplicate-key
/// check of <see cref="HostSaveMode.Add"/> reads the same settled snapshot the candidate is built from, never
/// <see cref="HostConfigStore.Current"/> separately: a key an outside edit added without an event is not in
/// the snapshot, so the disk check refuses the save before the key check could be wrong, and once the edit
/// is loaded the add is refused as a duplicate. The look before every replace attempt remains the
/// protection against a writer outside this process (the gate cannot cover one).
/// </para>
/// <para>
/// <b>One backup (bs-425x).</b> Every successful write replaces the file with <c>File.Replace</c>, which
/// keeps the file it replaces as <c>hosts.toml.bak</c> beside it, so the file as it was before the latest
/// <i>successful</i> save can always be recovered (a failed save leaves the earlier backup alone). That
/// matters because the writer regenerates the whole file from the model: comments, ordering and spacing in
/// a hand-written file do not survive a save. The backup's name does not match the watcher's filter, so it
/// causes no reload. <b>If the replace cannot keep the backup the save is refused</b> (nothing written, the
/// original untouched, no temp file left): the backup is the user's recovery path for the file's only
/// record of what they asked for, and a save that silently skipped it would remove that protection
/// exactly when something is wrong with the disk. There is no <c>.bak</c> to make when there is no file
/// yet, and the drift check refuses before a missing file reaches this point. See
/// <see cref="AtomicWriteAsync"/> for why Replace and not Move.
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

    // Serialises every read-modify-write of the file (bs-2yxh). Without it two saves can both read the
    // same Current, both pass the duplicate-key check of HostSaveMode.Add, and the later rename wins.
    private readonly SemaphoreSlim _writeGate = new(1, 1);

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

    public async Task<HostConfigWriteResult> SaveHostAsync(
        HostConfig host, HostSaveMode mode, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Say whether this is an add or an update.");
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await SaveHostLockedAsync(host, mode, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    // Runs under _writeGate: settle, build and write are one read-modify-write (bs-2yxh, bs-425x).
    private async Task<HostConfigWriteResult> SaveHostLockedAsync(
        HostConfig host, HostSaveMode mode, CancellationToken cancellationToken)
    {
        var settled = await SettleAsync(cancellationToken).ConfigureAwait(false);
        if (settled.Refusal is { } refusal)
        {
            return refusal;
        }

        // The settled snapshot, not _store.Current: it is the configuration the candidate is built from and
        // the one the last look compares the disk against (bs-425x). Keys compare ordinally, exactly as the
        // loader's dictionary and HostKeyPromptWindow do.
        var current = settled.Config;
        if (mode == HostSaveMode.Add && current.Hosts.ContainsKey(host.Key))
        {
            return HostConfigWriteResult.Invalid([DuplicateHostKeyError(host.Key)]);
        }

        var hosts = new Dictionary<string, HostConfig>(current.Hosts, StringComparer.Ordinal)
        {
            [host.Key] = host,
        };
        var candidate = current with { Hosts = hosts };

        return await WriteAsync(candidate, settled.LoadedText, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The refusal for adding a host whose key is taken (bs-2yxh). Worded with the
    /// <c>hosts.&lt;key&gt;:</c> prefix every per-host rule uses, so the host editor maps it onto the
    /// short-name field.</summary>
    internal static ConfigValidationError DuplicateHostKeyError(string hostKey) => new(
        "duplicate-host-key",
        $"hosts.{hostKey}: a host with the short name '{hostKey}' already exists -- choose a different short name");

    /// <remarks>
    /// See the class remarks: this method trusts the caller has already drained the host if it
    /// was mounted. It does not check live mount state and does not call
    /// <c>IMountSupervisor</c> -- it removes the host from the candidate config, validates, and
    /// writes, exactly like <see cref="SaveHostAsync"/> does for an add/edit.
    /// </remarks>
    public async Task<HostConfigWriteResult> DeleteHostAsync(string hostKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostKey);

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await DeleteHostLockedAsync(hostKey, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    // Runs under _writeGate, like SaveHostLockedAsync.
    private async Task<HostConfigWriteResult> DeleteHostLockedAsync(string hostKey, CancellationToken cancellationToken)
    {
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
        var state = await _store.WaitForSettledStateAsync(cancellationToken, recheckFailure: true).ConfigureAwait(false);

        // A file that cannot be read for a few milliseconds (an antivirus scan or the indexer, just after
        // the user's editor saved it) is not a changed file. Look again within the same bounded delays the
        // replace uses (bs-8e6) before refusing; Changed and Missing refuse at once.
        for (var attempt = 0; state.Drift is { Kind: HostConfigStore.DiskDriftKind.Unreadable } && attempt < ReplaceRetryDelays.Length; attempt++)
        {
            await Task.Delay(ReplaceRetryDelays[attempt], _timeProvider, cancellationToken).ConfigureAwait(false);
            state = await _store.WaitForSettledStateAsync(cancellationToken, recheckFailure: true).ConfigureAwait(false);
        }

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
    /// Writes <paramref name="text"/> to a temp file in the target's own directory, then replaces the
    /// target with it by <see cref="File.Replace(string, string, string?, bool)"/>, which keeps the file it
    /// replaces as <c>hosts.toml.bak</c> in the same operation. A <i>failure</i> leaves the old
    /// <c>hosts.toml</c> in place, and the file is never truncated or half-written (IHostConfigWriter's "the
    /// write must be atomic"; <c>hosts.toml</c> "is the only record of what the user asked for"). A
    /// <i>crash</i> (or power loss) between <c>ReplaceFile</c>'s two renames is different: it leaves no
    /// <c>hosts.toml</c>, the previous file as <c>.bak</c> and the new text in the temp file. That is
    /// repaired at the next start by <c>FirstRunConfigBootstrapper</c>, which renames the backup back instead
    /// of writing a first-run template.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why <c>File.Replace</c> and not <c>File.Move</c> plus a copy (bs-425x).</b> The backup is meant to
    /// hold the bytes that were replaced. A copy made before the rename holds whatever the file was a moment
    /// earlier, and an edit landing between the copy and the rename is then in neither file. With
    /// <c>ReplaceFile</c> the old <c>hosts.toml</c> <i>becomes</i> the backup, so the backup is by
    /// construction exactly what was replaced, and the same single call removes the old backup, so a save
    /// that fails before that point cannot have touched it. Measured on this machine (every case ran against
    /// a real directory):
    /// </para>
    /// <list type="bullet">
    /// <item>It failed with the old <c>hosts.toml</c> in place, the old <c>.bak</c> untouched and the temp
    /// file intact when: the target was open without delete-sharing (<c>IOException</c> 0x80070020), the
    /// target was read-only (<c>UnauthorizedAccessException</c>), the existing <c>.bak</c> was locked, open
    /// without delete-sharing, read-only or a directory (<c>IOException</c> 0x80070497, "Unable to remove
    /// the file to be replaced"), and the temp file was open exclusively.</item>
    /// <item>It succeeded when another program held the target open <i>with</i> delete-sharing, and kept the
    /// target's attributes (hidden) on the new file. It does not copy a read-only attribute onto a backup
    /// because a read-only target is refused up front (below).</item>
    /// <item>A missing target is <c>FileNotFoundException</c>; the writer never reaches it (the look before
    /// each attempt refuses a missing file, and a file that vanishes in between is retried and then
    /// refused).</item>
    /// </list>
    /// <para>
    /// <b>The failure states that are not "nothing changed".</b> A crash between the two renames is described
    /// above. Windows also documents
    /// <c>ERROR_UNABLE_TO_MOVE_REPLACEMENT_2</c> (1177): the original has already been renamed to the backup
    /// name and the replacement could not then be renamed into place, which leaves <i>no</i> <c>hosts.toml</c>.
    /// It could not be provoked here, so it is handled rather than tested: after any failed replace, if the
    /// target is missing and <c>hosts.toml.bak</c> holds exactly the text the candidate was built from, the
    /// backup is renamed back (the file is then the old one again, and the earlier backup is gone, which
    /// is the one case where a failed save cannot leave <c>.bak</c> alone). If the text differs, the user
    /// deleted the file and nothing is restored.
    /// </para>
    /// <para>
    /// <b>One more difference from a plain rename.</b> <c>ReplaceFile</c> is two renames, so there is a
    /// moment, microseconds long, in which <c>hosts.toml</c> does not exist. The watcher reports it and the
    /// store reads the file only after its debounce, by which time it is back; another program that
    /// opens the file in that moment sees "not found" and can retry.
    /// </para>
    /// <para>
    /// <b>A file that cannot be read for a moment is retried, not refused.</b> An unreadable result at a look
    /// (here, or in the settle step before the candidate is built) costs an attempt like a failed replace
    /// does, within the same delays, and refuses only when they are used up. A changed or missing file refuses
    /// at once. No reload is started for an unreadable file: nothing was read.
    /// </para>
    /// <para>
    /// <b>Every attempt starts with a fresh look (bs-425x).</b> The replace is retried briefly (bs-8e6):
    /// replacing an existing file fails with <see cref="UnauthorizedAccessException"/> or
    /// <see cref="IOException"/> if another process holds a handle on it that does not allow
    /// delete-sharing, which is what an antivirus scanner or the user's editor does to a file just saved.
    /// The hold usually lasts milliseconds, but the retries can go on for about 385 ms in all, and an edit
    /// saved during that time must not be replaced. So <see cref="HostConfigStore.FindDiskDrift"/> runs
    /// before <i>each</i> attempt, against the text the candidate was built from, and any difference refuses
    /// the save. That also stops one save overwriting another that finished while it waited: the second
    /// one's look sees the first one's file. What is left is the interval between that look and the
    /// rename inside <c>ReplaceFile</c>, which is the length of one system call, and what lands in it is in
    /// <c>hosts.toml.bak</c> rather than lost.
    /// </para>
    /// <para>
    /// <b>A read-only <c>hosts.toml</c> is refused before anything is created.</b> It is the user's
    /// protection of the file and Bosun does not override it; the message says how to lift it.
    /// <c>ReplaceFile</c> would fail on it anyway, and a copy of it would carry the attribute into a backup
    /// that could not then be replaced.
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
    /// <b>The temp file never outlives the call.</b> It is removed on every path, including cancellation, and
    /// a failure to remove it is swallowed so that it cannot replace the error that is being reported.
    /// </para>
    /// <para>
    /// Returns a refusal to hand back, or <see langword="null"/> once the file has been replaced. Throws
    /// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> only for failing to create or
    /// write the temp file, which <see cref="WriteAsync"/> reports as "could not write".
    /// </para>
    /// </remarks>
    private async Task<HostConfigWriteResult?> AtomicWriteAsync(string text, string builtFromText, CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(_path);
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new IOException($"'{_path}' has no containing directory.");
        var backupPath = fullPath + BackupSuffix;

        Directory.CreateDirectory(directory);

        if (File.Exists(fullPath) && File.GetAttributes(fullPath).HasFlag(FileAttributes.ReadOnly))
        {
            return HostConfigWriteResult.Failed(
                $"Nothing was saved. '{_path}' is read-only, and Bosun will not change that. Clear its read-only " +
                "attribute (file properties), then save again.");
        }

        var tempPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.tmp-{Guid.NewGuid():N}");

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

            for (var attempt = 0; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // The look before THIS attempt (bs-425x): compared with the text the candidate was built from,
                // not with what the store holds by now (an outside edit that has been reloaded since makes the
                // two agree, but the candidate was built without it).
                var drift = _store.FindDiskDrift(builtFromText);

                // Unreadable is not Changed: an exclusive hold of a few milliseconds (antivirus, the
                // indexer; the reason the replace itself is retried, bs-8e6) must not fail a save that
                // would succeed on the next attempt. It costs an attempt like a failed replace does, and
                // refuses only when the delays are used up. Changed and Missing refuse at once.
                if (drift is { Kind: HostConfigStore.DiskDriftKind.Unreadable } && attempt < ReplaceRetryDelays.Length)
                {
                    await Task.Delay(ReplaceRetryDelays[attempt], _timeProvider, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (drift is not null)
                {
                    return HostConfigWriteResult.Failed(DescribeDriftRefusal(_path, drift));
                }

                try
                {
                    File.Replace(tempPath, fullPath, backupPath, ignoreMetadataErrors: true);
                    return null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    RestoreIfOnlyTheBackupRemains(fullPath, backupPath, builtFromText);

                    if (attempt >= ReplaceRetryDelays.Length || !File.Exists(tempPath))
                    {
                        return HostConfigWriteResult.Failed(
                            $"Nothing was saved. Bosun could not replace '{_path}' while keeping its backup copy " +
                            $"'{backupPath}' ({ex.Message}). Close whatever has either file open, or remove the " +
                            "backup if it is read-only, then save again.");
                    }
                }

                await Task.Delay(ReplaceRetryDelays[attempt], _timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            DeleteQuietly(tempPath);
        }
    }

    /// <summary>The name of the backup, added to <c>hosts.toml</c>: <c>hosts.toml.bak</c>.</summary>
    internal const string BackupSuffix = ".bak";

    /// <summary>
    /// After a failed <c>ReplaceFile</c>: if <c>hosts.toml</c> is gone and the backup is the very text the
    /// candidate was built from, the call failed after renaming the original to the backup name (see
    /// <see cref="AtomicWriteAsync"/>), so rename it back. Anything else, including a file the user
    /// deleted, is left alone. Never throws; if it cannot restore, the next attempt's look reports the file
    /// missing and says where the previous version is.
    /// </summary>
    private static void RestoreIfOnlyTheBackupRemains(string fullPath, string backupPath, string builtFromText)
    {
        try
        {
            if (File.Exists(fullPath) || !File.Exists(backupPath))
            {
                return;
            }

            if (string.Equals(File.ReadAllText(backupPath), builtFromText, StringComparison.Ordinal))
            {
                File.Move(backupPath, fullPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Deletes <paramref name="path"/> if it is there, and never throws: it runs in a
    /// <c>finally</c>, where an exception would hide the one being reported.</summary>
    private static void DeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
