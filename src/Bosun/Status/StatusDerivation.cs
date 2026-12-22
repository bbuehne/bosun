using Bosun.Configuration;
using Bosun.Rclone;
using Bosun.Supervisor;

namespace Bosun.Status;

/// <summary>
/// Pure derivation: <see cref="HostMountSnapshot"/> (+ that host's <see cref="HostConfig"/>) in, <see cref="HostStatusRow"/> out; a list of rows in,
/// <see cref="AggregateHealth"/> out. No I/O, no clock, no WPF -- everything here is a plain
/// function of its arguments, which is what makes it exhaustively table-testable (bs-ww9.6).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this exists as its own static class rather than living inside a polling service.</b>
/// ADR-012 Decision 3's causal-messaging obligation is a DERIVATION problem, not a rendering one:
/// getting the wording right once, and pinning it with tests, beats every consumer (the tray icon,
/// the status window, and any future surface) inventing its own phrasing and drifting apart.
/// </para>
/// <para>
/// <b>Precedence, not independent checks.</b> <see cref="DeriveRow"/> is a ladder of
/// <c>if</c>/<c>else if</c>, evaluated top to bottom, because more than one condition can be true
/// of the same host at once and only one status text can be shown. The ordering itself encodes a
/// judgement call about which cause is most CURRENT/actionable when several are true
/// simultaneously -- see the inline reasoning at each rung.
/// </para>
/// </remarks>
public static class StatusDerivation
{
    /// <param name="provisioningFailure">Why <c>IRcloneRemoteProvisioner.EnsureRemoteAsync</c> failed for
    /// THIS host (bs-qwv), from <c>StartupReadiness.ProvisioningFailuresByHost</c>; <see langword="null"/>
    /// when it did not fail or was never attempted. Host-specific by nature, so it appears only on this
    /// host's row and never in the app-wide banner.</param>
    public static HostStatusRow DeriveRow(
        HostMountSnapshot snapshot, HostConfig hostConfig, string? provisioningFailure = null)
    {
        // bs-8y7x: the supervisor's own letter. While a letter change drains, the config already names the new one
        // but the drive that is up (and that Open in Explorer must open) is still the old one.
        var drive = snapshot.Drive ?? hostConfig.Mount.Drive;
        var mode = hostConfig.Mount.Mode;

        var (category, text) = DeriveCategoryAndText(snapshot, hostConfig, drive, mode, provisioningFailure);

        return new HostStatusRow
        {
            HostKey = snapshot.HostKey,
            DisplayName = hostConfig.DisplayName,
            State = snapshot.State,
            Mode = mode,
            Drive = drive,
            UserParked = snapshot.UserParked,
            LastTransitionUtc = snapshot.LastTransitionUtc,
            LastTransitionTrigger = snapshot.LastTransitionTrigger,
            Category = category,
            StatusText = text,
            ConsecutiveMountedFailures = snapshot.ConsecutiveMountedFailures,
            ConsecutiveDeepProbeFailures = snapshot.ConsecutiveDeepProbeFailures,
            ConsecutiveIdleFailures = snapshot.ConsecutiveIdleFailures,
            ConsecutiveMountFailures = snapshot.ConsecutiveMountFailures,
            LastMountFailureReason = snapshot.LastMountFailureReason,
            ProvisioningFailure = mode == MountMode.None ? null : provisioningFailure,
            UploadFailureCount = snapshot.UploadFailureCount,
        };
    }

