using Bosun.Health;

namespace Bosun.Repair;

/// <summary>The one-click actions the health banner and the tray's "Repair" menu offer (bs-aoz, ADR-020
/// Decision 5), plus the banner's "Dismiss".</summary>
public enum RepairActionKind
{
    /// <summary>Stop the current <c>rclone rcd</c> and start a fresh one; every host is then reconciled
    /// from scratch.</summary>
    RestartRclone,

    /// <summary>Drain every mounted host, then re-probe: persistent hosts remount after a fresh probe,
    /// on-demand hosts stay unmounted.</summary>
    UnmountAllAndReprobe,

    /// <summary>Start a replacement Bosun and exit this one. Not counted against the watchdog's limit.</summary>
    RestartBosun,

    /// <summary>Remove the "Bosun restarted itself" notice. Banner only; it repairs nothing.</summary>
    DismissNotice,
}

/// <summary>
/// Which repair buttons the health banner shows, and in what order (bs-aoz). Pure, so the rule is a
/// table in one place that tests can read.
/// </summary>
/// <remarks>
/// <para>
/// <b>All three repairs are always offered</b> while the banner is up. The banner names one cause, but
/// "the top issue is rclone" does not mean Restart Bosun can never help, and a button that disappears
/// when a different issue sorts first is a button the user cannot find when they need it. What the
/// issue changes is the ORDER: the action most likely to fix it leads.
/// </para>
/// <list type="bullet">
/// <item><b>rclone issues</b> (<c>rclone.*</c>) and <c>mount.drain-stuck</c> (bs-7nc): Restart rclone first.</item>
/// <item><b>Everything else</b> (supervisor loop, watchdog, startup, the restart notice, an unknown
/// code): Restart Bosun first. A stalled or dead supervisor cannot be fixed from inside, and a
/// startup problem (config, WinFsp) is fixed by fixing it and starting again.</item>
/// </list>
/// <para>
/// <b>Dismiss</b> is offered, first, only when the top issue is <c>watchdog.restarted</c>: that notice
/// is information, and the thing the user most plausibly wants to do with it is make it go away. When
/// it is not the top issue it is listed under "N more", and the banner puts its own Dismiss there
/// (bs-mhs), so the notice never has to wait out its 24 hours.
/// </para>
/// </remarks>
public static class RepairActionPlan
{
    /// <summary>The order in the tray's Repair submenu. Fixed: a menu whose items move is hard to use.</summary>
    public static IReadOnlyList<RepairActionKind> TrayOrder { get; } =
        [RepairActionKind.RestartRclone, RepairActionKind.UnmountAllAndReprobe, RepairActionKind.RestartBosun];

    /// <summary>The banner's buttons for an issue with code <paramref name="topIssueCode"/>, in order.</summary>
    public static IReadOnlyList<RepairActionKind> ForIssue(string? topIssueCode)
    {
        if (topIssueCode is null)
        {
            return [];
        }

        if (topIssueCode.StartsWith("rclone.", StringComparison.Ordinal))
        {
            return [RepairActionKind.RestartRclone, RepairActionKind.UnmountAllAndReprobe, RepairActionKind.RestartBosun];
        }

        // bs-kj5: a hosts.toml with errors is fixed by editing the file. Restarting Bosun onto it would
        // make things worse (startup.config-invalid), and rclone and the mounts are not involved.
        // bs-0vp: the same for a file with settings Bosun does not recognise -- nothing a button can fix.
        // bs-4xw.21: and for a remote listener that did not start (a taken port, an unusable folder):
        // rclone and the mounts are not involved, and the retry happens on the next reload.
        if (topIssueCode is HealthIssueCodes.ConfigReloadFailed or HealthIssueCodes.ConfigUnknownKeys
            or HealthIssueCodes.RemoteListenerFailed)
        {
            return [];
        }

        // bs-7nc: a drive rclone cannot confirm unmounted is an rcd that is stuck, so the restart leads.
        if (topIssueCode == HealthIssueCodes.MountDrainStuck)
        {
            return [RepairActionKind.RestartRclone, RepairActionKind.UnmountAllAndReprobe, RepairActionKind.RestartBosun];
        }

        if (IsDismissible(topIssueCode))
        {
            return
            [
                RepairActionKind.DismissNotice,
                RepairActionKind.RestartBosun,
                RepairActionKind.RestartRclone,
                RepairActionKind.UnmountAllAndReprobe,
            ];
        }

        return [RepairActionKind.RestartBosun, RepairActionKind.RestartRclone, RepairActionKind.UnmountAllAndReprobe];
    }

    /// <summary>Whether an issue with this code is a notice the user can dismiss (bs-mhs): offered on the
    /// top issue by <see cref="ForIssue"/>, and on the same issue listed under "N more" by the banner.</summary>
    public static bool IsDismissible(string code) => code == HealthIssueCodes.WatchdogRestarted;

    public static string Label(RepairActionKind kind) => kind switch
    {
        RepairActionKind.RestartRclone => "Restart rclone",
        RepairActionKind.UnmountAllAndReprobe => "Unmount all & re-probe",
        RepairActionKind.RestartBosun => "Restart Bosun",
        RepairActionKind.DismissNotice => "Dismiss",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled RepairActionKind value."),
    };
}
