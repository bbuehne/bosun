using System.IO;
using Microsoft.Extensions.Logging;

namespace Bosun.Configuration;

/// <summary>
/// Default <see cref="IHostConfigStore"/> (bs-30b). Loads and validates <c>hosts.toml</c> at
/// startup, then watches it for changes: debounces the burst of raw
/// <see cref="IConfigFileWatcher.Changed"/> events one save produces into a single reload
/// attempt, and retries briefly on a transient read (an editor's truncate-then-write can be
/// observed as a zero-byte intermediate state). An invalid reload — parse failure or a
/// <see cref="ConfigValidator"/> violation — never touches <see cref="Current"/>; only a
/// transient read failure that exhausts its retries is also left alone, for the same reason
/// (docs/ARCHITECTURE.md §6).
/// </summary>
/// <remarks>
/// Takes ownership of the <see cref="IConfigFileWatcher"/> passed to <see cref="Load"/>:
/// disposing the store disposes the watcher too, so callers should not dispose it separately.
/// </remarks>
public sealed class HostConfigStore : IHostConfigStore, IDisposable
{
    private readonly string _path;
    private readonly string _sourceName;
    private readonly IConfigFileReader _reader;
    private readonly IConfigFileWatcher _watcher;
    private readonly TimeProvider _timeProvider;
    private readonly Func<string, bool> _identityFileExists;
    private readonly HostConfigStoreOptions _options;
    private readonly ILogger? _logger;
    private readonly object _gate = new();

    private BosunConfig _current;

    // bs-0vp. The tables and keys in the file Current was built from that the config model does not
    // map. Replaced together with _current, always under _gate, so the two never describe different
    // loads. Empty after AdoptSelfWrite: HostConfigWriter refuses to write while it is not, so what
    // Bosun writes has none.
    private IReadOnlyList<UnknownConfigKey> _unknownKeys;
    private ITimer? _pendingTimer;
    private bool _disposed;

    // bs-425x. The exact text of the file that _current was built from: what Load read, what the
    // last successful reload read, or what HostConfigWriter wrote and adopted. It replaces the
    // earlier one-shot "pending self-write text", which was consumed by the first matching reload
    // and so (a) was never consumed when the save raised no event, and (b) stopped suppressing
    // after the first of several events one save can raise. A read that equals this text is not a
    // change, however many times it is seen and whoever made it: the self-write hazard (ADR-019)
    // stays a text comparison, never a timing assumption. Always replaced together with _current,
    // under _gate. It is also what HostConfigWriter's "has the file changed behind Bosun's back?"
    // check compares the disk against (FindDiskDrift).
    private string _loadedText;

    // bs-kj5. The most recent reload failure that no later reload has superseded; null when the
    // file on disk is the one Current was built from. Set under _gate in Surface BEFORE
    // ConfigReloadFailed is raised, cleared under _gate by a successful reload and by
    // AdoptSelfWrite. HostConfigWriter reads it (via WaitForSettledReloadFailureAsync) to refuse to
    // write over a hand edit Bosun could not load.
    private ConfigReloadFailedEventArgs? _lastFailure;

    // bs-425x. What _lastFailure was a failure of (the text that failed, or "could not be read"). Set and
    // cleared together with it, under _gate. HostConfigWriter's re-check of a recorded failure compares
    // the file as it is now with it.
    private FailureSource? _lastFailureSource;

    // bs-425x. Advances every time _current/_loadedText are replaced (a reload, or AdoptSelfWrite). A
    // reload captures it before it reads and publishes only if it is unchanged: a read made before a
    // save replaced the file must not undo that save in memory.
    private long _generation;

    // bs-kj5. A change notification has been seen and its reload has not reached an outcome yet
    // (debounce pending, read in progress, or between read retries). _changeSequence numbers the
    // notifications so an older, already-running attempt cannot declare "settled" while a newer
    // notification's attempt is still to come. _settled is the waiters' signal; created lazily.
    private bool _reloadInFlight;
    private long _changeSequence;
    private TaskCompletionSource? _settled;

    public event EventHandler<ConfigChangedEventArgs>? ConfigChanged;
    public event EventHandler<ConfigReloadFailedEventArgs>? ConfigReloadFailed;

    public BosunConfig Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    /// <summary>
    /// Tables and keys in the loaded <c>hosts.toml</c> that Bosun's model does not know (bs-0vp), in file
    /// order; empty when there are none. They describe the file <see cref="Current"/> was built from and
    /// change together with it. Not on <see cref="IHostConfigStore"/>'s required members, for the same
    /// reason <see cref="AdoptSelfWrite"/> is not: that interface has many fakes.
    /// </summary>
    public IReadOnlyList<UnknownConfigKey> UnknownKeys
    {
        get
        {
            lock (_gate)
            {
                return _unknownKeys;
            }
        }
    }

