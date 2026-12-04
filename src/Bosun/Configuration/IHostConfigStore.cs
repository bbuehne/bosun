namespace Bosun.Configuration;

/// <summary>
/// Owns the live, validated <see cref="BosunConfig"/> for the process (bs-30b;
/// docs/ARCHITECTURE.md §3). Loads and validates at startup, watches <c>hosts.toml</c>, and
/// reloads on write.
/// </summary>
/// <remarks>
/// An invalid config — whether malformed TOML or one that fails a
/// <see cref="ConfigValidator"/> rule — is rejected wholesale and never partially applied
/// (docs/ARCHITECTURE.md §6). The store keeps serving <see cref="Current"/> from the last
/// successful load and raises <see cref="ConfigReloadFailed"/> instead.
/// </remarks>
public interface IHostConfigStore
{
    /// <summary>
    /// The last successfully validated config. Consumers read this snapshot; it never mutates
    /// underneath them — a new config replaces it wholesale, it is never edited in place.
    /// </summary>
    BosunConfig Current { get; }

    /// <summary>Raised after a reload produces a new valid config that has become
    /// <see cref="Current"/>.</summary>
    event EventHandler<ConfigChangedEventArgs>? ConfigChanged;

    /// <summary>Raised when a reload attempt did not produce a usable config — a transient read
    /// failure that exhausted its retries, malformed TOML, or a validation failure.
    /// <see cref="Current"/> is unchanged when this fires. The failure stands until a later reload
    /// succeeds, which raises <see cref="ConfigChanged"/>; <c>ConfigReloadHealthReporter</c> logs it and
    /// shows it as the <c>config.reload-failed</c> health issue, and <c>HostConfigWriter</c> refuses to
    /// write over the file meanwhile (bs-kj5).</summary>
    event EventHandler<ConfigReloadFailedEventArgs>? ConfigReloadFailed;

    /// <summary>
    /// Tables and keys in the loaded <c>hosts.toml</c> that Bosun's model does not map (bs-0vp), in file
    /// order; empty when there are none. They describe the file <see cref="Current"/> was built from and
    /// are replaced together with it, so a <see cref="ConfigChanged"/> handler that reads this sees the
    /// load it was told about (or a newer one). Unknown keys are a warning, not a config error: the file
    /// still loads. They matter because the host editor rewrites the whole file from the model and would
    /// delete them, so <c>HostConfigWriter</c> refuses to save while there are any.
    /// </summary>
    /// <remarks>A default member so the many test fakes of this interface need no change; only
    /// <see cref="HostConfigStore"/> ever has any to report.</remarks>
    IReadOnlyList<UnknownConfigKey> UnknownKeys => [];
}

public sealed class ConfigChangedEventArgs(BosunConfig config) : EventArgs
{
    public BosunConfig Config { get; } = config;
}

public enum ConfigReloadFailureReason
{
    /// <summary>The file could not be read, or read as empty, and stayed that way through every
    /// retry — most often an editor mid-save. Not a statement about the config's content.</summary>
    ReadFailed,

    /// <summary>The file read cleanly but is not valid TOML, or a value could not be bound to
    /// the schema (see <see cref="ConfigParseException"/>).</summary>
    ParseFailed,

    /// <summary>The file parsed but violates one or more docs/CONFIG-SCHEMA.md rules (see
    /// <see cref="ConfigValidator"/>).</summary>
    ValidationFailed,

    /// <summary>The reload threw something none of the above covers, after the read (bs-qgz4): a
    /// bug, or a dependency such as the identity-file check failing. Logged with the exception;
    /// <see cref="IHostConfigStore.Current"/> is kept, as for every other failure.</summary>
    Unexpected,
}

public sealed class ConfigReloadFailedEventArgs(ConfigReloadFailureReason reason, IReadOnlyList<string> errors) : EventArgs
{
    public ConfigReloadFailureReason Reason { get; } = reason;
    public IReadOnlyList<string> Errors { get; } = errors;
}
