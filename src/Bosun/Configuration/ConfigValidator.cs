using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Bosun.Rclone;

namespace Bosun.Configuration;

/// <summary>
/// A single, locatable validation failure. <see cref="Rule"/> identifies which
/// docs/CONFIG-SCHEMA.md rule fired (stable, kebab-case, safe to assert on in tests);
/// <see cref="Message"/> is the human-readable, locatable text (which host, which field, what
/// was wrong).
/// </summary>
public sealed record ConfigValidationError(string Rule, string Message)
{
    public override string ToString() => Message;
}

/// <summary>Result of <see cref="ConfigValidator.Validate"/>. Never partial: either
/// <see cref="Errors"/> is empty and the config is good to adopt whole, or it is not and the
/// whole config must be rejected (docs/ARCHITECTURE.md §6).</summary>
public sealed record ConfigValidationResult(IReadOnlyList<ConfigValidationError> Errors)
{
    public bool IsValid => Errors.Count == 0;

    public static readonly ConfigValidationResult Valid = new([]);
}

/// <summary>
/// Every rule in docs/CONFIG-SCHEMA.md's "Validation rules" section (bs-c0g). A pure function
/// over the already-bound <see cref="BosunConfig"/> (see <see cref="ConfigParser"/>) — the only
/// I/O is the identity-file existence check, and that is injected so tests never depend on the
/// developer's real <c>~/.ssh</c> contents.
/// </summary>
public static class ConfigValidator
{
    // \A and \z, NOT ^ and $. docs/CONFIG-SCHEMA.md writes the rule as ^[D-Z]:$, but in .NET `$`
    // also matches immediately before a trailing newline, so "D:\n" -- expressible in a TOML basic
    // string -- passed validation with zero errors and would have reached mount/mount verbatim as
    // the mount point. \z anchors to the true end of input. Caught by an independent adversarial
    // test (Validate_DriveWithATrailingNewline_IsRejected); do not "simplify" this back.
    private static readonly Regex DriveLetterPattern = new(@"\A[D-Z]:\z", RegexOptions.Compiled);

