namespace Bosun.Import;

/// <summary>Where a saved connection was read from (bs-coy8.1).</summary>
public enum ImportSource
{
    OpenSshConfig,
    FileZilla,
    Putty,
    WinScp,
    Rclone,
    Bitvise,
}

/// <summary>
/// One saved connection read from another tool, ready to pre-fill the host form (ADR-019 decision 4:
/// import fills a form, the user saves; nothing here is ever written to <c>hosts.toml</c> directly).
/// The same shape for every source.
/// </summary>
/// <remarks>
/// Everything in it is untrusted text from a file somebody else's program wrote. The importers run it
/// through <see cref="ImportedConnectionFactory"/>, which applies <c>ConfigValidator</c>'s rules for
/// host name, user name, port and key path, so what reaches the form is either valid or absent; the
/// form validates again on save. It never carries a saved password or passphrase: the importers do
/// not read those fields.
/// </remarks>
public sealed record ImportedConnection
{
    public required ImportSource Source { get; init; }

    /// <summary>The name the user knows it by in the other tool (control characters removed,
    /// length capped). Never empty.</summary>
    public required string Label { get; init; }

    /// <summary>Null when the entry cannot be used (<see cref="UnusableReason"/> says why).</summary>
    public string? Hostname { get; init; }

    /// <summary>The port, 22 when the source does not say. Always 1 to 65535 when the entry is usable.</summary>
    public int Port { get; init; } = 22;

    /// <summary>Null when the source has none, or when it has one the form's user rule would reject
    /// (a notice says so).</summary>
    public string? User { get; init; }

    /// <summary>The path of the private key file the source names, or null. Not checked for existence
    /// unless the importer says otherwise: the form's save does that (identity_file must exist, I10).
    /// A source's own <c>%VAR%</c> or <c>~</c> is expanded only where that tool does the same.</summary>
    public string? KeyFilePath { get; init; }

    /// <summary>True when <see cref="KeyFilePath"/> is a PuTTY <c>.ppk</c> file. Bosun needs an
    /// OpenSSH-format key, so the file must be converted first (a separate step, bs-coy8.2); the path
    /// is returned so that step knows what to convert.</summary>
    public bool KeyFileNeedsConversion { get; init; }

    /// <summary>The folder the source opens by default, for <c>mount.remote_path</c>. Null when there is
    /// none or it cannot be read with certainty.</summary>
    public string? RemoteFolder { get; init; }

    /// <summary>Things the user should know before saving: a value that was left out and why, a setting
    /// Bosun's mount does not honour. Plain text, safe to show.</summary>
    public IReadOnlyList<string> Notices { get; init; } = [];

    /// <summary>Why this entry cannot become a host, or null when it can. A skipped entry stays in the
    /// list so the user sees it was found.</summary>
    public string? UnusableReason { get; init; }

    public bool IsUsable => UnusableReason is null;
}

/// <summary>
/// Everything one importer found in one source. A source that cannot be read at all is a
/// <see cref="Failure"/> with no connections, never an exception.
/// </summary>
public sealed record ImportListing
{
    public IReadOnlyList<ImportedConnection> Connections { get; init; } = [];

    /// <summary>Notices about the source as a whole (a limit that was hit, a part that was skipped).</summary>
    public IReadOnlyList<string> Notices { get; init; } = [];

    /// <summary>Why nothing could be read, or null. A missing or empty source is a failure with a
    /// plain message, not an empty success, so the user can tell "nothing saved" from "not found".</summary>
    public string? Failure { get; init; }

    /// <summary>True when <see cref="Failure"/> is that the source is not there at all (no file, no
    /// registry key), as opposed to being there and unreadable. The import window adds the place that
    /// was looked in to this case.</summary>
    public bool NotFound { get; init; }

    public bool Succeeded => Failure is null;

    public static ImportListing Failed(string failure, bool notFound = false) =>
        new() { Failure = failure, NotFound = notFound };
}