    private HostConfigStore(
        string path,
        string sourceName,
        IConfigFileReader reader,
        IConfigFileWatcher watcher,
        TimeProvider timeProvider,
        Func<string, bool> identityFileExists,
        HostConfigStoreOptions options,
        ILogger? logger,
        BosunConfig initial,
        IReadOnlyList<UnknownConfigKey> initialUnknownKeys,
        string initialText)
    {
        _path = path;
        _sourceName = sourceName;
        _reader = reader;
        _watcher = watcher;
        _timeProvider = timeProvider;
        _identityFileExists = identityFileExists;
        _options = options;
        _logger = logger;
        _current = initial;
        _unknownKeys = initialUnknownKeys;
        _loadedText = initialText;

        _watcher.Changed += OnFileChanged;
    }

    /// <summary>
    /// Loads and validates <paramref name="path"/> synchronously, then starts watching it for
    /// further changes via <paramref name="watcher"/>. The returned store takes ownership of
    /// <paramref name="watcher"/> — disposing the store disposes it too.
    /// </summary>
    /// <exception cref="InvalidConfigException">
    /// The initial load is invalid. There is no previous config to serve instead, so this is
    /// fatal to startup (docs/ARCHITECTURE.md §3: "refuses to apply an invalid config rather
    /// than partially applying it" applies to the very first load too).
    /// </exception>
    public static HostConfigStore Load(
        string path,
        IConfigFileReader reader,
        IConfigFileWatcher watcher,
        TimeProvider timeProvider,
        Func<string, bool>? identityFileExists = null,
        HostConfigStoreOptions? options = null,
        string? sourceName = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(watcher);
        ArgumentNullException.ThrowIfNull(timeProvider);

        sourceName ??= path;
        options ??= new HostConfigStoreOptions();
        identityFileExists ??= DefaultIdentityFileExists;

        try
        {
            var text = reader.ReadAllText(path);
            var config = ConfigParser.Parse(text, sourceName);
            var validation = ConfigValidator.Validate(config, identityFileExists);
            if (!validation.IsValid)
            {
                throw new InvalidConfigException(sourceName, validation.Errors.Select(e => e.Message).ToArray());
            }

            var unknownKeys = FindUnknownKeys(text, sourceName, options, logger);

            return new HostConfigStore(path, sourceName, reader, watcher, timeProvider, identityFileExists, options, logger, config, unknownKeys, text);
        }
        catch
        {
            // watcher is constructed by the caller and starts watching immediately (see
            // FileSystemConfigWatcher's constructor) -- before this method's own read/parse/
            // validate has run. On any failure here, no HostConfigStore is ever returned to take
            // ownership of it, so nothing would otherwise dispose it. That is a real, live
            // FileSystemWatcher leaked on every failed initial load -- harmless in the previously
            // untested/lazy path, but bs-6f9's StartupOrchestrator now deliberately exercises this
            // exact branch (an invalid or unreadable first-run config), so it is no longer a
            // theoretical concern.
            watcher.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            // Release anyone waiting for a reload outcome that will now never come.
            _reloadInFlight = false;
            CompleteSettledLocked();
            _watcher.Changed -= OnFileChanged;
            _watcher.Dispose();
            _pendingTimer?.Dispose();
            _pendingTimer = null;
        }
    }