    private static (StatusCategory Category, string Text) DeriveCategoryAndText(
        HostMountSnapshot snapshot, HostConfig hostConfig, string? drive, MountMode mode, string? provisioningFailure)
    {
        // Rung 0: mode = "none" is not one of the six causes at all -- there is no drive and never
        // will be. Checked first so nothing below has to special-case a null drive. Except while a drive is still
        // up or going down (bs-8y7x): setting a mounted host to none drains it, and "no mount configured" would
        // hide a live drive letter for as long as that takes.
        if (mode == MountMode.None && snapshot.State is not (MountState.Mounted or MountState.Mounting or MountState.Draining))
        {
            return (StatusCategory.NotConfigured, $"{hostConfig.DisplayName}: no mount configured");
        }

        // Rung 0a (bs-8y7x): mounted, but the host has recently failed the supervisor's checks. The icon is amber
        // for exactly this (ContributionOf), so the row says why; "is mounted" alone left an amber icon with no
        // cause. Ahead of the rungs below: a drive that may be heading for an unmount is the most urgent thing
        // to know about a drive that is up.
        if (snapshot.State == MountState.Mounted
            && (snapshot.ConsecutiveMountedFailures > 0 || snapshot.ConsecutiveDeepProbeFailures > 0))
        {
            return (StatusCategory.ProbesFailing, $"{drive} is mounted, but {ProbeFailureSentence(snapshot)}");
        }

        // Rung 0b (bs-qwv): this host's rclone remote could not be written. Ahead of "mounted"
        // because a drive that is up while its remote could not be rewritten is worth a flag. Since
        // bs-dh6n the supervisor does not mount (or remount) through a remote it does not know to match,
        // so this is a host that was mounted before the failure and whose definition has not changed; it is
        // flagged, not drained. The not-mounted cases are handled at rung 3b.
        if (provisioningFailure is not null && snapshot.State == MountState.Mounted)
        {
            return (StatusCategory.ProvisioningFailed, $"{drive} is mounted, but {ProvisioningFailureSentence(provisioningFailure)}");
        }

        // Rung 0c (bs-obf): mounted, but rclone has files it could not upload. Below the provisioning
        // failure (a possibly-wrong remote is the more fundamental statement) and above "healthy",
        // because the files the user wrote are not on the host. Host-specific: row only, no banner.
        if (snapshot.State == MountState.Mounted && snapshot.UploadFailureCount > 0)
        {
            var count = snapshot.UploadFailureCount;
            return (StatusCategory.UploadsFailing, $"{drive} is mounted, but {count} {(count == 1 ? "file" : "files")} failed to upload");
        }

        // Rung 1: Mounted is unconditionally healthy. Nothing below can be simultaneously true in
        // a way that should override "it is up and working" -- e.g. ConsecutiveMountFailures is a
        // history of PAST failed attempts to REACH Mounted, not a live condition of a host that is
        // sitting there Mounted right now.
        if (snapshot.State == MountState.Mounted)
        {
            return (StatusCategory.Healthy, $"{drive} is mounted");
        }

        // Rung 2: a user-requested unmount (ADR-015). Checked ahead of every fault case, including
        // process-wide unavailability -- the user does not want this host mounted right now, so
        // "why isn't it mounted" answers with the user's own action, not with WinFsp/reachability
        // detail they did not ask about.
        if (snapshot.UserParked)
        {
            return (StatusCategory.Parked, $"{drive} is parked -- you unmounted it; mount it again from the tray when you're ready");
        }

        // Rung 3: process-wide unavailability (bs-yvw.1). Ahead of this host's own reachability or
        // mount-failure history because it is the more fundamental blocker: even a perfectly
        // reachable, perfectly mountable host cannot enter Mounting while this gate is closed
        // (MountSupervisor.TryBeginMountAsync checks it before the deep probe). ADR-012 Decision 3's
        // own worked example is exactly this rung: "P: is not mounted -- WinFsp is not installed".
        //
        // bs-yyg: this is an APP-WIDE fault, identical for every host, so the row only points at the
        // health banner, which names the specific cause once. Repeating rclone's full fault message
        // here is what put the same (and, on 2026-10-01, wrong) sentence on every row.
        if (snapshot.MountUnavailableReason is { Length: > 0 } reason)
        {
            return (StatusCategory.MountingUnavailable, snapshot.MountUnavailableCause switch
            {
                MountingUnavailableCause.RcloneUnhealthy => "Waiting: rclone is not ready (see banner)",
                MountingUnavailableCause.WinFspMissing => "Waiting: WinFsp is not installed (see banner)",

                // No cause recorded (a snapshot built before the cause existed): keep the old text
                // rather than dropping the reason.
                _ => $"{drive} is not mounted -- {reason}",
            });
        }

        // Rung 3b (bs-qwv): this host's rclone remote could not be set up. Below process-wide
        // unavailability (which blocks every host and is the more fundamental statement) and below
        // Parked (the user's own request), but ahead of reachability and mount-failure history: with
        // no remote, no mount of this host can succeed however reachable it is, and unlike a probe
        // failure it will not resolve itself -- it clears only on a successful re-provision (an rclone
        // restart or a config change).
        if (provisioningFailure is not null)
        {
            return (StatusCategory.ProvisioningFailed, $"{drive} is not mounted -- {ProvisioningFailureSentence(provisioningFailure)}");
        }

        // Rung 4: genuinely unreachable right now. Ahead of the mount-failure ladder (rung 5) on
        // purpose -- a host can carry a nonzero ConsecutiveMountFailures from an EARLIER cycle (that
        // counter only resets on a successful mount) while ALSO being Unreachable at this exact
        // moment for an unrelated, more current reason. "It cannot even be reached" is the fresher
        // and more actionable fact; reporting a stale mount-failure count instead would be exactly
        // the misdirection ADR-012 Decision 3 exists to prevent.
        if (snapshot.State == MountState.Unreachable)
        {
            var attempts = snapshot.ConsecutiveIdleFailures;
            var text = attempts > 0
                ? $"{drive} is not mounted -- host unreachable after {attempts} consecutive failed {(attempts == 1 ? "probe" : "probes")}"
                : $"{drive} is not mounted -- host unreachable";
            return (StatusCategory.Unreachable, text);
        }

        // Rung 5: bs-ww9.4 -- reachable, but repeated mount attempts have failed. This is the case
        // that was previously invisible: TCP answers fine (never reaches Unreachable above), so
        // without this rung the host would fall all the way to the Pending catch-all and look like
        // nothing more than an ordinary in-progress retry, forever.
        if (snapshot.ConsecutiveMountFailures > 0)
        {
            // ADR-025 (bs-k9x): rclone refused the host's SSH key. The host IS reachable, so this stays
            // here rather than above at "unreachable", and the sentence is the instruction, not
            // "mount failed N times; last error: ..." wrapped around it. It is still a mount failure,
            // so a persistent host reads as Error (it will not resolve until the maintainer acts) and
            // an on-demand one does not escalate the icon -- both through ContributionOf unchanged.
            if (snapshot.LastMountFailureHostKey is { } hostKeyFailure)
            {
                return (StatusCategory.MountFailing, $"{drive} is not mounted -- {HostKeyFailure.Describe(hostKeyFailure)}");
            }

            // bs-7nc: the drive letter is taken by something else. The sentence is the instruction, so it
            // stands alone, as for a host key. Still a mount failure, with the same icon rules.
            if (snapshot.LastMountFailureDriveInUse && !string.IsNullOrEmpty(snapshot.LastMountFailureReason))
            {
                return (StatusCategory.MountFailing, $"{drive} is not mounted -- {snapshot.LastMountFailureReason}");
            }

            var count = snapshot.ConsecutiveMountFailures;
            var times = count == 1 ? "1 time" : $"{count} times";
            var lastError = string.IsNullOrEmpty(snapshot.LastMountFailureReason) ? "unknown error" : snapshot.LastMountFailureReason;
            return (StatusCategory.MountFailing, $"{drive} is not mounted -- mount failed {times}; last error: {lastError}");
        }

        // Rung 6: on-demand resting in Ready (docs/ARCHITECTURE.md §4 rule 6) -- not a fault, it is
        // exactly where an idle on-demand host is supposed to sit.
        if (snapshot.State == MountState.Ready && mode == MountMode.OnDemand)
        {
            return (StatusCategory.OnDemandIdle, $"{drive} is not mounted -- on-demand; mount it from the tray when you need it");
        }

        // Rung 7: everything else is transitional/administrative, expected to resolve on its own
        // within one probe/mount cycle -- not one of the six causes, and not a fault.
        var pendingText = snapshot.State switch
        {
            MountState.Probing => $"{drive}: checking whether {hostConfig.DisplayName} is reachable...",
            MountState.Ready => $"{drive}: ready to mount",
            MountState.Mounting => $"{drive}: mounting...",
            MountState.Draining => $"{drive}: unmounting...",
            MountState.Disabled => $"{drive}: waiting to start",
            _ => $"{drive}: {snapshot.State}",
        };
        return (StatusCategory.Pending, pendingText);
    }

