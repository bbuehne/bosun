namespace Bosun.Rclone;

/// <summary>
/// Typed wrapper over the rclone rc HTTP API (bs-tg9; docs/ARCHITECTURE.md §3, ADR-003,
/// Invariant I4). Every endpoint below was verified against rclone's current documentation
/// rather than recalled from memory -- CLAUDE.md flags rc parameter names as one of two areas
/// where secondhand information is routinely wrong. The source URL is cited next to each member
/// and, again, next to the exact JSON body construction in <see cref="RcloneClient"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Architectural boundary (read before adding a caller):</b> this interface may EXPOSE
/// <see cref="MountAsync"/> and <see cref="UnmountAsync"/> -- bs-tg9 requires it -- but only
/// <c>IMountSupervisor</c> (E5, not yet built) is permitted to CALL them. Nothing in E3 calls
/// either method. If a future change needs another component to mount or unmount, that is an
/// architecture question to raise, not a convenience wrapper to add here.
/// </para>
/// <para>
/// <b>Invariants I6/I7</b> are enforced inside <see cref="RcloneClient.MountAsync"/> at the
/// point the JSON body is built, not left to callers: <c>network_mode</c> is hardcoded to
/// <see langword="true"/> in every mount request (there is no way to ask for anything else --
/// see <see cref="RcloneMountRequest"/>, which has no network-mode field at all), and
/// <c>vfs_cache_mode</c> is clamped to the "writes" floor regardless of what is requested.
/// </para>
/// </remarks>
public interface IRcloneClient
{
    /// <summary>
    /// <c>core/version</c> -- the startup/liveness health check <see cref="Process.RcloneProcessService"/>
    /// uses to confirm a freshly spawned <c>rclone rcd</c> is actually answering.
    /// Source: https://rclone.org/rc/#core-version ("Authentication is not required for this
    /// call.", no parameters). <b>Caveat found while fixing bs-ard:</b> that claim held only
    /// against a real rclone v1.75.0 rcd started with NO rc auth configured at all; once rc auth
    /// IS configured (RCLONE_RC_USER/RCLONE_RC_PASS -- which Bosun's <c>RcloneProcessService</c>
    /// always sets, per bs-ard), a real binary was observed to return 401 for an unauthenticated
    /// <c>core/version</c> call too. <see cref="RcloneClient"/> sends Basic auth on every call
    /// including this one specifically because of that -- see its remarks.
    /// </summary>
    Task<RcloneVersionInfo> GetVersionAsync(CancellationToken cancellationToken);

    /// <summary>
    /// <c>rc/noopauth</c> -- the liveness check <see cref="Process.RcloneProcessService"/> runs against a
    /// healthy rcd (bs-u68d, ADR-020's amendment). Returns normally when rcd answered; the echoed
    /// parameters are ignored. Source: https://rclone.org/rc/#rc-noopauth ("Echo the input to the output
    /// parameters ... Authentication is required for this call"), so a 2xx also proves the process
    /// answering holds Bosun's own credential. Like <c>core/version</c> it is served without rcd's mount
    /// lock (ADR-020's bs-6lu amendment), so a busy rcd in a long <c>mount/mount</c> still answers.
    /// </summary>
    Task NoopAuthAsync(CancellationToken cancellationToken);

    /// <summary>
    /// <c>config/create</c> -- creates (or, per rclone's <c>CreateRemote</c> implementation,
    /// authoritatively OVERWRITES) the named remote's section in <c>rclone.conf</c>. Only the
    /// named section is touched; every other remote in the file, including ones Bosun did not
    /// create, is left alone -- verified against rclone source
    /// (fs/config/config.go: <c>CreateRemote</c> calls <c>LoadedData().DeleteSection(name)</c>
    /// then <c>SetValue(name, "type", Type)</c> before applying <paramref name="parameters"/>,
    /// touching nothing else). Source for the parameter names (<c>name</c>, <c>type</c>,
    /// <c>parameters</c>): https://rclone.org/rc/#config-create.
    /// </summary>
    Task CreateConfigAsync(
        string remoteName, string type, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken);

