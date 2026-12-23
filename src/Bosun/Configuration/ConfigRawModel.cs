using Tomlyn.Serialization;

namespace Bosun.Configuration;

// Mutable, fully-nullable POCOs used only as the Tomlyn deserialization target. Kept internal
// and separate from the public immutable model (BosunConfig.cs) so that:
//   - "field absent from TOML" is representable (null) distinctly from "field present with a
//     falsy/zero value", which the mapping in ConfigParser needs to tell apart (e.g. an
//     explicit `backoff_seconds = []` must be preserved as empty for the validator to reject,
//     not silently replaced by the default ladder).
//   - the public model can stay `required`/non-nullable where the schema says a field always
//     exists, without fighting the deserializer over exactly how it constructs objects.

/// <summary>
/// A key that an earlier Bosun read and wrote and this one does not (bs-t1u3, bs-06jr). It is not a property, so
/// nothing binds it, whatever value it has. It is named on the class of the table it belonged to only so
/// that <see cref="UnknownConfigKeyFinder"/> does not report it there: a file an earlier Bosun wrote then
/// loads without a warning and can be saved from the host editor, which leaves the line out. In any other
/// table the same name is an unknown key like any other.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
internal sealed class RetiredTomlKeyAttribute(string name) : Attribute
{
    public string Name { get; } = name;
}

internal sealed class BosunConfigRaw
{
    [TomlPropertyName("global")]
    public GlobalConfigRaw? Global { get; set; }

    [TomlPropertyName("claude_sessions")]
    public ClaudeSessionsConfigRaw? ClaudeSessions { get; set; }

    [TomlPropertyName("remote_sessions")]
    public RemoteSessionsConfigRaw? RemoteSessions { get; set; }

    [TomlPropertyName("hosts")]
    public Dictionary<string, HostConfigRaw>? Hosts { get; set; }
}

internal sealed class ClaudeSessionsConfigRaw
{
    [TomlPropertyName("enabled")]
    public bool? Enabled { get; set; }
}

internal sealed class RemoteSessionsConfigRaw
{
    [TomlPropertyName("enabled")]
    public bool? Enabled { get; set; }

    [TomlPropertyName("development_area")]
    public string? DevelopmentArea { get; set; }

    [TomlPropertyName("listen_port")]
    public int? ListenPort { get; set; }

    [TomlPropertyName("tunnel_hostname")]
    public string? TunnelHostname { get; set; }

    [TomlPropertyName("access_team_domain")]
    public string? AccessTeamDomain { get; set; }

    [TomlPropertyName("access_audience")]
    public string? AccessAudience { get; set; }

    [TomlPropertyName("allowed_email")]
    public string? AllowedEmail { get; set; }

    [TomlPropertyName("service_token_client_id")]
    public string? ServiceTokenClientId { get; set; }
}

// start_with_windows never did anything: the tray menu's "Start with Windows" is the control (bs-t1u3).
[RetiredTomlKey("start_with_windows")]
internal sealed class GlobalConfigRaw
{
    [TomlPropertyName("rclone_rc_port")]
    public int? RcloneRcPort { get; set; }

    [TomlPropertyName("rclone_config_path")]
    public string? RcloneConfigPath { get; set; }

    [TomlPropertyName("probe_timeout_seconds")]
    public int? ProbeTimeoutSeconds { get; set; }

    [TomlPropertyName("failures_before_unmount")]
    public int? FailuresBeforeUnmount { get; set; }

    [TomlPropertyName("backoff_seconds")]
    public List<int>? BackoffSeconds { get; set; }

    [TomlPropertyName("mounted_probe_interval_seconds")]
    public int? MountedProbeIntervalSeconds { get; set; }

    [TomlPropertyName("mounted_deep_probe_interval_seconds")]
    public int? MountedDeepProbeIntervalSeconds { get; set; }

    [TomlPropertyName("suspend_unmount_timeout_seconds")]
    public int? SuspendUnmountTimeoutSeconds { get; set; }
}

internal sealed class HostConfigRaw
{
    [TomlPropertyName("display_name")]
    public string? DisplayName { get; set; }

    [TomlPropertyName("hostname")]
    public string? Hostname { get; set; }

    [TomlPropertyName("port")]
    public int? Port { get; set; }

    [TomlPropertyName("user")]
    public string? User { get; set; }

    [TomlPropertyName("identity_file")]
    public string? IdentityFile { get; set; }

    [TomlPropertyName("mount")]
    public MountConfigRaw? Mount { get; set; }

    [TomlPropertyName("session")]
    public SessionConfigRaw? Session { get; set; }

    [TomlPropertyName("probe")]
    public ProbeConfigRaw? Probe { get; set; }
}

internal sealed class MountConfigRaw
{
    [TomlPropertyName("mode")]
    public string? Mode { get; set; }

    [TomlPropertyName("drive")]
    public string? Drive { get; set; }

    [TomlPropertyName("remote_path")]
    public string? RemotePath { get; set; }

    [TomlPropertyName("vfs_cache_mode")]
    public string? VfsCacheMode { get; set; }

    [TomlPropertyName("network_mode")]
    public bool? NetworkMode { get; set; }

    [TomlPropertyName("idle_unmount_seconds")]
    public int? IdleUnmountSeconds { get; set; }
}

internal sealed class SessionConfigRaw
{
    [TomlPropertyName("autostart")]
    public bool? Autostart { get; set; }

    [TomlPropertyName("reconnect")]
    public bool? Reconnect { get; set; }

    [TomlPropertyName("tmux")]
    public bool? Tmux { get; set; }

    [TomlPropertyName("tmux_session")]
    public string? TmuxSession { get; set; }

    [TomlPropertyName("tab_color")]
    public string? TabColor { get; set; }

    [TomlPropertyName("color_scheme")]
    public string? ColorScheme { get; set; }
}

// deep_probe never did anything: the deep probe always runs (ADR-016), and still does (bs-06jr).
[RetiredTomlKey("deep_probe")]
internal sealed class ProbeConfigRaw
{
    [TomlPropertyName("interval_seconds")]
    public int? IntervalSeconds { get; set; }
}