    /// <summary>
    /// Called by <see cref="HostConfigWriter"/> immediately after it atomically writes
    /// <paramref name="writtenText"/> to the file this store watches (bs-ww9.8, ADR-019: "Bosun's
    /// own write must not be reprocessed as an external change"). Two things happen here,
    /// together and synchronously, so neither depends on the debounce timer's timing:
    /// </summary>
    /// <remarks>
    /// <list type="number">
    /// <item><see cref="Current"/> becomes <paramref name="config"/> immediately, and
    /// <see cref="ConfigChanged"/> fires exactly once, right here. A caller that just awaited
    /// <c>IHostConfigWriter.SaveHostAsync</c>/<c>DeleteHostAsync</c> and re-reads
    /// <see cref="Current"/> sees the change without waiting out
    /// <see cref="HostConfigStoreOptions.DebounceDelay"/> for the watcher to catch up.</item>
    /// <item><paramref name="writtenText"/> becomes the text <see cref="Current"/> was built from
    /// (<see cref="_loadedText"/>). <see cref="AttemptReload"/> compares the raw text it reads
    /// against it -- a TEXT comparison, not a timing one: a reload that reads exactly this text
    /// finds nothing new and is skipped -- no re-parse, no re-validate, no second
    /// <see cref="ConfigChanged"/> -- however many events the write raised (a rename-over can raise
    /// several, which may fall in separate debounce windows) and even if it raised none. Text that
    /// differs (a genuine external edit racing this write, or a later legitimate change) is
    /// processed normally. Because this is a comparison with what is loaded and not a one-shot
    /// arming, an edit followed by an undo back to the text Bosun wrote is a change both times
    /// (bs-425x).</item>
    /// </list>
    /// <paramref name="config"/> is trusted to already be <see cref="ConfigValidator"/>-clean --
    /// <see cref="HostConfigWriter"/> validates before ever writing a byte -- so this method does
    /// not validate again.
    /// </remarks>
    internal void AdoptSelfWrite(BosunConfig config, string writtenText)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(writtenText);

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _current = config;
            _unknownKeys = [];
            _lastFailure = null;
            _lastFailureSource = null;
            _loadedText = writtenText;
            _generation++;
        }

        // On HostConfigWriter's caller thread: the file is already written, so a throwing handler
        // must not turn a successful save into a reported failure (bs-yyjw).
        RaiseToEach(ConfigChanged, new ConfigChangedEventArgs(config), nameof(ConfigChanged));
    }

    /// <summary>
    /// What <see cref="HostConfigWriter"/> asks before building a write from <see cref="Current"/>
    /// (bs-kj5, bs-0vp): "can a write built from <see cref="Current"/> lose something the file says?"
    /// Answers with the last reload failure when the file on disk failed its most recent reload (so
    /// <see cref="Current"/> is NOT what the file says), and with the unknown tables and keys of the
    /// file <see cref="Current"/> was built from (which the model cannot write back). Both are empty
    /// or <see langword="null"/> when a write is safe. They are read in one step, after the wait, so
    /// the pair describes a single settled state.
    /// </summary>
    /// <remarks>
    /// <b>No stale answer.</b> If a change notification has arrived whose reload has not reached an
    /// outcome yet (it is still inside the debounce window, being read, or waiting out a read
    /// retry), <see cref="Current"/> and <see cref="_lastFailure"/> both describe the file as it was
    /// BEFORE that edit, and writing from them would overwrite the edit unseen. So this waits for the
    /// outcome first, and only then answers. The wait is bounded by the store's own timers
    /// (<see cref="HostConfigStoreOptions.DebounceDelay"/> plus at most
    /// <see cref="HostConfigStoreOptions.MaxReadAttempts"/> x <see cref="HostConfigStoreOptions.ReadRetryDelay"/>);
    /// it is released on <see cref="Dispose"/>. It also loops: if a further change arrives while a
    /// previous one settled, it waits for that one too. A write that Bosun itself just made is not a
    /// problem here -- its notification settles as soon as the watcher's read matches the text
    /// <see cref="AdoptSelfWrite"/> recorded as loaded -- but it does mean a second save inside the
    /// debounce window waits for that.
    /// <para>
    /// What this cannot do: an edit saved by another program in the instants between this method
    /// returning and the writer's atomic rename is not seen. That window is the same one any
    /// read-modify-write of a shared file has; closing it would need a lock the editor would have to
    /// honour. See ADR-019's bs-kj5 amendment.
    /// </para>
    /// <para>
    /// <b>A change no event announced (bs-425x).</b> Waiting for notifications is not enough: a
    /// notification can be missed (an overflowed or dropped watcher, a save the watcher does not
    /// report), and then nothing is in flight and <see cref="Current"/> is simply stale. So once the
    /// store is settled this also reads the file and compares it with the text
    /// <see cref="Current"/> was built from (<see cref="FindDiskDrift"/>); a difference is reported as
    /// <see cref="SettledConfigFile.Drift"/>, and the store starts a reload of its own so that the
    /// user's retry finds it caught up. The read is outside the lock, so the state is re-checked
    /// afterwards and the whole step repeats if a reload began or finished while it ran. A failed last
    /// reload is answered without a read: the file is known to differ from what is loaded.
    /// </para>
    /// <para>
    /// <b>One snapshot.</b> The answer carries <see cref="SettledConfigFile.Config"/> and
    /// <see cref="SettledConfigFile.LoadedText"/> taken under the same lock as the failure and the unknown
    /// keys, so all four describe one load. The writer builds its candidate from that config and gives the
    /// text to <see cref="FindDiskDrift"/>; reading <see cref="Current"/> separately, later, could pair a
    /// config from before an outside edit with a disk check against the text after it.
    /// </para>
    /// <para>
    /// <b>A recorded failure is looked at again when asked (bs-425x).</b> With <c>recheckFailure</c> a
    /// recorded failure is not taken on trust. Closing a file that was locked, or fixing a bad edit with a
    /// program that raises no event, tells the store nothing, and the failure would then refuse every save
    /// until something touched the file. So the file is read again: unchanged from what failed (or still
    /// unreadable), the recorded failure is returned as it was; different, it is judged at once, on the
    /// caller's thread, exactly as a reload would judge it, and the answer is that outcome. Without the flag
    /// the recorded failure is returned as it is.
    /// </para>
    /// </remarks>
    internal async Task<SettledConfigFile> WaitForSettledStateAsync(
        CancellationToken cancellationToken, bool recheckFailure = false)
    {
        // A file that keeps changing under every look cannot be judged; refuse it as changed.
        for (var look = 0; look < MaxSettleLooks; look++)
        {
            Task wait;
            string loadedText;
            ConfigReloadFailedEventArgs? failureToRecheck = null;
            FailureSource? failedSource = null;
            long generation;
            lock (_gate)
            {
                if (_disposed)
                {
                    return SnapshotLocked(null);
                }

                generation = _generation;
                if (_reloadInFlight)
                {
                    wait = (_settled ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                    loadedText = string.Empty;
                }
                else if (_lastFailure is not null)
                {
                    if (!recheckFailure)
                    {
                        return SnapshotLocked(null);
                    }

                    wait = Task.CompletedTask;
                    loadedText = _loadedText;
                    failureToRecheck = _lastFailure;
                    failedSource = _lastFailureSource;
                }
                else
                {
                    wait = Task.CompletedTask;
                    loadedText = _loadedText;
                }
            }

            if (!wait.IsCompleted)
            {
                await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
                look--; // waiting for a reload is not a look at the file
                continue;
            }

            if (failureToRecheck is not null)
            {
                // The file failed its last reload. Closing a locked file, or fixing a bad edit with a program
                // that raises no event, tells the store nothing, so look again (bs-425x). If the file reads
                // differently from what failed, judge it now, on this thread, the way a reload would; if it
                // still fails the same way, the recorded failure stands (and is the same object).
                string? onDisk;
                try
                {
                    onDisk = _reader.ReadAllText(_path);
                }
                catch (Exception)
                {
                    onDisk = null; // still unreadable, which is not a new answer
                }

                var sameAsWhatFailed = onDisk is null
                    || (failedSource is { Readable: true } source && string.Equals(source.Text, onDisk, StringComparison.Ordinal));
                if (!sameAsWhatFailed)
                {
                    Judge(onDisk!, null, generation, attempt: 1);
                    continue; // whatever that decided, look at the state again
                }

                lock (_gate)
                {
                    if (!ReferenceEquals(_lastFailure, failureToRecheck) || _reloadInFlight)
                    {
                        continue;
                    }

                    return SnapshotLocked(null);
                }
            }

            var drift = ReadDrift(loadedText);

            SettledConfigFile settled;
            lock (_gate)
            {
                if (_disposed)
                {
                    return SnapshotLocked(null);
                }

                if (_reloadInFlight || _lastFailure is not null || !ReferenceEquals(loadedText, _loadedText))
                {
                    continue; // a reload began or finished while the file was being read: judge again
                }

                settled = SnapshotLocked(drift);
            }

            // An unreadable file is not evidence that it changed (nothing was read): no reload is started
            // for it, so a writer that looks again a moment later (a transient hold, bs-425x) is not left
            // waiting for a reload of its own making.
            if (drift is { Kind: not DiskDriftKind.Unreadable })
            {
                OnFileChanged();
            }

            return settled;
        }

        lock (_gate)
        {
            return SnapshotLocked(new DiskDrift(DiskDriftKind.Changed, null, null));
        }
    }

    private const int MaxSettleLooks = 8;

    /// <summary>The settled answer for the state as it is now. Caller holds <see cref="_gate"/>.</summary>
    private SettledConfigFile SnapshotLocked(DiskDrift? drift) =>
        new(_lastFailure, _unknownKeys, drift, _current, _loadedText);

    /// <summary>
    /// Reads the file now and says whether it is still <paramref name="builtFromText"/> (bs-425x), or
    /// <see langword="null"/> when it is. <paramref name="builtFromText"/> is the
    /// <see cref="SettledConfigFile.LoadedText"/> of the snapshot the writer built its candidate from,
    /// NOT whatever the store has loaded by now: an outside edit that landed and was reloaded since
    /// makes the disk match the store again, yet the candidate was built without it. For the writer's
    /// last look just before each attempt at replacing the file, after the slow steps (validate, serialise, write and
    /// flush the temp file). When the file differs from what the store itself has loaded it also starts
    /// a reload, as <see cref="WaitForSettledStateAsync"/> does; when the store already has it, there is
    /// nothing to wait for.
    /// </summary>
    internal DiskDrift? FindDiskDrift(string builtFromText)
    {
        ArgumentNullException.ThrowIfNull(builtFromText);

        var drift = ReadDrift(builtFromText);
        if (drift is null)
        {
            return null;
        }

        if (drift.Kind == DiskDriftKind.Unreadable)
        {
            return drift; // nothing was read, so nothing is known to have changed; see WaitForSettledStateAsync
        }

        bool storeAlreadyHasIt;
        lock (_gate)
        {
            storeAlreadyHasIt = drift.Kind == DiskDriftKind.Changed
                && string.Equals(drift.DiskText, _loadedText, StringComparison.Ordinal);
        }

        if (!storeAlreadyHasIt)
        {
            OnFileChanged();
        }

        return drift;
    }

    private DiskDrift? ReadDrift(string loadedText)
    {
        try
        {
            var onDisk = _reader.ReadAllText(_path);
            return string.Equals(onDisk, loadedText, StringComparison.Ordinal) ? null : new DiskDrift(DiskDriftKind.Changed, null, onDisk);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new DiskDrift(DiskDriftKind.Missing, null, null);
        }
        catch (Exception ex)
        {
            return new DiskDrift(DiskDriftKind.Unreadable, $"{ex.GetType().Name}: {ex.Message}", null);
        }
    }

    /// <summary>What <see cref="WaitForSettledStateAsync"/> reports: the failure of the file's last reload,
    /// if it failed, the unknown tables and keys of the file <see cref="Current"/> was built from, and, when
    /// the file on disk is not the one <see cref="Current"/> was built from although no reload is pending or
    /// has failed, how it differs (bs-425x). <paramref name="Config"/> and <paramref name="LoadedText"/> are
    /// <see cref="Current"/> and the text it was built from, read under the same lock as the rest.</summary>
    internal sealed record SettledConfigFile(
        ConfigReloadFailedEventArgs? Failure,
        IReadOnlyList<UnknownConfigKey> UnknownKeys,
        DiskDrift? Drift,
        BosunConfig Config,
        string LoadedText);

    /// <summary>How the file on disk differs from the text <see cref="Current"/> was built from.</summary>
    internal enum DiskDriftKind
    {
        /// <summary>It reads, and says something else.</summary>
        Changed,

        /// <summary>It is not there.</summary>
        Missing,

        /// <summary>It could not be read (locked, access denied), so it cannot be said to be unchanged.</summary>
        Unreadable,
    }

    /// <summary>A difference found by <see cref="FindDiskDrift"/> or <see cref="WaitForSettledStateAsync"/>.
    /// <paramref name="Detail"/> is the read error for <see cref="DiskDriftKind.Unreadable"/>;
    /// <paramref name="DiskText"/> is what was read for <see cref="DiskDriftKind.Changed"/>.</summary>
    internal sealed record DiskDrift(DiskDriftKind Kind, string? Detail, string? DiskText);

    /// <summary>Marks the reload started by notification <paramref name="sequence"/> as having
    /// reached an outcome and wakes waiters -- unless a newer notification has arrived since, whose
    /// own attempt will settle. Caller holds <see cref="_gate"/>.</summary>
    private void SettleLocked(long sequence)
    {
        if (sequence != _changeSequence)
        {
            return;
        }

        _reloadInFlight = false;
        CompleteSettledLocked();
    }

    private void CompleteSettledLocked()
    {
        _settled?.TrySetResult();
        _settled = null;
    }

    private void OnFileChanged()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            // Debounce: a burst of raw Changed events from one save collapses into a single
            // reload attempt, DebounceDelay after the LAST event, by cancelling and replacing
            // any timer already pending.
            var sequence = ++_changeSequence;
            _reloadInFlight = true;

            _pendingTimer?.Dispose();
            _pendingTimer = _timeProvider.CreateTimer(
                _ => AttemptReload(1, sequence),
                null,
                _options.DebounceDelay,
                Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// The timer callback for one reload attempt. It runs on a thread-pool thread, where an exception
    /// that escapes ends the process (bs-qgz4) -- and with it the supervision that keeps I1 and I2
    /// true for drives that are still mounted. So nothing may escape: an unexpected exception is
    /// logged and, if this attempt had not reached an outcome yet, surfaced as
    /// <see cref="ConfigReloadFailureReason.Unexpected"/>, which also settles the in-flight flag the
    /// host editor waits on. <see cref="Current"/> is left alone, as for any failed reload.
    /// </summary>
    private void AttemptReload(int attempt, long sequence)
    {
        try
        {
            AttemptReloadCore(attempt, sequence);
        }
        catch (Exception ex)
        {
            OnUnexpectedReloadException(ex, sequence);
        }
    }

    private void OnUnexpectedReloadException(Exception ex, long sequence)
    {
        _logger?.LogError(ex, "Reloading {ConfigPath} failed unexpectedly", _path);

        bool outcomeStillOwed;
        lock (_gate)
        {
            // Already settled: the outcome was recorded and an event handler threw afterwards, so
            // the outcome stands. A newer notification: its own attempt will settle.
            outcomeStillOwed = !_disposed && _reloadInFlight && sequence == _changeSequence;
        }

        if (!outcomeStillOwed)
        {
            return;
        }

        try
        {
            Surface(ConfigReloadFailureReason.Unexpected, sequence,
                [$"reload failed unexpectedly ({ex.GetType().Name}: {ex.Message})"]);
        }
        catch (Exception handlerEx)
        {
            // Surface records the failure and settles before raising the event, so only a
            // ConfigReloadFailed handler can throw here. The outcome is already recorded.
            _logger?.LogError(handlerEx, "A ConfigReloadFailed handler threw for {ConfigPath}", _path);
        }
    }

    private enum ReloadStep
    {
        /// <summary>The attempt reached an outcome, or was superseded and has nothing left to do.</summary>
        Done,

        /// <summary>What was read is older than what the store holds now; read again.</summary>
        Stale,
    }

    /// <summary>What a recorded reload failure was a failure OF, so that "the file now reads differently from
    /// what failed" can be asked (bs-425x). <see cref="Readable"/> is false for a file that could not be
    /// read; otherwise <see cref="Text"/> is the text that failed to parse, validate or settle.</summary>
    private sealed record FailureSource(bool Readable, string? Text)
    {
        public static readonly FailureSource Unreadable = new(false, null);
    }

    /// <summary>How many times one attempt re-reads because the store moved on while it was reading, before it
    /// starts over from a fresh debounce.</summary>
    private const int MaxStaleRounds = 5;

    private void AttemptReloadCore(int attempt, long sequence)
    {
        for (var round = 0; round < MaxStaleRounds; round++)
        {
            long generation;
            lock (_gate)
            {
                // A newer notification has replaced this attempt (bs-425x): its own timer owns the
                // outcome, and this one must not touch that timer or the in-flight flag.
                if (_disposed || sequence != _changeSequence)
                {
                    return;
                }

                generation = _generation;
            }

            if (ReadAndJudge(attempt, sequence, generation) == ReloadStep.Done)
            {
                return;
            }
        }

        // The file kept changing under every read. Start over from a fresh debounce rather than spin.
        lock (_gate)
        {
            if (_disposed || sequence != _changeSequence)
            {
                return;
            }

            _pendingTimer?.Dispose();
            _pendingTimer = _timeProvider.CreateTimer(
                _ => AttemptReload(1, sequence),
                null,
                _options.DebounceDelay,
                Timeout.InfiniteTimeSpan);
        }
    }

    private ReloadStep ReadAndJudge(int attempt, long sequence, long generation)
    {
        string text;
        try
        {
            text = _reader.ReadAllText(_path);
        }
        catch (IOException)
        {
            return RetryOrSurface(attempt, sequence, generation, ["file could not be read (locked or mid-write)"], FailureSource.Unreadable);
        }
        catch (Exception ex)
        {
            // bs-qgz4: an ACL change (UnauthorizedAccessException) or any other read failure is
            // treated like a locked file: retry briefly, then surface ReadFailed with the real error.
            return RetryOrSurface(
                attempt, sequence, generation, [$"file could not be read ({ex.GetType().Name}: {ex.Message})"], FailureSource.Unreadable);
        }

        return Judge(text, sequence, generation, attempt);
    }

    /// <summary>
    /// Decides what <paramref name="text"/>, as read from the file, means for the store, and records it.
    /// <paramref name="sequence"/> is the notification this read answers; it is <see langword="null"/> when the
    /// writer asks the store to re-judge a recorded failure against the file as it is now (bs-425x), where
    /// no notification is involved, a transient empty read cannot be retried on a timer, and the in-flight
    /// flag must be left alone.
    /// </summary>
    /// <remarks>
    /// <b>Never publish over something newer than what was read (bs-425x).</b>
    /// <paramref name="generation"/> is the store's generation when the read began. Every publication of a
    /// config (a reload, or <see cref="AdoptSelfWrite"/>) advances it. If it has advanced by the time this
    /// judges, what was read is older than what the store holds -- typically a reload that read the file just
    /// before a save replaced it -- and publishing it would put the pre-save config back in memory. Such a
    /// read is discarded and <see cref="ReloadStep.Stale"/> returned, so the caller reads again.
    /// </remarks>
    private ReloadStep Judge(string text, long? sequence, long generation, int attempt)
    {
        BosunConfig? recovered = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return ReloadStep.Done;
            }

            if (sequence is { } current && current != _changeSequence)
            {
                return ReloadStep.Done; // superseded by a newer notification
            }

            if (sequence is null && _reloadInFlight)
            {
                return ReloadStep.Stale; // a notification arrived meanwhile: let its reload judge
            }

            if (generation != _generation)
            {
                return ReloadStep.Stale;
            }

            // The file says exactly what Current was built from. Either the watcher is only now
            // catching up to a write this store already adopted synchronously (HostConfigWriter's
            // own, or an editor's identical save), or one of several events a single save raised --
            // nothing changed, so do not re-parse, re-validate and re-fire ConfigChanged for it.
            // Text that does NOT match (an external edit) falls through to the normal path below.
            //
            // One thing HAS changed if the last reload failed: the user has undone the bad edit
            // (bs-425x). The file is the one Current was built from again, so the failure is over,
            // and ConfigChanged is how the health reporter and the host editor learn it.
            if (string.Equals(text, _loadedText, StringComparison.Ordinal))
            {
                if (_lastFailure is not null)
                {
                    _lastFailure = null;
                    _lastFailureSource = null;
                    recovered = _current;
                }

                if (sequence is { } own)
                {
                    SettleLocked(own);
                }

                if (recovered is null)
                {
                    return ReloadStep.Done;
                }
            }
        }

        if (recovered is not null)
        {
            RaiseToEach(ConfigChanged, new ConfigChangedEventArgs(recovered), nameof(ConfigChanged));
            return ReloadStep.Done;
        }

        // A editor's truncate-then-write can be observed as an empty file mid-save. That is
        // neither a valid nor an invalid config -- it isn't a config yet. Treat it exactly like
        // a transient read failure: retry briefly, never evict the last valid config over it.
        if (string.IsNullOrWhiteSpace(text))
        {
            var empty = new FailureSource(true, text);
            return sequence is { } owner
                ? RetryOrSurface(attempt, owner, generation, ["file was empty when read (likely mid-write)"], empty)
                : Surface(ConfigReloadFailureReason.ReadFailed, null, ["file was empty when read (likely mid-write)"], empty, generation);
        }

        BosunConfig parsed;
        try
        {
            parsed = ConfigParser.Parse(text, _sourceName);
        }
        catch (ConfigParseException ex)
        {
            return Surface(ConfigReloadFailureReason.ParseFailed, sequence, ex.Diagnostics, new FailureSource(true, text), generation);
        }

        var validation = ConfigValidator.Validate(parsed, _identityFileExists);
        if (!validation.IsValid)
        {
            return Surface(
                ConfigReloadFailureReason.ValidationFailed, sequence, validation.Errors.Select(e => e.Message).ToArray(),
                new FailureSource(true, text), generation);
        }

        var unknownKeys = FindUnknownKeys(text, _sourceName, _options, _logger);

        lock (_gate)
        {
            if (_disposed)
            {
                return ReloadStep.Done;
            }

            if (sequence is { } current && current != _changeSequence)
            {
                return ReloadStep.Done;
            }

            if (generation != _generation || (sequence is null && _reloadInFlight))
            {
                return ReloadStep.Stale; // parsing and validating took long enough for the store to move on
            }

            _current = parsed;
            _unknownKeys = unknownKeys;
            _lastFailure = null;
            _lastFailureSource = null;
            _loadedText = text;
            _generation++;
            if (sequence is { } own)
            {
                SettleLocked(own);
            }
        }

        RaiseToEach(ConfigChanged, new ConfigChangedEventArgs(parsed), nameof(ConfigChanged));
        return ReloadStep.Done;
    }

    private ReloadStep RetryOrSurface(
        int attempt, long sequence, long generation, IReadOnlyList<string> errors, FailureSource source)
    {
        lock (_gate)
        {
            if (_disposed || sequence != _changeSequence)
            {
                // Superseded (bs-425x): a newer notification has its own timer, and retrying here would
                // dispose it and then settle under a sequence number that is no longer the current one,
                // leaving the in-flight flag set for good.
                return ReloadStep.Done;
            }

            if (generation != _generation)
            {
                return ReloadStep.Stale;
            }
        }

        if (attempt >= _options.MaxReadAttempts)
        {
            // Retries exhausted. Still not a validation failure -- the last valid config
            // survives. Surface it so it is visible, then wait for the next real Changed event.
            return Surface(ConfigReloadFailureReason.ReadFailed, sequence, errors, source, generation);
        }

        lock (_gate)
        {
            if (_disposed || sequence != _changeSequence)
            {
                return ReloadStep.Done;
            }

            _pendingTimer?.Dispose();
            _pendingTimer = _timeProvider.CreateTimer(
                _ => AttemptReload(attempt + 1, sequence),
                null,
                _options.ReadRetryDelay,
                Timeout.InfiniteTimeSpan);
        }

        return ReloadStep.Done;
    }

    private ReloadStep Surface(
        ConfigReloadFailureReason reason,
        long? sequence,
        IReadOnlyList<string> errors,
        FailureSource? source = null,
        long? generation = null)
    {
        var failure = new ConfigReloadFailedEventArgs(reason, errors);

        // Recorded and settled BEFORE the event is raised, so a handler (or a writer woken by the
        // settle) that asks "did the file fail?" already gets the answer.
        lock (_gate)
        {
            if (_disposed)
            {
                return ReloadStep.Done;
            }

            if (sequence is { } current && current != _changeSequence)
            {
                return ReloadStep.Done; // superseded: the newer notification's reload decides
            }

            if ((generation is { } g && g != _generation) || (sequence is null && _reloadInFlight))
            {
                return ReloadStep.Stale;
            }

            _lastFailure = failure;
            _lastFailureSource = source ?? FailureSource.Unreadable;
            if (sequence is { } own)
            {
                SettleLocked(own);
            }
        }

        RaiseToEach(ConfigReloadFailed, failure, nameof(ConfigReloadFailed));
        return ReloadStep.Done;
    }

    /// <summary>
    /// Delivers an event to each subscriber separately (bs-n80q). A plain multicast invoke stops at
    /// the first handler that throws, so the subscribers after it (for example the health reporter)
    /// would never hear of the change or the failure. Each handler's exception is logged and the
    /// rest still run; nothing propagates to the raiser, which is a timer thread (bs-qgz4) or the
    /// host editor's save (bs-yyjw). The outcome has always been recorded before this is called.
    /// </summary>
    private void RaiseToEach<TArgs>(EventHandler<TArgs>? handlers, TArgs args, string eventName)
    {
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((EventHandler<TArgs>)handler).Invoke(this, args);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "A {EventName} handler threw for {ConfigPath}; the other handlers still ran", eventName, _path);
            }
        }
    }

    /// <summary>
    /// Runs the unknown-key check so that it can never throw out of a load (bs-0vp). The reload path runs on a
    /// timer thread, where an unhandled exception ends the process (bs-qgz4). It <b>fails closed</b>: if the
    /// check itself throws, the error is logged and a single entry saying the check could not run is returned,
    /// so the health issue shows and host-editor saves stay refused, rather than risking a save that deletes
    /// keys the check never got to see.
    /// </summary>
    private static IReadOnlyList<UnknownConfigKey> FindUnknownKeys(
        string text, string sourceName, HostConfigStoreOptions options, ILogger? logger)
    {
        try
        {
            return options.UnknownKeyFinder(text, sourceName);
        }
        catch (Exception ex)
        {
            logger?.LogError(
                ex, "The check of {Source} for settings Bosun does not recognise failed; treating the file as having some, " +
                "so the host editor will not save over it", sourceName);
            return [new UnknownConfigKey($"(could not check hosts.toml for unknown keys: {ex.GetType().Name})", 0)];
        }
    }

    private static bool DefaultIdentityFileExists(string path) => File.Exists(path);
}