    /// <summary>
    /// <c>config/get</c> -- retrieves the named remote's current parameters, or
    /// <see langword="null"/> if the remote is not configured (or the call otherwise failed --
    /// see remarks). Source for the parameter name (<c>name</c>):
    /// https://rclone.org/rc/#config-get. The exact response shape for a single remote is not
    /// shown with a worked example on that page; it was inferred from the documented shape of
    /// the sibling <c>config/dump</c> call ("Returns a JSON object: key: value" where "keys are
    /// remote names and values are the config parameters") -- i.e. a flat JSON object of that
    /// one remote's parameters. Flagged as not independently confirmed with a literal example;
    /// see the E3 delivery report.
    /// </summary>
    /// <remarks>
    /// Deliberately returns <see langword="null"/> rather than throwing for "remote does not
    /// exist", because rclone's exact error text/shape for that case was not verified (see
    /// remarks on the interface). <see cref="RcloneClient"/> currently treats ANY
    /// <see cref="RcloneRcException"/> from this call the same way -- as "could not confirm the
    /// remote is configured correctly" -- rather than pattern-matching error text, so a real
    /// "not found" and an unexpected rc-level error are handled identically (both mean
    /// <see cref="RcloneRemoteProvisioner"/> falls back to <see cref="CreateConfigAsync"/>,
    /// which is safe because it is an authoritative overwrite of only the named section).
    /// </remarks>
    Task<IReadOnlyDictionary<string, string>?> GetConfigAsync(string remoteName, CancellationToken cancellationToken);