    private static string ProbeFailureSentence(HostMountSnapshot snapshot)
    {
        var clauses = new List<string>(2);
        if (snapshot.ConsecutiveMountedFailures > 0)
        {
            var n = snapshot.ConsecutiveMountedFailures;
            clauses.Add($"the host did not answer its last {(n == 1 ? "check" : $"{n} checks")}");
        }

        if (snapshot.ConsecutiveDeepProbeFailures > 0)
        {
            var n = snapshot.ConsecutiveDeepProbeFailures;
            clauses.Add($"the drive's connection failed its last {(n == 1 ? "check" : $"{n} checks")}");
        }

        return string.Join("; ", clauses);
    }

    /// <summary>
    /// The row for a host that is no longer in the config but whose drive is still up or coming down (bs-8y7x):
    /// a deleted host's mount drains on the supervisor, and until it is gone the drive letter must stay on screen
    /// so the user sees it go rather than a letter in Explorer that nothing explains. Names the host by its key,
    /// since its display name left with its config.
    /// </summary>
    public static HostStatusRow DeriveRemovedRow(HostMountSnapshot snapshot)
    {
        var drive = snapshot.Drive ?? "its drive";
        var text = snapshot.State == MountState.Draining
            ? $"{snapshot.HostKey} was removed from the config -- unmounting {drive}..."
            : $"{snapshot.HostKey} was removed from the config -- {drive} is still mounted and will be unmounted";

        return new HostStatusRow
        {
            HostKey = snapshot.HostKey,
            DisplayName = snapshot.HostKey,
            State = snapshot.State,
            Mode = MountMode.None,
            Drive = snapshot.Drive,
            UserParked = false,
            LastTransitionUtc = snapshot.LastTransitionUtc,
            LastTransitionTrigger = snapshot.LastTransitionTrigger,
            Category = StatusCategory.Pending,
            StatusText = text,
            ConsecutiveMountedFailures = snapshot.ConsecutiveMountedFailures,
            ConsecutiveDeepProbeFailures = snapshot.ConsecutiveDeepProbeFailures,
            ConsecutiveIdleFailures = snapshot.ConsecutiveIdleFailures,
        };
    }

