using System.IO;
using Bosun.Configuration;
using Microsoft.Extensions.Logging;

namespace Bosun.Hosting;

/// <summary>Real, filesystem-backed <see cref="IFirstRunConfigBootstrapper"/> (bs-008). Production
/// only -- tests always inject a fake pointed at a temp directory.</summary>
public sealed class FirstRunConfigBootstrapper : IFirstRunConfigBootstrapper
{
    private readonly ILogger<FirstRunConfigBootstrapper>? _logger;

    public FirstRunConfigBootstrapper(ILogger<FirstRunConfigBootstrapper>? logger = null)
    {
        _logger = logger;
    }

    /// <summary>
    /// <b>A crash inside the writer's replace (bs-425x).</b> <c>HostConfigWriter</c> replaces the file with
    /// <c>File.Replace</c>, which is two renames: <c>hosts.toml</c> becomes <c>hosts.toml.bak</c>, then the
    /// temp file (<c>.hosts.toml.tmp-*</c>) becomes <c>hosts.toml</c>. A crash or power loss between them
    /// leaves no <c>hosts.toml</c>, the user's previous file as <c>.bak</c> and the new text in the temp
    /// file. Treating that as "first run" would write the template, and the next save would then put the
    /// template in <c>.bak</c>: the configuration would be gone. So a missing <c>hosts.toml</c> with a
    /// <c>.bak</c> AND a leftover temp file (the signature of this crash) is repaired by renaming the
    /// backup back, with a warning, and the template is not written. If the rename fails the exception
    /// escapes, naming the backup, and startup reports an unreadable configuration as it would for any
    /// other read failure. Without a leftover temp file the user deleted the file on purpose, and the
    /// template is written as before (the <c>.bak</c> is then left alone for them).
    /// <para>
    /// Leftover temp files are removed once <c>hosts.toml</c> is in place, so the signature cannot go stale
    /// and meet a later deliberate delete. This runs before the store and the writer exist and after the
    /// single-instance guard is held, so no running save owns a temp file.
    /// </para>
    /// </summary>
    public bool EnsureConfigExists(string configPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(configPath);

        var fullPath = Path.GetFullPath(configPath);
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new ArgumentException($"'{configPath}' has no containing directory.", nameof(configPath));

        // Unconditional, even when the file already exists: this is the guarantee that lets
        // StartupOrchestrator resolve IHostConfigStore (and therefore construct
        // FileSystemConfigWatcher, whose constructor throws if its directory is missing)
        // immediately afterward without a separate existence check of its own.
        Directory.CreateDirectory(directory);

        var backupPath = fullPath + HostConfigWriter.BackupSuffix;

        if (!File.Exists(fullPath) && File.Exists(backupPath) && LeftoverTempFiles(directory, fullPath).Count > 0)
        {
            try
            {
                File.Move(backupPath, fullPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException(
                    $"'{fullPath}' is missing and could not be restored from its backup '{backupPath}' " +
                    $"({ex.Message}). A save was interrupted; copy the backup back to '{fullPath}' by hand, " +
                    "then start Bosun again.", ex);
            }

            _logger?.LogWarning(
                "{ConfigPath} was missing but {BackupPath} and a temp file from an interrupted save were found; " +
                "restored it from the backup instead of writing a first-run template. The interrupted save's " +
                "changes were not applied.", fullPath, backupPath);
        }

        var existed = File.Exists(fullPath);
        if (!existed)
        {
            File.WriteAllText(fullPath, FirstRunConfigTemplate.Content);
        }

        RemoveLeftoverTempFiles(directory, fullPath);
        return !existed;
    }

    private static List<string> LeftoverTempFiles(string directory, string fullPath) =>
        Directory.EnumerateFiles(directory, "." + Path.GetFileName(fullPath) + ".tmp-*").ToList();

    private void RemoveLeftoverTempFiles(string directory, string fullPath)
    {
        foreach (var temp in LeftoverTempFiles(directory, fullPath))
        {
            try
            {
                File.SetAttributes(temp, FileAttributes.Normal);
                File.Delete(temp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger?.LogWarning(ex, "Could not remove the leftover temp file {TempFile}", temp);
            }
        }
    }
}

/// <summary>
/// The template <see cref="FirstRunConfigBootstrapper"/> writes to a fresh
/// <c>%LOCALAPPDATA%\Bosun\hosts.toml</c> (ADR-012 Decision 4, bs-008). The <c>[global]</c> block
/// is built from <see cref="GlobalConfig"/>'s own default constants, not hand-copied literals, so
/// this cannot silently drift from the values <c>ConfigParser</c> would apply anyway if the block
/// were absent entirely. The example-host guidance below is a hand-maintained copy of
/// config/hosts.example.toml with every host block commented out -- ADR-012 Decision 2 is
/// explicit that shipping a template which tries to mount <c>nas.example.internal</c> on first
/// launch is worse than no config at all, so nothing here is active. Keep this in sync with
/// config/hosts.example.toml when that file's shape changes.
/// </summary>
internal static class FirstRunConfigTemplate
{
    public static string Content { get; } = Build();

    private static string Build()
    {
        var backoffSeconds = string.Join(", ", GlobalConfig.DefaultBackoffSeconds);
        var rcloneConfigPath = GlobalConfig.DefaultRcloneConfigPath.Replace("\\", "\\\\", StringComparison.Ordinal);
        var startWithWindows = GlobalConfig.DefaultStartWithWindows ? "true" : "false";

        return $$"""
            # Bosun host configuration
            #
            # Created automatically on first run. Configures zero hosts -- Bosun will not attempt
            # to reach or mount anything until you add a host from its window, or a [hosts.<key>]
            # section below (Bosun reloads this file when you save it; no restart is needed).
            # Full schema: docs/CONFIG-SCHEMA.md. This file is yours to edit. Bosun creates it
            # once, the first time it finds nothing here, and rewrites the whole file whenever you
            # save a host from its window, keeping one .bak copy of the file it replaced, so
            # comments you add here do not survive such a save.
            #
            # An annotated, fuller example lives at config/hosts.example.toml in the Bosun
            # repository. The commented-out block below is a copy of one entry from it, to get you
            # started -- uncomment and edit it (hostname, user, identity_file, drive, remote_path
            # at minimum), or write your own from scratch.

            [global]
            rclone_rc_port                  = {{GlobalConfig.DefaultRcloneRcPort}}
            rclone_config_path              = "{{rcloneConfigPath}}"
            probe_timeout_seconds           = {{GlobalConfig.DefaultProbeTimeoutSeconds}}
            failures_before_unmount         = {{GlobalConfig.DefaultFailuresBeforeUnmount}}
            backoff_seconds                 = [{{backoffSeconds}}]
            mounted_probe_interval_seconds  = {{GlobalConfig.DefaultMountedProbeIntervalSeconds}}
            mounted_deep_probe_interval_seconds = {{GlobalConfig.DefaultMountedDeepProbeIntervalSeconds}}
            suspend_unmount_timeout_seconds = {{GlobalConfig.DefaultSuspendUnmountTimeoutSeconds}}
            start_with_windows              = {{startWithWindows}}

            # NOT BUILT YET: this setting has no effect in this version.
            # Restore Claude Code sessions after a reboot or a Terminal exit (ADR-021). Off unless
            # you set it: turning it on leads to a plugin you install into your own Claude Code.
            # [claude_sessions]
            # enabled = false

            # NOT BUILT YET: leave this off. There are no remote tools in this version.
            # Start and resume Claude Code sessions remotely, from a Claude chat (ADR-024). Off unless
            # you set it. When enabled, development_area is required. If the folder goes missing the
            # remote tools stop working, but Bosun itself keeps running. The tunnel and Access settings
            # are required too; the service token's secret never goes in this file.
            # [remote_sessions]
            # enabled                 = false
            # development_area        = "%USERPROFILE%\\Development"
            # listen_port             = 47821                          # loopback port cloudflared points at; this is the default
            # tunnel_hostname         = "bosun.example.com"            # the public name of the tunnel
            # access_team_domain      = "yourteam.cloudflareaccess.com"
            # access_audience         = "<the Access application's AUD tag>"
            # allowed_email           = "you@example.com"              # at least one of allowed_email ...
            # service_token_client_id = "<CF-Access-Client-Id>"        # ... or service_token_client_id


            # An always-on box on the LAN. Persistent mount, quiet session.
            # [hosts.example-nas]
            # display_name  = "Example NAS"
            # hostname      = "nas.example.internal"
            # port          = 22
            # user          = "youruser"
            # identity_file = "~/.ssh/id_ed25519"
            #
            #   [hosts.example-nas.mount]
            #   mode                 = "persistent"
            #   drive                = "N:"
            #   remote_path          = "/volume1/share"
            #   vfs_cache_mode       = "writes"
            #   network_mode         = true
            #   idle_unmount_seconds = 0
            #
            #   [hosts.example-nas.session]
            #   autostart    = false
            #   reconnect    = true
            #   tmux         = true
            #   tmux_session = "main"
            #   tab_color    = "#2D5F3F"
            #   color_scheme = "Campbell"
            #
            #   [hosts.example-nas.probe]
            #   interval_seconds = 60
            #   deep_probe       = true
            """;
    }
}