    /// <summary>
    /// <c>mount/mount</c> -- creates a mount point via rclone's rc API (never a spawned
    /// <c>rclone mount</c> process -- Invariant I4). See the architectural-boundary remarks on
    /// <see cref="IRcloneClient"/>: only <c>IMountSupervisor</c> may call this.
    /// Source: https://rclone.org/rc/#mount-mount.
    /// </summary>
    Task<RcloneMountResult> MountAsync(RcloneMountRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// <c>mount/unmount</c> -- removes the mount at <paramref name="mountPoint"/>. See the
    /// architectural-boundary remarks on <see cref="IRcloneClient"/>: only
    /// <c>IMountSupervisor</c> may call this. Source: https://rclone.org/rc/#mount-unmount
    /// (single required parameter <c>mountPoint</c>).
    /// </summary>
    Task UnmountAsync(string mountPoint, CancellationToken cancellationToken);

    /// <summary>
    /// <c>mount/listmounts</c> -- the reconciliation primitive ADR-003 exists to provide: "what
    /// is actually mounted", independent of what any in-memory state believes.
    /// Source: https://rclone.org/rc/#mount-listmounts (no parameters). Response item field
    /// names (<c>Fs</c>, <c>MountPoint</c>, <c>MountedOn</c>) verified against rclone source,
    /// <c>cmd/mountlib/rc.go</c>'s <c>MountInfo</c> struct
    /// (github.com/rclone/rclone/blob/master/cmd/mountlib/rc.go).
    /// </summary>
    Task<IReadOnlyList<RcloneMountInfo>> ListMountsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// <c>operations/list</c> -- lists <paramref name="remote"/> within <paramref name="fs"/>,
    /// non-recursively (i.e. depth 1 -- <c>opt.recurse</c> is omitted/false), which is what
    /// <c>HostProbe</c>'s deep probe uses to prove authentication and the SFTP subsystem work,
    /// not just TCP reachability (docs/ARCHITECTURE.md §3). Source for parameter names
    /// (<c>fs</c>, <c>remote</c>, <c>opt.recurse</c>): https://rclone.org/rc/#operations-list.
    /// Returned item field names (<c>Path</c>, <c>Name</c>, <c>IsDir</c>, <c>Size</c>) verified
    /// against the worked example on https://rclone.org/commands/rclone_lsjson/, which
    /// <c>operations/list</c>'s own documentation explicitly says its <c>list</c> array matches.
    /// </summary>
    Task<IReadOnlyList<RcloneListItem>> ListAsync(string fs, string remote, CancellationToken cancellationToken);

    /// <summary>
    /// <c>vfs/list</c> -- the names of rcd's active VFSes (bs-obf). Takes no parameters and returns
    /// them "under the key <c>vfses</c>" (https://rclone.org/rc/#vfs-list; vfs/rc.go <c>rcList</c>).
    /// A VFS is keyed by <c>fs.ConfigString(f)</c> of the fs it was created for -- for a mount, the
    /// <c>fs</c> value given to <c>mount/mount</c> -- and a name shared by several VFSes is listed as
    /// <c>name[0]</c>, <c>name[1]</c>, so the supervisor matches its own fs string EXACTLY against
    /// these names and treats no match as "do not know" (see <c>MountSupervisor</c>). Loopback HTTP to
    /// rcd only; never touches a drive letter (docs/ARCHITECTURE.md §4 rule 3a).
    /// </summary>
    Task<IReadOnlyList<string>> ListVfsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// <c>vfs/stats</c> for the VFS named <paramref name="fs"/> (bs-obf). Source:
    /// https://rclone.org/rc/#vfs-stats and vfs/rc.go <c>rcStats</c> / <c>VFS.Stats</c>. Only the
    /// counters the idle-unmount decision reads are modelled. <b>Never read <c>inUse</c> from this
    /// response:</b> it is a reference count of the VFS object, not a count of open files.
    /// </summary>
    Task<RcloneVfsStats> GetVfsStatsAsync(string fs, CancellationToken cancellationToken);

    /// <summary>
    /// <c>vfs/queue</c> for the VFS named <paramref name="fs"/> -- the upload queue (bs-obf).
    /// Source: https://rclone.org/rc/#vfs-queue ("only useful if --vfs-cache-mode &gt; off"). A VFS
    /// with no cache, or an empty queue, yields an empty list.
    /// </summary>
    Task<IReadOnlyList<RcloneVfsQueueItem>> GetVfsQueueAsync(string fs, CancellationToken cancellationToken);

    /// <summary>
    /// <c>vfs/refresh</c> on the VFS named <paramref name="fs"/>, root directory only, not recursive
    /// (bs-8cm, ADR-016's 2026-11-22 amendment): it re-reads the root directory of the mount's own VFS
    /// from the remote, over the mount's own <c>Fs</c> and its own pool of SSH connections. That is the
    /// point of the call; a probe that lists through any other fs string uses a different pool.
    /// Completes only if rcd reports <c>"OK"</c> for the root; every other outcome throws
    /// (<see cref="RcloneRcException"/>, or <see cref="RcloneRcTimeoutException"/>).
    /// </summary>
    /// <remarks>
    /// Source: rclone v1.75.0 <c>vfs/rc.go</c>, <c>rcRefresh</c>. Parameters: <c>fs</c> (the VFS name,
    /// resolved by <c>getVFS</c>, which then deletes the key); any other key is read as a directory
    /// (<c>dir*</c>) or rejected as <c>unknown key</c>, and <c>recursive</c> must be a JSON
    /// <em>string</em>, so this method sends <c>fs</c> and nothing else. With no <c>dir</c> keys rclone
    /// calls <c>root.readDir()</c>, which zeroes the directory's read time first (<c>vfs/dir.go</c>)
    /// and so always goes to the remote. The reply is HTTP 200 <c>{"result": {"": "OK"}}</c>, and a
    /// failure to read a directory is <em>also</em> HTTP 200, with that error's text in place of
    /// <c>"OK"</c> -- which is why this method inspects the body and throws, rather than treating 200
    /// as success.
    /// </remarks>
    Task RefreshVfsAsync(string fs, CancellationToken cancellationToken);
}

/// <summary>The parts of <c>vfs/stats</c> the supervisor reads (bs-obf). Either cache section is
/// <see langword="null"/> when rcd did not return it: <c>diskCache</c> is documented as present
/// "only when cache mode is not off", and the caller must treat an absent section as "cannot tell",
/// never as zero.</summary>
public sealed record RcloneVfsStats
{
    public RcloneVfsDiskCache? DiskCache { get; init; }
    public RcloneVfsMetadataCache? MetadataCache { get; init; }
}

/// <summary><c>vfs/stats</c> <c>diskCache</c> counters: bytes and files held in the on-disk cache,
/// uploads running and waiting, and files whose upload has failed.</summary>
public sealed record RcloneVfsDiskCache
{
    public required long BytesUsed { get; init; }
    public required long Files { get; init; }
    public required long UploadsInProgress { get; init; }
    public required long UploadsQueued { get; init; }
    public required long ErroredFiles { get; init; }
}

/// <summary><c>vfs/stats</c> <c>metadataCache</c> counters: directories and files rclone has listed.</summary>
public sealed record RcloneVfsMetadataCache
{
    public required long Dirs { get; init; }
    public required long Files { get; init; }
}

/// <summary>One entry of <c>vfs/queue</c>'s <c>queue</c> array (only the fields Bosun logs).</summary>
public sealed record RcloneVfsQueueItem
{
    public required string Name { get; init; }
    public bool Uploading { get; init; }
}

/// <summary>Result of <c>core/version</c>. Only the fields Bosun actually logs are modelled --
/// see the interface's remark about not building a wider seam than needed.</summary>
public sealed record RcloneVersionInfo
{
    public required string Version { get; init; }
    public string? Os { get; init; }
    public string? Arch { get; init; }
}

/// <summary>
/// Request body for <c>mount/mount</c>. Deliberately has NO network-mode field: Invariant I7
/// ("--network-mode on every mount") is enforced by <see cref="RcloneClient"/> hardcoding
/// <c>network_mode: true</c> into every request body, not by a caller-supplied value that could
/// be set to <see langword="false"/> by mistake.
/// </summary>
public sealed record RcloneMountRequest
{
    /// <summary>The rclone fs spec to mount, e.g. <c>bosun-example-nas:/volume1/share</c>. See
    /// <see cref="RcloneRemoteNaming.RemoteFsPath"/>.</summary>
    public required string Fs { get; init; }