    private static string ProvisioningFailureSentence(string reason) =>
        $"the rclone remote for this host could not be set up: {(string.IsNullOrWhiteSpace(reason) ? "unknown error" : reason)}";

    /// <summary>
    /// Aggregate health across every row, for the tray icon (ADR-012 Decision 3, bs-ww9.6). Derived
    /// from the exact same rows the status window renders so the two surfaces can never disagree.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Process-wide unavailability is always <see cref="AggregateHealth.Error"/>.</b> Nothing a
    /// host-level condition can do outranks "nothing can mount right now, for any host".
    /// </para>
    /// <para>
    /// <b>A persistent host repeatedly failing to mount is <see cref="AggregateHealth.Error"/>,
    /// never merely <see cref="AggregateHealth.Degraded"/>.</b> bs-ww9.4 item 3's reasoning: "the
    /// user asked for that drive at every login and is not getting it", which will not resolve
    /// itself. An ON-DEMAND host failing the same way does NOT escalate the icon at all (stays
    /// whatever it would otherwise be) -- per the same item, a manual mount click that fails already
    /// gives the user immediate feedback from the click itself, so the icon does not also need to
    /// carry it.
    /// </para>
    /// <para>
    /// <b>A persistent host that is merely <see cref="StatusCategory.Unreachable"/>, or a
    /// <see cref="MountState.Mounted"/> host accumulating (but not yet over threshold) probe
    /// failures, is <see cref="AggregateHealth.Degraded"/>.</b> Both are ADR-005's ordinary
    /// "drives disappear and reappear" story -- worth a glance, but the supervisor's own retry/
    /// unmount-on-failure machinery is already handling it without the user needing to act.
    /// </para>
    /// <para>
    /// <b>A mounted host with files that failed to upload
    /// (<see cref="StatusCategory.UploadsFailing"/>, rclone <c>erroredFiles &gt; 0</c>) is
    /// <see cref="AggregateHealth.Degraded"/>.</b> Maintainer decision 2026-11-02 (bs-t12), reversing
    /// the original bs-obf reading that kept this on the row alone: the drive works, but data the user
    /// believes is saved is not reaching the host, and a row nobody has the window open to read is
    /// easy to miss. Degraded, not Error -- the mount is healthy and the supervisor holds the drive up
    /// so the files are not lost. The tray tooltip names the host; there is no toast.
    /// </para>
    /// <para>
    /// <b><see cref="StatusCategory.Parked"/> and <see cref="StatusCategory.OnDemandIdle"/> never
    /// contribute anything.</b> ADR-015 and rule 6 are explicit that neither is a fault; an icon
    /// that turned amber because the user parked a drive on purpose would be exactly the
    /// "why does this look broken" confusion ADR-015 set out to avoid.
    /// </para>
    /// </remarks>
    public static AggregateHealth DeriveAggregateHealth(IReadOnlyList<HostStatusRow> rows)
    {
        var worst = AggregateHealth.Healthy;

        foreach (var row in rows)
        {
            var contribution = ContributionOf(row);
            if (contribution == AggregateHealth.Error)
            {
                return AggregateHealth.Error;
            }

            if (contribution > worst)
            {
                worst = contribution;
            }
        }

        return worst;
    }