    // bs-lrd / bs-mb2: an allow-list, not a deny-list. A deny-list of {off, minimal} let any
    // typo ("wirtes") or any casing rclone itself accepts ("Off", "OFF") straight through
    // validation and into mount/mount, where it only failed once the mount was already
    // attempted. Invariant I6 makes "writes" a correctness floor, so anything not affirmatively
    // known-safe is rejected -- compared case-insensitively, because rclone's own flag parsing
    // does not care about case and neither should we.
    private static readonly IReadOnlySet<string> AllowedVfsCacheModes =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "writes", "full" };

    private const int MinValidRcloneRcPort = 1;
    private const int MaxValidRcloneRcPort = 65535;

    private const int MinValidHostPort = 1;
    private const int MaxValidHostPort = 65535;

    // bs-6fj: hostname, user, tmux_session, port and identity_file reach an ssh command line that
    // FragmentProfileGenerator builds by string interpolation and that, with session.reconnect on,
    // runs inside a cmd.exe loop. They are therefore checked against allow-lists and REJECTED at
    // load -- never escaped or rewritten, because a value that needed escaping is a value the
    // author did not mean. \A and \z for the same reason as DriveLetterPattern: .NET's `$` matches
    // before a trailing newline, and a newline is exactly what these rules exist to keep out.
    //
    // user and tmux_session: ASCII letters, digits, '.', '_', '-' only, non-empty. A leading '-'
    // (read by ssh or tmux as an option, e.g. -oProxyCommand=...) is excluded separately.
    private static readonly Regex SafeNameCharactersPattern = new(@"\A[A-Za-z0-9._-]+\z", RegexOptions.Compiled);

    // One RFC 1123 DNS label: ASCII letters, digits and '-', 1-63 long, no leading or trailing '-'.
    private static readonly Regex DnsLabelPattern =
        new(@"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\z", RegexOptions.Compiled);

    // An IPv6 literal is hex digits, ':' and (for the embedded-IPv4 form ::ffff:192.0.2.1) '.'.
    // Checked BEFORE IPAddress.TryParse, which would also accept '[...]' brackets and a '%zone'
    // suffix -- neither is allowed here (see docs/CONFIG-SCHEMA.md, rule invalid-hostname).
    private static readonly Regex Ipv6CharactersPattern = new(@"\A[0-9A-Fa-f:.]+\z", RegexOptions.Compiled);

    private const int MaxHostnameLength = 253; // RFC 1123 / RFC 1035: 253 characters in text form.

    /// <summary>
    /// Validates <paramref name="config"/>, returning every rule violation found — never just
    /// the first (docs/CONFIG-SCHEMA.md: "A config violating two rules must report both").
    /// </summary>
    /// <param name="config">The bound config to validate.</param>
    /// <param name="identityFileExists">
    /// Injected existence check for <c>identity_file</c>, called with the path after leading
    /// <c>~</c> expansion. Defaults to a real <see cref="File.Exists(string)"/> check against the
    /// current user's profile when null — production callers may omit it, but no test should:
    /// pass a fake so tests never depend on the developer's real <c>~/.ssh</c> contents.
    /// </param>
    public static ConfigValidationResult Validate(
        BosunConfig config,
        Func<string, bool>? identityFileExists = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        identityFileExists ??= DefaultIdentityFileExists;

        var errors = new List<ConfigValidationError>();

        ValidateGlobal(config.Global, errors);
        ValidateRemoteSessions(config.RemoteSessions, errors);
        ValidateDuplicateDisplayNames(config.Hosts, errors);
        ValidateDriveCollisions(config.Hosts, errors);

        foreach (var host in config.Hosts.Values)
        {
            ValidateHost(host, identityFileExists, errors);
        }

        return errors.Count == 0 ? ConfigValidationResult.Valid : new ConfigValidationResult(errors);
    }

    // ADR-024 / docs/CONFIG-SCHEMA.md "Remote sessions": off means nothing is checked (a stale path in
    // a disabled table must not stop Bosun starting). On means development_area must be written down --
    // there is no default, because guessing a folder is exactly what the tools must not do.
    //
    // Whether the folder EXISTS is deliberately not checked here (bs-4xw.16). Bosun rejects a whole
    // config on any validation error, so an existence rule would make a renamed or deleted development
    // folder refuse startup (no mounts, no Terminal profiles), reject every reload, and refuse every
    // host save. A folder that goes missing must switch off only the remote tools; each remote tool
    // checks the folder when it runs. So this reads the literal value only: no %VAR% expansion and no
    // file-system access.
    private static void ValidateRemoteSessions(RemoteSessionsConfig remoteSessions, List<ConfigValidationError> errors)
    {
        if (remoteSessions.Enabled && string.IsNullOrWhiteSpace(remoteSessions.DevelopmentArea))
        {
            errors.Add(new ConfigValidationError(
                "remote-sessions-development-area-required",
                "remote_sessions.development_area is required when remote_sessions.enabled is true"));
        }
    }

    private static void ValidateGlobal(GlobalConfig global, List<ConfigValidationError> errors)
    {
        if (global.BackoffSeconds.Count == 0 || global.BackoffSeconds.Any(v => v <= 0))
        {
            errors.Add(new ConfigValidationError(
                "invalid-backoff-seconds",
                $"global.backoff_seconds must be non-empty and contain only positive values (got [{string.Join(", ", global.BackoffSeconds)}])"));
        }

        // ADR-011: absent already defaulted to 60 by ConfigParser. By the time it reaches here
        // it is never "absent" -- only an explicit zero/negative value is rejected.
        if (global.MountedProbeIntervalSeconds <= 0)
        {
            errors.Add(new ConfigValidationError(
                "invalid-mounted-probe-interval",
                $"global.mounted_probe_interval_seconds must be positive (got {global.MountedProbeIntervalSeconds}) -- a mounted host must always have a probe cadence (ADR-011)"));
        }

        // bs-2eg / ADR-016: the same shape of hole ADR-011 closed for mounted_probe_interval_seconds,
        // now for the periodic DEEP probe run while Mounted. Absent already defaulted to 300 by
        // ConfigParser; only an explicit zero/negative reaches here.
        if (global.MountedDeepProbeIntervalSeconds <= 0)
        {
            errors.Add(new ConfigValidationError(
                "invalid-mounted-deep-probe-interval",
                $"global.mounted_deep_probe_interval_seconds must be positive (got {global.MountedDeepProbeIntervalSeconds}) -- a mounted host's SSH channel must always be verified, not just its TCP reachability (ADR-016)"));
        }

        // bs-z3y: the same shape of hole ADR-011 closed for mounted_probe_interval_seconds.
        // Depending on how MountSupervisor's ">=" comparison reads, 0 means either "unmount on
        // the very next probe tick" or -- the actually observed direction -- "never unmount",
        // because ConsecutiveMountedFailures never reaches a threshold of 0 by incrementing from
        // 0. Either way it is a direct Invariant I2 violation, so anything below 1 is rejected
        // outright rather than left to the runtime clamp in MountSupervisor.
        if (global.FailuresBeforeUnmount < 1)
        {
            errors.Add(new ConfigValidationError(
                "invalid-failures-before-unmount",
                $"global.failures_before_unmount must be at least 1 (got {global.FailuresBeforeUnmount}) -- below 1 a mounted host is never unmounted on probe failure (Invariant I2)"));
        }

        if (global.ProbeTimeoutSeconds <= 0)
        {
            errors.Add(new ConfigValidationError(
                "invalid-probe-timeout",
                $"global.probe_timeout_seconds must be positive (got {global.ProbeTimeoutSeconds})"));
        }

        if (global.RcloneRcPort is < MinValidRcloneRcPort or > MaxValidRcloneRcPort)
        {
            errors.Add(new ConfigValidationError(
                "invalid-rclone-rc-port",
                $"global.rclone_rc_port must be between {MinValidRcloneRcPort} and {MaxValidRcloneRcPort} (got {global.RcloneRcPort})"));
        }

        if (global.SuspendUnmountTimeoutSeconds <= 0)
        {
            errors.Add(new ConfigValidationError(
                "invalid-suspend-unmount-timeout",
                $"global.suspend_unmount_timeout_seconds must be positive (got {global.SuspendUnmountTimeoutSeconds}) -- Invariant I8 requires unmounting before suspend within this window"));
        }
    }

    private static void ValidateDuplicateDisplayNames(
        IReadOnlyDictionary<string, HostConfig> hosts,
        List<ConfigValidationError> errors)
    {
        // bs-5bk: case-insensitive. E7 emits Windows Terminal profiles named from display_name,
        // and `wt -p` has undocumented tie-breaking on a collision -- "Prod" and "prod" are the
        // same hazard as an exact duplicate, just spelled differently.
        foreach (var group in hosts.Values.GroupBy(h => h.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Count() > 1)
            {
                var keys = string.Join(", ", group.Select(h => h.Key).OrderBy(k => k, StringComparer.Ordinal));
                errors.Add(new ConfigValidationError(
                    "duplicate-display-name",
                    $"display_name '{group.Key}' is used by more than one host ({keys}) -- profile launching (wt -p) is not deterministic on a collision (compared case-insensitively)"));
            }
        }
    }

    private static void ValidateDriveCollisions(
        IReadOnlyDictionary<string, HostConfig> hosts,
        List<ConfigValidationError> errors)
    {
        // bs-5bk item 2 (maintainer decision 2026-11-01): a mode = "none" host mounts nothing, so it
        // claims no drive letter -- a jump host with a stale `drive = "N:"` left behind must not
        // stop the NAS using N:. It is excluded here only; its letter's FORMAT is still checked
        // unconditionally in ValidateHost. If the host later flips to a mounting mode, it joins the
        // collision check at that point, which is when the letter starts to mean something.
        foreach (var group in hosts.Values
                     .Where(h => h.Mount.Mode != MountMode.None)
                     .Where(h => h.Mount.Drive is not null)
                     .GroupBy(h => h.Mount.Drive, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Count() > 1)
            {
                var keys = string.Join(", ", group.Select(h => h.Key).OrderBy(k => k, StringComparer.Ordinal));
                errors.Add(new ConfigValidationError(
                    "drive-collision",
                    $"drive '{group.Key}' is claimed by more than one host ({keys}) -- drive collisions are never auto-resolved"));
            }
        }
    }

    // bs-3ip: every host gets an rclone remote named bosun-<key> (RcloneRemoteNaming), whatever its
    // mount mode, because the provisioner runs for all hosts. A bare TOML key is always legal once
    // prefixed, but a quoted key ([hosts."a:b"], [hosts."trailing "], [hosts.""]) is arbitrary
    // text. Without this rule that surfaced as an rc error (or, for an empty key, an
    // ArgumentException from RemoteNameFor) at provisioning time instead of a locatable config
    // error. An empty key is reported here too rather than allowed to reach RemoteNameFor.
    private static void ValidateRemoteName(HostConfig host, List<ConfigValidationError> errors)
    {
        if (string.IsNullOrEmpty(host.Key))
        {
            errors.Add(new ConfigValidationError(
                "invalid-rclone-remote-name",
                "hosts.\"\": the host key is empty, so no rclone remote name can be derived for it -- give the [hosts.<key>] table a non-empty key"));
            return;
        }

        var remoteName = RcloneRemoteNaming.RemoteNameFor(host.Key);
        if (!RcloneRemoteNaming.IsLegalRemoteName(remoteName))
        {
            errors.Add(new ConfigValidationError(
                "invalid-rclone-remote-name",
                $"hosts.{host.Key}: the host key '{host.Key}' makes the rclone remote name '{remoteName}', which rclone rejects " +
                $"(a remote name {RcloneRemoteNaming.RemoteNameRuleDescription}) -- rename the [hosts.{host.Key}] table"));
        }
    }

    private static void ValidateHost(
        HostConfig host,
        Func<string, bool> identityFileExists,
        List<ConfigValidationError> errors)
    {
        ValidateRemoteName(host, errors);

        if (host.Mount.Mode != MountMode.None)
        {
            if (string.IsNullOrEmpty(host.Mount.Drive) || string.IsNullOrEmpty(host.Mount.RemotePath))
            {
                errors.Add(new ConfigValidationError(
                    "mount-missing-drive-or-remote-path",
                    $"hosts.{host.Key}: mount.mode = '{ToTomlValue(host.Mount.Mode)}' requires both mount.drive and mount.remote_path"));
            }
        }

        if (host.Mount.Drive is not null && !DriveLetterPattern.IsMatch(host.Mount.Drive))
        {
            errors.Add(new ConfigValidationError(
                "invalid-drive-letter",
                $"hosts.{host.Key}: mount.drive '{host.Mount.Drive}' does not match ^[D-Z]:$ (A-C reserved)"));
        }

        // bs-lrd / bs-mb2: allow-list, not deny-list -- absent (null) is not an error here; a
        // missing field is defaulted to "writes" by ConfigParser (the config layer), so nothing
        // downstream ever sees a null. Only an explicitly-supplied, unrecognised value fires.
        if (host.Mount.VfsCacheMode is not null && !AllowedVfsCacheModes.Contains(host.Mount.VfsCacheMode))
        {
            errors.Add(new ConfigValidationError(
                "invalid-vfs-cache-mode",
                $"hosts.{host.Key}: mount.vfs_cache_mode '{host.Mount.VfsCacheMode}' is not one of {{writes, full}} -- 'writes' is the floor (Invariant I6)"));
        }

        // bs-b8t: I7 requires --network-mode on every mount. The field exists "for debugging
        // only" per docs/CONFIG-SCHEMA.md, but an explicit `false` is an authoring mistake that
        // previously passed validation silently and was only ever caught by RcloneClient
        // hardcoding true into the mount/mount body -- the config the user wrote and the mount
        // that actually happened silently disagreed. Reject it here instead.
        if (host.Mount.NetworkMode == false)
        {
            errors.Add(new ConfigValidationError(
                "invalid-network-mode",
                $"hosts.{host.Key}: mount.network_mode must be true (Invariant I7) -- got false"));
        }

        if (host.Mount.IdleUnmountSeconds is < 0)
        {
            errors.Add(new ConfigValidationError(
                "negative-idle-unmount-seconds",
                $"hosts.{host.Key}: mount.idle_unmount_seconds must not be negative (got {host.Mount.IdleUnmountSeconds})"));
        }

        ValidateSshCommandLineValues(host, errors);

        if (!identityFileExists(ExpandHome(host.IdentityFile)))
        {
            errors.Add(new ConfigValidationError(
                "identity-file-not-found",
                $"hosts.{host.Key}: identity_file '{host.IdentityFile}' does not resolve to an existing file"));
        }

        if (host.Probe.IntervalSeconds < 0)
        {
            errors.Add(new ConfigValidationError(
                "negative-probe-interval",
                $"hosts.{host.Key}: probe.interval_seconds must not be negative (got {host.Probe.IntervalSeconds})"));
        }

        // bs-ze7: without this, `tmux = true` with no `tmux_session` passed validation cleanly and
        // FragmentProfileGenerator silently fell back to "main" -- fine for a single host, but two
        // hosts both omitting tmux_session would silently share a tmux session name with no warning
        // anywhere. The generator's fallback stays as defence-in-depth (see its own doc comment);
        // this is the rule that should catch it first.
        if (host.Session.Tmux && string.IsNullOrEmpty(host.Session.TmuxSession))
        {
            errors.Add(new ConfigValidationError(
                "tmux-requires-session",
                $"hosts.{host.Key}: session.tmux = true requires a non-empty session.tmux_session"));
        }
    }

    // bs-6fj. See the comments above SafeNameCharactersPattern for why these are allow-lists that
    // reject rather than escape.
    private static void ValidateSshCommandLineValues(HostConfig host, List<ConfigValidationError> errors)
    {
        if (!IsValidHostname(host.Hostname))
        {
            errors.Add(new ConfigValidationError(
                "invalid-hostname",
                $"hosts.{host.Key}: hostname '{host.Hostname}' is not a DNS name (letters, digits and '-' in dot-separated labels, no leading or trailing '-' in a label), an IPv4 address or an unbracketed IPv6 address"));
        }

        if (!IsSafeName(host.User))
        {
            errors.Add(new ConfigValidationError(
                "invalid-user",
                $"hosts.{host.Key}: user '{host.User}' must be non-empty, use only letters, digits, '.', '_' and '-', and not start with '-'"));
        }

        if (host.Port is < MinValidHostPort or > MaxValidHostPort)
        {
            errors.Add(new ConfigValidationError(
                "invalid-port",
                $"hosts.{host.Key}: port must be between {MinValidHostPort} and {MaxValidHostPort} (got {host.Port})"));
        }

        // Only when a value is given: an empty tmux_session with tmux = true is the
        // tmux-requires-session rule's business, not this one's.
        if (!string.IsNullOrEmpty(host.Session.TmuxSession) && !IsSafeName(host.Session.TmuxSession))
        {
            errors.Add(new ConfigValidationError(
                "invalid-tmux-session",
                $"hosts.{host.Key}: session.tmux_session '{host.Session.TmuxSession}' must use only letters, digits, '.', '_' and '-', and not start with '-'"));
        }

        // The path is written inside double quotes into a cmd.exe command line. Only a leading '~'
        // is ever expanded (ExpandHome), so '%VAR%' was never supported and loses nothing here.
        // A trailing backslash would turn the closing quote into a literal \" when Windows splits
        // the arguments, so -i would swallow the rest of the line.
        if (host.IdentityFile is not null
            && (host.IdentityFile.Any(c => c is '"' or '%' or '!' || char.IsControl(c)) || host.IdentityFile.EndsWith('\\')))
        {
            errors.Add(new ConfigValidationError(
                "invalid-identity-file-characters",
                $"hosts.{host.Key}: identity_file must not contain a double quote, '%', '!' or a control character, or end with a backslash (the path is placed inside a cmd.exe command line)"));
        }
    }

    private static bool IsSafeName(string? value) =>
        !string.IsNullOrEmpty(value) && value[0] != '-' && SafeNameCharactersPattern.IsMatch(value);

    /// <summary>An RFC 1123 DNS name (a single-label alias such as <c>nas</c> included), an IPv4
    /// literal (itself a legal string under the DNS grammar) or an unbracketed IPv6 literal. A
    /// leading <c>-</c> needs no rule of its own: every label must start with a letter or digit, and
    /// an IPv6 literal cannot contain one.</summary>
    internal static bool IsValidHostname(string? hostname)
    {
        if (string.IsNullOrEmpty(hostname))
        {
            return false;
        }

        if (hostname.Contains(':'))
        {
            return Ipv6CharactersPattern.IsMatch(hostname)
                && IPAddress.TryParse(hostname, out var address)
                && address.AddressFamily == AddressFamily.InterNetworkV6;
        }

        if (hostname.Length > MaxHostnameLength)
        {
            return false;
        }

        return hostname.Split('.').All(label => DnsLabelPattern.IsMatch(label));
    }

    private static string ToTomlValue(MountMode mode) => mode switch
    {
        MountMode.Persistent => "persistent",
        MountMode.OnDemand => "on-demand",
        MountMode.None => "none",
        _ => mode.ToString(),
    };

    /// <summary>Expands a leading <c>~</c> (as <c>~/...</c> or bare <c>~</c>) to the current
    /// user's profile directory. TOML text and the bound model keep the literal, unexpanded
    /// path (docs/CONFIG-SCHEMA.md examples write <c>~/.ssh/id_ed25519</c>); expansion is purely
    /// an implementation detail of resolving the existence check.</summary>
    internal static string ExpandHome(string path)
    {
        if (path.Length == 0 || path[0] != '~')
        {
            return path;
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (path.Length == 1)
        {
            return userProfile;
        }

        return path[1] is '/' or '\\'
            ? Path.Combine(userProfile, path[2..])
            : path;
    }

    private static bool DefaultIdentityFileExists(string path) => File.Exists(path);
}