    public required string MountPoint { get; init; }

    /// <summary>One of <c>mount</c>, <c>cmount</c>, <c>mount2</c>; <see langword="null"/> lets
    /// rclone pick (mount, then cmount, then mount2, in that priority order per
    /// https://rclone.org/rc/#mount-mount).</summary>
    public string? MountType { get; init; }

    /// <summary>
    /// Caller's requested VFS cache mode. <see cref="RcloneClient.MountAsync"/> clamps this to
    /// the "writes" floor (Invariant I6) regardless of what is supplied here -- <see
    /// langword="null"/>, empty, "off", or "minimal" all become "writes"; only "writes" or
    /// "full" pass through unchanged. This clamp does not depend on upstream config validation
    /// (bs-mb2) already having rejected "off"/"minimal" -- it is a correctness floor enforced
    /// again at the point the mount actually happens.
    /// </summary>
    public string? VfsCacheMode { get; init; }
}

public sealed record RcloneMountResult
{
    public required string MountPoint { get; init; }
}

/// <summary>One entry from <c>mount/listmounts</c>. Field names match rclone's
/// <c>MountInfo</c> struct (see <see cref="IRcloneClient.ListMountsAsync"/> remarks).</summary>
public sealed record RcloneMountInfo
{
    public required string Fs { get; init; }
    public required string MountPoint { get; init; }
    public DateTimeOffset? MountedOn { get; init; }
}

/// <summary>One entry from <c>operations/list</c>'s <c>list</c> array (lsjson shape).</summary>
public sealed record RcloneListItem
{
    public required string Path { get; init; }
    public required string Name { get; init; }
    public required bool IsDir { get; init; }
    public long? Size { get; init; }
}