    /// <summary>
    /// What ONE row adds to <see cref="DeriveAggregateHealth"/> (bs-ww9.1.2): the whole of that
    /// method's per-row logic, extracted so a surface that wants to NAME the row responsible (the
    /// tray tooltip) asks the same question the roll-up asked and cannot pick a different culprit.
    /// <see cref="AggregateHealth.Healthy"/> means the row adds nothing. See
    /// <see cref="DeriveAggregateHealth"/>'s remarks for why each case sits at its level.
    /// </summary>
    public static AggregateHealth ContributionOf(HostStatusRow row)
    {
        ArgumentNullException.ThrowIfNull(row);

        if (row.Category == StatusCategory.MountingUnavailable)
        {
            return AggregateHealth.Error;
        }

        if (row.Category == StatusCategory.MountFailing && row.Mode == MountMode.Persistent)
        {
            return AggregateHealth.Error;
        }

        // bs-qwv: no rclone remote means a persistent host can never mount, and nothing retries
        // it -- the same "asked for that drive at every login and is not getting it" case as
        // MountFailing. A host that IS mounted (so its remote may be stale) is Degraded, and an
        // on-demand host does not escalate at all (the failing click gives its own feedback).
        if (row.Category == StatusCategory.ProvisioningFailed)
        {
            if (row.State == MountState.Mounted)
            {
                return AggregateHealth.Degraded;
            }

            if (row.Mode == MountMode.Persistent)
            {
                return AggregateHealth.Error;
            }
        }

        if (row.Category == StatusCategory.Unreachable && row.Mode == MountMode.Persistent)
        {
            return AggregateHealth.Degraded;
        }

        if (row.State == MountState.Mounted && (row.ConsecutiveMountedFailures > 0 || row.ConsecutiveDeepProbeFailures > 0))
        {
            return AggregateHealth.Degraded;
        }

        // bs-t12 (maintainer decision 2026-11-02): rclone reports erroredFiles > 0, so data the user
        // thinks is saved is not reaching the host. Amber, and TrayStatus names the host from this.
        if (row.Category == StatusCategory.UploadsFailing)
        {
            return AggregateHealth.Degraded;
        }

        return AggregateHealth.Healthy;
    }
}
