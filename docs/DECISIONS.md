# Architecture Decision Records

These record decisions already made, with the reasoning that produced them. The
reasoning matters more than the conclusion — it is what lets you tell whether a
new situation is covered.

**Do not silently deviate.** If a decision looks wrong, say so, explain what
changed, and propose an amendment.

## Index

Each ADR keeps its original text. Where an amendment, addendum or note differs from it, the later text
wins. "Amended" means amendments are in the ADR itself. "Proposed" marks an engineering choice that is already in
the code but that the maintainer has not yet confirmed.

| ADR | Decision in one line | Status |
|---|---|---|
| [001](#adr-001--net-10--wpf-rather-than-python) | The app is .NET 10, C# 14 and WPF, not Python. | Accepted; amended |
| [002](#adr-002--rclone--winfsp-rather-than-sshfs-win) | SFTP drives are mounted with rclone over WinFsp, not sshfs-win. | Accepted |
| [003](#adr-003--mount-via-the-rclone-rc-http-api-not-spawned-processes) | All mount work goes through one `rclone rcd` and its HTTP API. | Accepted |
| [004](#adr-004--supervisor-in-process-not-a-windows-service) | The supervisor runs inside the tray app, not as a Windows Service. | Accepted |
| [005](#adr-005--unmount-on-failure-never-retry-through-failure) | After N failed probes Bosun unmounts; it remounts only after a fresh good probe. | Accepted |
| [006](#adr-006--windows-terminal-fragment-extensions-not-settingsjson) | Terminal profiles are written as a fragment; `settings.json` is never touched. | Accepted; GUID rule changed by ADR-013 |
| [007](#adr-007--key-based-authentication-only-no-connection-multiplexing) | SSH keys only; no passwords, MFA or connection multiplexing. | Accepted |
| [008](#adr-008--three-independent-per-host-axes) | Mounting, the terminal session and probing are set separately per host. | Accepted; amended by ADR-011 and ADR-014 |
| [009](#adr-009--beads-is-the-work-queue-docs-are-the-spec-github-issues-is-an-inbox) | Beads is the work queue, the docs are the spec, GitHub Issues is an inbox. | Accepted |
| [010](#adr-010--public-repository-personal-tool) | A public repository for a personal tool: MIT, no roadmap, no support. | Accepted |
| [011](#adr-011--a-mounted-host-is-always-probed) | A mounted host is always probed, whatever its idle probe setting. | Accepted; amended by ADR-014 and ADR-016; `bs-98hb` amendment proposed |
| [012](#adr-012--the-startup-contract-ordered-start-and-a-channel-per-failure) | One owner starts everything in order, and each kind of startup failure has its own way to reach the user. | Accepted; amended; Amendment 3 proposed |
| [013](#adr-013--the-terminal-profile-contract-the-config-key-is-the-identity) | The config key is a host's identity and gives the profile its GUID; the command line uses the host's own connection details. | Accepted; Decision 1 reversed and Decision 3 withdrawn by Amendment 1; Amendment 3 proposed |
| [014](#adr-014--unreachable-hosts-poll-by-tier-and-make-the-mount-click-mean-something) | An unreachable host is polled only if persistent; clicking Mount probes at once. | Accepted |
| [015](#adr-015--a-user-requested-unmount-parks-the-host) | A drive the user unmounts stays unmounted until the user acts. | Accepted; amended |
| [016](#adr-016--a-mounted-host-is-also-deep-probed-on-its-own-cadence) | A mounted host also gets a deep probe through its own SSH connections. | Accepted; amended |
| [017](#adr-017--state-that-survived-a-transition-is-not-trusted) | After a sleep, resume or network change, Bosun checks what is really mounted. | Accepted; extended by ADR-023 and ADR-026 |
| [018](#adr-018--a-windowed-application-that-lives-in-the-tray-not-a-tray-applet) | Bosun has a real main window but lives in the tray. | Accepted; one clause superseded by ADR-019 |
| [019](#adr-019--the-window-edits-hosts-hoststoml-gets-a-single-writer) | The window edits hosts, and one writer owns `hosts.toml`. Also covers importing. | Accepted; amended; two amendments proposed |
| [020](#adr-020--bosun-detects-and-repairs-its-own-failures) | Bosun detects and repairs its own failures: watchdog, health banner, repair actions, diagnostics. | Accepted; amended; `bs-qdry` amendment proposed |
| [021](#adr-021--restore-claude-code-sessions-that-windows-terminal-lost) | Bosun restores Claude Code sessions that Windows Terminal lost. | Accepted; mostly not built |
| [022](#adr-022--an-on-demand-drive-the-user-mounted-comes-back-after-a-sleep) | An on-demand drive the user mounted comes back after a sleep. | Accepted; amended; two implementation readings still to confirm |
| [023](#adr-023--a-suspend-preempts-routine-checks) | A suspend cancels routine checks and unmounts every drive at once. | Accepted; amended |
| [024](#adr-024--start-and-resume-claude-code-sessions-remotely-from-a-claude-conversation) | Claude Code sessions can be started and resumed from a Claude conversation elsewhere. | Accepted; partly built; assumptions not recorded as verified; last addendum proposed |
| [025](#adr-025--mounts-verify-the-ssh-host-key-against-the-users-known_hosts) | Mounts check the server's SSH host key against the user's `known_hosts`. | Accepted; real-rclone check not recorded as run |
| [026](#adr-026--an-automatic-wake-counts-as-a-resume) | A wake with nobody at the machine counts as a resume. | Accepted; hardware check not recorded as run |

---

## ADR-001 — .NET 10 + WPF rather than Python

**Status:** Accepted

**Context.** The maintainer's default language is Python and his C# is rusty.
The initial framing of the tool — read config, shell out, draw a table — favoured
Python. That framing changed once the persistent-mount supervisor entered scope.

**Decision.** .NET 10 (LTS), C# 14, WPF.

**Reasoning.**

1. *System event integration is decisive.* The tool must react to
   `PowerModeChanged`, `NetworkAddressChanged`, and `SessionSwitch`. In .NET
   these are in-box, a handful of lines each. In Python, receiving
   `WM_POWERBROADCAST` requires a hidden Win32 window and a message pump via
   ctypes — fragile exactly where fragility is least affordable. The events a
   mount must survive are power transitions and network changes, and a mount that
   is up when one arrives is the case that wedges Explorer.
2. *Hosting model.* The supervisor is a long-running service with cancellation,
   structured logging, config binding, and DI. `BackgroundService` provides this
   as a base class; in Python it is hand-rolled.
3. *Packaging.* Single-file self-contained publish, no PyInstaller temp-unpack on
   every launch, no Defender heuristic friction on a binary launched at login.
4. *Optionality.* If an Explorer shell namespace extension is ever wanted, C#
   keeps it reachable. From Python it is effectively out of reach.

**Costs accepted.** No `psutil`. Enumerating `ssh.exe` and its socket state
requires CIM plus a `GetExtendedTcpTable` P/Invoke — three lines of Python
becomes one contained class in C#.

**Rejected alternatives.** Python (above). Rust — `windows-rs` is excellent but
there is no payoff: not compute-bound, weaker native UI story, and the maintainer
loses the ability to read the code, which is a stated requirement.

**Amendment (`bs-7mb`): the hardware this actually runs on.** Reason 1 above
originally read *"For a laptop tool used many hours a day, closing the lid at one
location and opening it at another is the central use case, not an edge case."*
That premise is false for the only deployment. Bosun runs on a Windows **desktop**;
the maintainer's laptop is a Mac and cannot run it at all. The dock/undock scenario
named as central does not occur.

The decision stands. Reasons 2–4 are untouched, and reason 1 survives on its own
terms — the events still matter, they are simply *different* events. A desktop
sleeps overnight, and a network still drops. Those two are the real failure modes,
and both are harder than docking, because in both the host is typically still
reachable afterwards: the shallow TCP probe passes while the SSH channel under the
mount is dead. That is `bs-2eg` / ADR-016, and ADR-017 extends it to the transition
itself.

What the false premise actually cost was emphasis, not the choice: it is why
`docs/OPERATIONS.md` T2 was written as an unrunnable "move to a different network"
test (`bs-aya` rewrites T1–T3), and why the README described someone else's machine.
Recorded because it was repeated across four documents and restated many times
before anyone checked it against the machine the code was being built on — the
class of error worth a note is an unverified premise that propagates, not the
premise itself.

**Amendment (2026-12-03, `bs-qga`): the release tests what it ships; no locked restore.**
The release workflow now builds and runs the full test suite before it publishes, refuses a commit
that is not an ancestor of `origin/main`, attaches a SHA-256 for `Bosun.exe`, and pins every
third-party action by commit SHA. These are workflow hardening and do not change the publish shape.

Locked restore (`packages.lock.json` with `--locked-mode`) was approved and then dropped. Bosun
publishes self-contained, so the SDK adds `Microsoft.NET.ILLink.Tasks` implicitly at its own runtime
version. The lock file therefore pinned the SDK: it recorded 10.0.10 from a local SDK 10.0.302,
while CI's `10.0.x` installs the newest SDK (10.0.404, runtime 10.0.15 at the time), so a locked
restore would fail now and again on every SDK patch. Pinning the SDK to fix that would also freeze
the runtime embedded in `Bosun.exe`, including its security fixes, until someone bumped it. Direct
package versions are already exact, so what was given up is modest: protection against transitive
drift and a content-hash check of each package.

---

## ADR-002 — rclone + WinFsp rather than sshfs-win

**Status:** Accepted

**Decision.** Mount SFTP via `rclone mount` over WinFsp.

**Reasoning.** sshfs-win is the obvious-looking choice and is the wrong one: no
releases since 2021, and its bundled SSH client is Cygwin-based. Cygwin's
OpenSSH is the same component that makes SSH multiplexing unreliable on Windows
(see ADR-007); the same fragility, in a different corner. rclone is actively
maintained, has a native Go SFTP client, and has real VFS caching.

**Consequences.** WinFsp is a hard prerequisite and must be detected at startup
with an actionable message. `--vfs-cache-mode writes` and `--network-mode` are
mandatory on every mount (Invariants I6, I7).

---

## ADR-003 — Mount via the rclone rc HTTP API, not spawned processes

**Status:** Accepted

**Decision.** Run one long-lived `rclone rcd` child process; perform all mount
operations via `mount/mount`, `mount/unmount`, `mount/listmounts`.

**Reasoning.** Spawning one `rclone mount` process per host means tracking N
child processes, parsing their stderr for failure, and handling orphans after a
crash. The rc API replaces all of that with HTTP calls and gives
`mount/listmounts` as a reconciliation primitive — the ability to ask what is
*actually* mounted rather than inferring it from process state. Persistent and
on-demand tiers then differ only in who triggers the call, sharing one code path.

---

## ADR-004 — Supervisor in-process, not a Windows Service

**Status:** Accepted

**Decision.** The supervisor runs as a `BackgroundService` inside the tray
application.

**Reasoning.** Drive letters are scoped to a logon session. A service running as
`SYSTEM` mounts successfully and the user's Explorer cannot see the result. This
is a hard Windows constraint, not a preference. It also simplifies the design —
one process, one lifetime, no IPC.

**Note (2026-12-23, documentation review; a fact, not a decision).** The supervisor is in-process as decided,
but it is not a `BackgroundService`: `StartupOrchestrator` starts its loop (ADR-012 Decision 1).

**Consequence.** Mounts exist only while the user is logged in and Bosun is
running. That is correct for this tool.

---

## ADR-005 — Unmount on failure, never retry through failure

**Status:** Accepted

**Decision.** After N consecutive probe failures, unmount immediately. Remount
only after a fresh successful probe.

**Reasoning.** This is the single most important behavioural decision in the
project. A mounted drive letter pointing at an unreachable host does not fail
locally — it blocks Explorer, `dir`, and file-open dialogs in unrelated
applications, producing unexplained multi-second freezes across the OS. rclone
will happily retry underneath and keep the mount nominally "alive" while every
filesystem call hangs. Proactively removing the drive is strictly better than
preserving it.

**Consequence.** Drives disappear and reappear. This is intended and must be
communicated in the UI, not hidden.

---

## ADR-006 — Windows Terminal fragment extensions, not settings.json

**Status:** Accepted. The profile GUID is now derived from the config key, not the profile name
(ADR-013 Decision 2).

**Decision.** Write profiles to a fragment file under
`%LOCALAPPDATA%\Microsoft\Windows Terminal\Fragments\Bosun\bosun.json`. Never
read or write the user's `settings.json`.

**Reasoning.** Terminal rewrites `settings.json` whenever the user changes
anything in its settings UI. Two writers means clobbering. Fragments are merged
at load time, are owned solely by us, and yield stable profile GUIDs derived from
source name plus profile name. Clean ownership split: Bosun owns host profiles,
Terminal owns themes and keybindings.

**Amendment (`bs-4jn`): the verified path and GUID algorithm.** This ADR
originally abbreviated the path as `...\Windows Terminal\Fragments\Bosun\` and
told the implementer to verify it rather than hardcode from memory. That
verification happened (against Microsoft Learn, `ms.date` 2025-11-10, fetched
2026-08-16); this records the result, because the abbreviation **omits a path
segment** and is wrong as a literal.

*Path.* Two locations are read, regardless of whether Terminal itself is a Store
or unpackaged install:

| Scope | Path |
|---|---|
| All users | `%ProgramData%\Microsoft\Windows Terminal\Fragments\<app>\<file>.json` |
| Per user | `%LOCALAPPDATA%\Microsoft\Windows Terminal\Fragments\<app>\<file>.json` |

Bosun is an unpackaged per-user win-x64 executable, so it writes the **per-user**
path. Note the `Microsoft\` segment. The Store-vs-unpackaged distinction this
ADR's original note warned about is a red herring: it applies only to
Store-*packaged* apps registering via an app-extension manifest
(`PublicFolder\Fragments`), a different mechanism Bosun does not use.

*Profile GUID.* UUIDv5, derived in two levels, with name strings encoded
**UTF-16LE** before hashing:

```
appNamespace = UUIDv5(TERMINAL_FRAGMENT_NS, <app-name>)
profileGuid  = UUIDv5(appNamespace, <profile-name>)
TERMINAL_FRAGMENT_NS = {f65ddb7e-706b-4499-8a50-40313caf510a}
```

Microsoft documents a test vector: app `Git`, profile `Git Bash` →
`{2ece5bfe-50ed-5f3a-ab87-5cd4baafed2b}`. Reproducing it is the unit test that
proves the derivation, and it is pinned as one.

*Failure surface.* Since microsoft/terminal#10601 (shipped 1.10.1933.0) Terminal
wraps per-fragment parsing in try/catch, so a malformed fragment is skipped and
others still load — but there is **no UI surface, toast, or default log entry**
indicating that a fragment failed. Profiles appearing in Terminal's dropdown is
the only available confirmation. Hence: validate our own JSON before writing it,
and `docs/OPERATIONS.md`'s "Terminal profiles missing" triage row says so.

*Related.* Invariant I5 in `CLAUDE.md` carried the same abbreviated path and is
corrected alongside this. The shipped code was already right
(`FragmentWriterOptions`), so this amendment closes a doc/code divergence rather
than a defect.

---

## ADR-007 — Key-based authentication only; no connection multiplexing

**Status:** Accepted

**Context.** The original goal was to replicate Bitvise: a persistent connection,
unlimited terminals without reauthentication, and SFTP over the same connection.
The OpenSSH equivalent is `ControlMaster` + `ControlPersist`.

**Decision.** v1 assumes key-based auth with `ssh-agent`, and does not implement
multiplexing.

**Reasoning.** Microsoft's Win32-OpenSSH explicitly scopes out client-side
`ControlMaster`; it is listed among features that will not work on Windows, and
the tracking issue has been open since 2019. Cygwin/MSYS2 clients nominally
support it but fail in practice with `mm_send_fd` /
`mux_client_request_session` errors — projects have removed the options from
Windows configurations for this reason. The only reliable path would be running
the SSH client inside WSL.

With key auth, that whole apparatus buys almost nothing: `ssh-agent` signs
silently, so the user never sees a prompt. The cost of not multiplexing is a few
hundred milliseconds of handshake per new tab and N entries in the server auth
log instead of one. Not worth a WSL dependency.

**Revisit if.** A host requires password or MFA authentication. Then multiplexing
becomes genuinely valuable and the WSL-hosted-client design should be
reconsidered.

---

## ADR-008 — Three independent per-host axes

**Status:** Accepted — amended by ADR-011 (the "not polled" consequence applies
only while a host is idle, never while it is mounted)

**Decision.** Mount lifecycle, terminal session autostart, and probe cadence are
configured separately per host, not collapsed into a single "persistent /
on-demand" switch.

**Reasoning.** The combinations are real: a jump host wants a login session and
no mount; an archive server wants a mount and no shell; a production box wants a
mount, a red-tinted manual session, and aggressive probing. Collapsing these
forces bad defaults.

**Consequence.** On-demand hosts are **not polled while idle**. Probing hosts the
user is not using costs little bandwidth but makes the UI slow and the auth logs
noisy. On-demand rows render as unknown until acted on. Once such a host is
mounted it *is* polled — see ADR-011.

---

## ADR-009 — Beads is the work queue; docs are the spec; GitHub Issues is an inbox

**Status:** Accepted

**Decision.**

- **Specification** lives in versioned files (`CLAUDE.md`, `docs/`). Not in
  issues.
- **Work queue** lives in Beads (`bs-` prefix), including work the agent
  discovers mid-build.
- **GitHub Issues** is a thin intake channel — file from a phone when something
  breaks in daily use, triage into Beads at session start. It is not a tracker.

**Reasoning.** Beads and GitHub Issues compete for the same job; running both as
trackers guarantees drift. Meanwhile a spec filed as issues is the worst of all
options: not greppable, not diffable, not reviewable, and it rots silently while
the code moves. Files for the durable spec, Beads for the live queue, Issues for
intake from outside the dev machine.

---

## ADR-010 — Public repository, personal tool

**Status:** Accepted

**Decision.** MIT, public from the first commit, no roadmap and no support
commitment.

**Reasoning.** The mount-manager space is crowded (Mountain Duck, ExpanDrive,
SSHFS-Win Manager). The unoccupied ground is the *combination* of Terminal
profile generation, session monitoring, and supervised mount lifecycle under one
supervisor that reacts to sleep and network changes. That audience is thousands,
not hundreds of thousands — but those users are the argument: they run corporate
VPNs, domain-joined machines, docking stations, and bastion hosts, and they will
find the failure modes that a single maintainer cannot generate alone. Public
from day one also forces clean config/secret separation as a habit rather than a
cleanup task.

**The trap this must avoid.** Premature generalisation. No plugin architecture,
no settings UI for unused options, no support for key formats nobody here has.
Every such addition makes the tool worse for its actual user. Bug reports
welcome; feature requests that do not serve the maintainer's workflow are
declined without apology.

**Required disclosure.** The README must state near the top that Bosun manages
filesystem mounts and that a failure can hang File Explorer. A stranger's bad
day is louder than a stranger's good one; setting this expectation makes the
occasional angry issue fair rather than surprising.

---

## ADR-011 — A mounted host is always probed

**Status:** Accepted. Amends ADR-008. Amended below (`bs-98hb`, proposed).

**Context.** ADR-008 established that on-demand hosts are not polled, and
`docs/CONFIG-SCHEMA.md` gives `probe.interval_seconds = 0` as their sensible
default — `config/hosts.example.toml`'s `example-remote` is configured exactly
that way. Separately, `docs/ARCHITECTURE.md` §4 rule 3 made unmount-on-failure
depend entirely on that same recurring probe: `failures_before_unmount`
consecutive failures move a host from `Mounted` to `Draining`.

Composed, those two rules produced a hole. An on-demand host with
`interval_seconds = 0` that the user mounts from the tray is never probed while
mounted. It therefore never accumulates a failure, never reaches `Draining`, and
if the server dies the drive letter stays up pointing at nothing — the wedged
Explorer that Invariant I2 and ADR-005 exist to prevent. The configuration the
example file ships as a *recommended* default was the one that disabled the
project's central safety property.

**Decision.**

1. `probe.interval_seconds` governs polling **while a host is idle** (`Ready`,
   `Unreachable`) only. `0` means "do not poll while idle".
2. A host in `Mounted` is **always** probed. The effective interval is
   `min(interval_seconds, mounted_probe_interval_seconds)` when
   `interval_seconds > 0`, and `mounted_probe_interval_seconds` when it is `0`.
3. `global.mounted_probe_interval_seconds` is a new setting, default `60`. Absent
   means `60`, not a validation error — no other `[global]` field is mandatory,
   and rejecting a whole config for a newly-introduced key would break every
   existing `hosts.toml` on upgrade. Zero or negative *is* a validation error,
   because it would disable the cadence this ADR exists to guarantee.

**Reasoning.** ADR-008's justification for not polling is that probing hosts *the
user is not using* makes the UI slow and the auth logs noisy. A mounted host is
by definition one the user is using, so the justification does not reach it —
this is a clarification of ADR-008's scope rather than a reversal of it. The
upper clamp in rule 2 exists for the same reason as the rule itself: a host
configured with a long idle cadence must not inherit an unbounded unmount
latency the moment it is mounted. With the defaults, worst-case time from host
death to drive removal is `60 × 3 = 3 minutes`, which is what
`docs/OPERATIONS.md` T3 already asserts.

**Consequence.** On-demand hosts generate no traffic until the user mounts one,
then probe at the mounted cadence until it is unmounted. The idle/mounted split
must be visible in the supervisor's probe scheduling, not buried in a config
default, and it is a named test case: a regression that stops probing mounted
hosts is an I2 violation, not a performance change.

**Amendment (2026-12-22, `bs-98hb`, proposed): the cadence has an upper bound.** The rule above
clamps the *host's* interval to `mounted_probe_interval_seconds`, but nothing bounded that value, so
`mounted_probe_interval_seconds = 86400` restored the unbounded unmount latency this ADR exists to
remove (and `bs-1jg` had capped only `failures_before_unmount`). Proposed: validation refuses a
`mounted_probe_interval_seconds` above **300** (`mounted-probe-interval-too-large`) and, for ADR-016's
deep cadence, a `mounted_deep_probe_interval_seconds` above **900**
(`mounted-deep-probe-interval-too-large`). Both are well above the defaults (60 and 300) and still
leave a worst case that is measured in tens of minutes, not days; a value past about 49 days of seconds
would also be refused by a .NET timer. An existing config beyond these values stops loading until it is
lowered, as happened for `bs-1jg`'s three maxima. The ranges are documented in
`docs/CONFIG-SCHEMA.md`; the numbers are an engineering proposal, not a maintainer decision, and are
two constants in `ConfigValidator`.

---

## ADR-012 — The startup contract: ordered start, and a channel per failure

**Status:** Accepted (2026-08-16). Resolves `bs-bw4`, `bs-127`, `bs-o09`. Makes
`bs-16b` a blocker rather than a nice-to-have. Amended below; Amendment 3 is proposed.

**Context.** Five epics landed with no agreed answer to a question none of them
owned: *what happens, in what order, when Bosun starts?* Each deferred it
correctly rather than guessing, and the deferrals have accumulated into a gap
that currently stops the tool working at all.

- `IRcloneRemoteProvisioner` exists, is tested, and **is called by nothing**. No
  `bosun-<hostKey>` remote is ever written to `rclone.conf`, so every deep probe
  and every mount fails on a real machine.
- `RcloneProcessService` is deliberately **not** an `IHostedService`, because
  registering it would force `IHostConfigStore` to resolve during
  `host.StartAsync()` and break a test that builds a host whose `ConfigPath`
  points nowhere.
- `BosunHostOptions.ConfigPath` defaults to `<app dir>/config/hosts.toml`, which
  was an assumption. `docs/OPERATIONS.md` documents where logs go and is silent
  on configuration.
- `HostConfigStore.Load` throws on an invalid initial config, by design. Nobody
  decided what the application does with that exception.
- `FileSystemConfigWatcher`'s constructor throws if its directory does not exist,
  so a genuine first run dies before any friendlier message is possible.

The through-line: **five components each degrade sensibly on their own, and
nothing composes them.**

### Decision 1 — one owner, one ordered sequence

A single hosted service owns startup and runs an explicit sequence:

```
load config -> detect WinFsp -> start rclone rcd + health check
  -> provision remotes -> adopt-or-clear existing mounts -> run the supervisor
```

The order is not arbitrary. Remotes must exist before any deep probe can pass, and
I1 forbids mounting without one. Adopt-or-clear must precede the supervisor loop:
`docs/ARCHITECTURE.md` §6 requires surviving mounts to be reconciled "before doing
anything else", because a mount left over from a crashed run is the drive letter
most likely to be pointing somewhere wrong.

*Note (2026-12-23, documentation review; a fact, not a decision):* the sequence built is: load config,
write the Terminal fragment, open the `session.autostart` tabs, detect WinFsp, start rclone rcd, request
provisioning, then start the supervisor, whose own start adopts or clears existing mounts first. Provisioning is
no longer awaited (the `bs-dh6n` amendments): a host whose remote is not confirmed is refused instead.

One owner rather than several independent `IHostedService` registrations, because
ordering *is* the problem — registration order encodes the sequence somewhere
invisible and fragile.

### Decision 2 — the mechanism matches the failure

An earlier draft of this ADR said "degrade rather than fail fast" and treated
readiness as a value the tray exposes. That was wrong in a way worth recording,
because the reasoning that produced it was wrong:

> **Fail-fast is not the same as fail-silent.** A process can show a dialog and
> *then* exit. The invisibility this ADR set out to avoid is a property of exiting
> quietly, not of failing fast.

And "expose readiness in the tray" is *discoverable*, not *communicated*. It fails
the standard ADR-005 already sets for a less serious condition — drives
disappearing "must be communicated in the UI, not hidden" — and E9 already owes a
balloon on unexpected unmount for exactly that reason.

So there is no single policy. Four conditions, four channels:

| Condition | Presentation |
|---|---|
| **Cannot construct the host at all** — no log directory, container fails | `MessageBox` naming the reason, then exit |
| **Missing dependency** — no WinFsp, no rclone | Persistent error-state tray icon, plus one toast; terminal features keep working and the status window says so |
| **Config invalid** | Toast immediately, error-state icon, line and column in the status window; the last valid config stays in service |
| **No config at all** | First-run **window**, shown actively. Not an error |

**The catastrophic case is the one place to fail fast, and it must be loud.**
There is no tray icon yet to hang state on, and per `bs-16b` nothing reaches a log
either, so a blocking dialog is the only surface that exists. Blocking is correct
precisely because there is nothing else.

**A blocking dialog is the wrong hammer everywhere else.** Bosun launches from
`shell:startup`. At login the user is walking away, windows are fighting for
focus, and a modal that appears *every* login because WinFsp is not installed
trains people to dismiss it reflexively — which destroys the signal for the case
that actually matters.

**No config at all is not a failure.** It is first run, the expected path for a
fresh install, and it deserves a setup window rather than a warning. Conflating it
with degradation was an error in the earlier draft.

### Decision 3 — the tray icon encodes aggregate health

A degraded Bosun must not look identical to a healthy one **at a glance**. Not a
tooltip; nobody hovers. This is a hard requirement on E9, not a footnote — every
other channel is a one-shot the user can miss, so the icon is the only always-on
surface.

Notifications must also be **causal**: "P: is not mounted — WinFsp is not
installed" rather than "some features unavailable". A user who configured a
persistent mount and finds no drive letter will otherwise blame Windows, the VPN,
or the network, and burn twenty minutes before suspecting the tray app sitting
there looking healthy. Degradation that does not explain itself does not merely
fail to inform — it actively misdirects.

### Decision 4 — configuration lives at `%LOCALAPPDATA%\Bosun\hosts.toml`

First run creates the directory and writes a template derived from
`hosts.example.toml`. The repo-relative path survives only as a development
override through the already-injected `BosunHostOptions`.

Symmetry with the log path is worth real money in triage: `docs/OPERATIONS.md`
gets to say "your configuration and your logs are both under
`%LOCALAPPDATA%\Bosun`", which is one sentence a stranger can follow. The
`<app dir>` default is additionally wrong under E10's single-file publish, where
`<app dir>` can resolve to an extraction directory rather than where the
executable lives, and hostile to an install under `Program Files`.

### On the lazy-config objection

`bs-127` recorded a real reason not to register `RcloneProcessService` as a hosted
service: it would force config resolution during `StartAsync` and break a passing
test. That is a **test concern that leaked into production design**. The real
application should load its configuration at startup. Tests should build a host
*without* the startup orchestrator, which `BosunHostFactory` is already composable
enough to allow. Fix the test, not the architecture.

This is the weakest part of the proposal — it trades a currently-green test for an
argument about intent, and is the most likely thing here to be worth arguing with.

**Consequences.**

- `bs-16b` is promoted to a blocker. The catastrophic path depends on a dialog
  appearing when the logger does not yet exist, and every fail-soft path depends
  on *something* reaching the user.
- E9 inherits two obligations that must be in its brief before it is written: the
  icon encodes aggregate health, and the status window explains a degraded Bosun
  causally.
- A first-run experience becomes real work — create the directory, write the
  template, and let `FileSystemConfigWatcher` tolerate a directory that did not
  exist a moment ago.
- Startup needs a test per failure mode: no config, invalid config, no WinFsp, no
  rclone binary, rcd fails to start, provisioning fails for one host but not
  others.

**Rejected alternatives.**

*Uniform fail-fast.* Correct for the catastrophic case, wrong at login for
recurring conditions, where a modal every session is hostile and self-defeating.

*Uniform fail-soft with passive readiness.* The earlier draft of this ADR.
Rejected on the maintainer's objection: it leaves the user to notice that nothing
is working, which recreates the silent failure in a new costume — an application
that looks healthy and does nothing is worse than one that visibly did not start.

*Provision remotes lazily on first mount.* Needs no startup ordering at all, which
is genuinely tempting. Rejected because it puts a config-file write on the mount
path — latency-sensitive, and already the most dangerous code in the project — and
because a provisioning failure would then surface as a mysterious mount failure
rather than a startup condition the user can see and fix.


### Amendment (2026-12-21, bs-k4yc): nothing is subscribed after the supervisor's start; it is subscribed before

**Defect.** Decision 1's sequence ends "-> run the supervisor", and the code ended with "then subscribe": rclone's
`StatusChanged`, `IHostConfigStore.ConfigChanged` and the system events were attached only after
`IMountSupervisor.StartAsync` returned. That call probes each enabled host in turn (`probe_timeout_seconds` per
unreachable host, 5 s by default) while holding the supervisor's one command channel, so whatever happened meanwhile
was lost: an rcd that recovered (the gate stayed shut, no remote was provisioned, the banner kept the old fault), a
`hosts.toml` edit (never applied), a suspend (nothing unmounted, Invariant I8).

**Decision.** The ordered sequence is unchanged; the subscriptions move inside it.

1. **Rclone status** is subscribed before rcd is started. Until the sequence has provisioned and queued the supervisor's
   start, an event only counts itself; the sequence then hands over, in the same locked step that queues the start, to
   one reconcile loop. The loop acts on rclone's *current* status, one pass at a time, and runs again if an event
   arrived during a pass, so the final state is always the latest status whatever order the handlers ran in. A pass
   opens the mounting gate only if nothing newer has happened since it began. Provisioning, readiness and the banner
   take effect immediately; the gate and the supervisor reconcile are supervisor commands and take effect when the start
   gives the channel back, in the order they were queued.
2. **Config reloads** are subscribed before the start is queued. A reload ahead of the start in the supervisor's queue is
   ignored there (`!started`) and the start reads the newest config itself; a reload after it is applied behind it.
3. **System events**: the adapter is built before the start is queued, but the source is started after it, so an OS event
   can only be queued behind the start, never ahead of it (a suspend ahead of the start would run against an empty host
   set). The suspend then closes the I8 gate on the caller's thread (`SuspendAsync`, ADR-023), `EnableHostAsync` skips
   every host it has not yet begun, and the suspend drains what is up as soon as the start releases the channel.
4. A start that is **cancelled** detaches everything the sequence attached. *(Amended 2026-12-22, `bs-xpx3`: it now tears
   down everything the sequence started, as a shutdown does: see Amendment 3 item 3.)* A **shutdown** tears down what was attached
   and, under a lock shared with the attach steps, nothing is attached after it. A start that fails for any other reason
   leaves the subscriptions in place: the supervisor may be running, and removing its suspend handling would breach I8.

**What cannot be closed (and why).** Both gaps are the cost of the supervisor's single command channel, which this
amendment does not change.

*Gap 1: the mounting gate.* A gate change is a supervisor command, so it takes effect after the start. If rclone goes
unhealthy mid-start, a host whose probe passes can still try to mount under the gate the start began with. Length: the
start's duration, i.e. up to one probe timeout per unreachable host. Consequence: against a dead rcd the pre-mount deep
probe fails first (I1), so the attempt ends as an ordinary failed mount. Closing it would need the gate to be closed on
the caller's thread as `pendingSuspends` is. Not done here, to keep this fix out of the supervisor.

*Gap 2: a suspend while the start is inside a call that is not preempted (`bs-v3ka`; the probes were made preemptible by Amendment 3
item 2 below, so what follows holds now for the calls that are not probes).* A pending suspend cuts the start
short (`EnableHostAsync` leaves the remaining hosts Disabled; `TryBeginMountAsync` refuses a mount, or abandons one whose
deep probe has passed), but it cannot cancel a call that has begun: the adoption calls (`mount/listmounts`, 10 s; a
`mount/unmount` per orphan, 30 s), the shallow probe and the pre-mount deep probe (`probe_timeout_seconds`, default 5, at
most 30), and a `mount/mount` already sent (60 s). The suspend action runs only when the start returns. What is up by
then is a host an earlier iteration of the same start mounted (a reachable persistent host ahead of an unreachable one;
the realistic case) or a mount adopted at the start (nearly unreachable: rcd is always a fresh child, and a stale own rcd
is killed before launch, so `mount/listmounts` is empty).

So a mount can outlast the suspend budget. Windows allows about two seconds (the adapter waits
`global.suspend_unmount_timeout_seconds`, default 3, at most 10), so the exposure is a suspend arriving while the in-flight
call has more than about two seconds left; with defaults, the first three seconds of an unreachable host's five-second
probe. It needs all of: a host already mounted by this start, a later host with a slow call, and a suspend in that interval.

If the machine then sleeps, the mount stands through the sleep (the I8 exposure). Recovery after the wake is safe: the
queue is first-in first-out, so the suspend action runs before the resume; it carries the time the suspend arrived
(`SuspendAsync`), so `DrainAllForSuspendAsync` goes straight to a forced unmount; the host ends Disabled; and
`ResumeAsync` re-derives (`ReDeriveAfterTransitionAsync`) and re-enables it, which mounts only after a fresh probe (I1).
What is not given back is the time the mount stood through the sleep. Shortening it needs a `Probing -> Disabled` edge that
the state machine (ARCHITECTURE section 4) does not have.

*Also not changed, and out of scope here (since closed, see Amendment 3 below):* `MountSupervisor.StartAsync` adopts mounts even if a suspend action has already
run ahead of it (`bs-j2tc`; unreachable through the orchestrator, which now queues the start before any event can arrive); and
two config changes can still be applied out of order, which the next amendment (`bs-dh6n`) addresses.


### Amendment (2026-12-21, bs-dh6n): a host is mounted only through a remote known to match it, and every config change ends on the latest

**Defect.** The rclone remote is named `bosun-<key>`; its hostname, port, user and identity file are written by
`EnsureRemoteAsync`. Three things could leave a host mounting through a remote that did not match its definition:

1. A provisioning failure reached the display (`ProvisioningFailuresByHost`) and nothing else. The supervisor probes the
   hostname it holds, so after a hostname change from A to B whose `config/create` failed it probed B, deep-probed through
   `bosun-<key>` (still A) and mounted A's files, with every state reading healthy. The startup log said "cannot mount until
   this is fixed", which nothing made true.
2. Each config change started its own unserialised task that provisioned and then handed its own config to the supervisor, and
   `FragmentRewriteCoordinator` did the same with the fragment. An older change that finished last won. A failed fragment write
   was logged once and not tried again.
3. Provisioning on an rclone recovery used the config it read at its start, in parallel with a change; an edit saved while
   startup was provisioning, before the config subscription, reached the supervisor but never the remotes; an edit's call that
   failed because rcd had restarted left a stale "could not be set up" against a correct, mounted host.

**Decision.**

1. **One provisioning path.** `RemoteProvisioningCoordinator` is the only caller of `IRcloneRemoteProvisioner`. Startup, an
   rclone recovery, a config change, a resume and its own retry timer all ask it. One pass runs at a time and reads the
   store's current config when it begins. A request for *everything* cancels a pass in flight and the next pass starts from
   the newest config; a request for *what is missing* (resume, retry) runs only for hosts not known to match. Abandoning an
   HTTP call does not stop rcd applying it, so a later pass stops waiting for the call but not the call, and a host is
   confirmed only when its own call returned and no call sent before it is still out. When such a call returns it asks for
   another pass, which reads the remote back (`EnsureRemoteAsync` writes only on a difference) and rewrites it if the late
   write changed it; only that pass confirms. A call whose outcome is unknown (an `RcloneRcTimeoutException`, a broken
   connection, a cancellation) can still be applied after it returned, so that host is neither called nor confirmed for 30
   seconds (three times the client's 10 s `config/create` timeout), and the retry is armed for the end of that window. Hosts
   are called concurrently, in config order, so a slow host holds up neither the calls nor the confirmation of the others.
   Concurrent `config/create` calls for DIFFERENT remotes cannot lose each other's writes, from rclone's source
   (`fs/config/config.go`, `fs/config/configfile/configfile.go`, read on master, not on the installed version): a create
   deletes the section and sets keys through `Storage.SetValue`/`DeleteSection`, each of which takes the storage mutex, then calls
   `SaveConfig`; `Storage.Save` takes the same mutex, serialises the whole in-memory data and writes a temporary file in
   the config directory that is renamed into place. A create is not atomic as a whole (another create's `Save` can write
   its section half-built), but each create ends with its own `Save` after its own last change, and the later of two final
   saves follows both, so the file ends holding both. Calls for the SAME remote are the late-write case above, which the
   read-back handles. Not proved: that the installed rclone matches master here.
   What cannot be proved: a request rcd holds for longer than the window, or never answers. The host then stays refused
   (nothing is confirmed while its own call is out), and is released by the retry after the window or by an rcd restart, which
   ends every request the old process held.
2. **A ledger the supervisor reads.** What the coordinator learns goes into a `RemoteLedger`: per host, the definition (the
   four fields `IsMountAffectingChange` compares) the remote was last confirmed to hold, or the reason it could not be set up.
   `MountSupervisor` refuses a host unless the ledger confirms the definition *the supervisor holds for that host*. The check is
   in `TryBeginMountAsync`, the one route into `Mounting`, so it covers the persistent auto-mount, retry, resume, network
   change, tier change, the remount record and an on-demand click (which fails loudly, as the other refusals do). It is made
   before the deep probe, and again after it, immediately before `mount/mount` (a deep probe takes up to the probe timeout, and
   a rewrite may begin meanwhile). A mount abandoned there takes the existing `Mounting -> Draining` edge with a new
   `DrainCause.RemoteNotReady`, counts no failure and spends no backoff. A refusal before `Mounting` leaves the host in `Ready`:
   a guard, not a transition. No state was added. The reason reaches the host's row through the existing
   `ProvisioningFailuresByHost` and rung 3b of `StatusDerivation`.
3. **Why the ledger is shared state and not a supervisor command.** A command runs when the supervisor's channel reaches it,
   which can be after a start that is still probing hosts. A verdict that arrives only then can be stale at the moment a mount
   is decided. The ledger is read fresh at every gate.
4. **Fail closed.** A host with no entry is refused. Before any call that may rewrite a host's remote the host is marked
   unknown, so a call that is abandoned or lost leaves the host refused. A pass that was cancelled, or that began under an
   rcd that has since been declared gone, records nothing. When rcd is not healthy the ledger is cleared at once: rcd runs
   with `--config <rclone.conf>`, so a restarted rcd reads the remotes Bosun last wrote from disk, which may be an address Bosun
   has since replaced, and nothing recorded about the old process says otherwise. The answer never depends on rclone's reported
   status, which can lag a process that already answers. There is no exception: the check before the deep probe and the check
   right before `mount/mount` both refuse a host whose remote is not confirmed, whatever rclone reports. (A version that skipped
   the first while rcd was reported down was tried and withdrawn: the second then refused, the abandoned attempt re-enabled the
   persistent host, and it began again with nothing to wait for, inside one supervisor command, so a flood of deep probes.
   The check before the probe is what makes an abandoned attempt rest: it reads the same ledger and refuses.)
5. **Retry.** A pass that leaves a host unconfirmed arms a timer on the injected clock, paced by `global.backoff_seconds`.
   Any other request restarts the ladder and runs at once. A success opens the host's gate and the supervisor mounts it
   without user action: the ledger's `Changed` event queues one sweep on the channel, and every config change ends with the same
   sweep (the ledger can be confirmed for a definition before the supervisor has heard of it).
6. **Config changes are applied to the supervisor as "apply the latest".** `ApplyLatestConfigAsync` reads the store's current
   config when the channel runs it, so the order of events cannot put an older config after a newer one. The orchestrator no
   longer provisions before it hands a change over: the gate, not the ordering, is what stops a renamed host remounting
   through its old remote (this replaces the ordering rule of `bs-0tn`).
7. **The Terminal fragment** is written by one loop that reads the store's current config at each write and writes again if
   another request arrived meanwhile. A failed write is retried on the same ladder, `Fault` and `FaultChanged` report it, and
   a later success clears it.
8. **Already-mounted hosts.** A mounted host whose definition has not changed is not drained because re-provisioning failed.
   A host whose connection details changed is drained first, as before, and is mounted again only once the new definition
   is confirmed.
9. **Suspend (I8, ADR-023).** Nothing here waits on the supervisor's channel or delays the suspend's gate close or drain.
   Provisioning runs outside the channel; a resume asks for *what is missing* and returns.

**Residual risks, stated.**

*The window between the last gate check and rcd reading the remote.* The supervisor checks the ledger immediately before
sending `mount/mount`, but rcd reads the remote when it handles the call. If a write that changes the definition lands in
between, rcd mounts under the new definition while the supervisor's `host.Config` is still the old one until it applies the
change. That mount is drained when the change is applied (connection details changed), so the exposure is the time between
the two, not an unbounded one. Closing it fully would need the supervisor to hold the remote still across the call.

*An abandoned HTTP call can still be applied by rcd.* See decision 1.

*Gap 1 narrows but remains.* The mounting-availability gate is a supervisor command and can still be queued behind a long start.
The start can therefore reach a host while rcd is down, and the ledger (cleared when rcd was reported unhealthy) refuses it
before any deep probe, so such a host is not probed at all and rests in Ready until the ledger confirms it.

*A request rcd holds longer than the window, or never answers.* See decision 1. Bosun cannot tell it from one that was never
received; it chooses the refusing side.

*A mounted host may keep running with a stale remote after an rcd restart until the supervisor reconciles.* Unchanged; the
orchestrator's rclone reconcile (ADR-020) handles it.

**Alternatives considered.** *Provision first, then hand the config over (the `bs-0tn` order), now serialised:* it keeps a
slow provisioning call ahead of every change and cannot protect a recovery, a retry or a startup edit, which do not pass
through that ordering. *A new `RemoteNotReady` state:* a reason on `Ready` and an existing edge carry it, and a state would
need every transition-table consumer updated. *Supervisor commands for the verdicts:* see decision 3.

**Tests.** Independent: `Hosting/Independent/StartupWindow/ConfigChange*SpecTests` (overlapping provisioning, an edit before
the supervisor starts). Own: `RemoteLedgerTests`, `RemoteGateTests`, `RemoteProvisioningCoordinatorTests`,
`FragmentRewriteSerializationTests` and three cases in `StartupOrchestratorTests`.

### Amendment 2 (2026-12-21, bs-dh6n): calls are tracked one by one, a slow host holds up nothing, and the defects independent testing found

Independent tests of the amendment above found eight defects. Where this amendment differs from decisions 1 and 5 above,
this one governs.

1. **A call may confirm a host only if no other call for that host that writes something different was open at any moment
   between this call's start and its return.** The overlap is recorded when calls start (each open call, and the new one, is
   marked), not inferred when the call returns; an older write that lands and returns between the newer call's start and its
   return is therefore seen. A call that was overlapped confirms nothing. When the last call open for the host returns,
   and any of them went unconfirmed, the remote is read back by a call that ran alone (`EnsureRemoteAsync` writes only on a
   difference) and only that call confirms. Two calls that write the same four fields do not overlap in this sense: the order
   they land in cannot change the remote, so the read-back would only repeat what is known. (The first version marked every
   overlap and made a restart during the first provisioning cost a third call per host.) A call that ran alone but was
   superseded, or was sent to an rcd that has since been replaced, asks for no read-back of its own: the request that took over does.
2. **Calls are counted whatever rcd they were sent to** (`bs-dh6n` D2). A call still connecting when rcd was replaced can be
   served by the new process, so the overlap rule, the read-back and the 30 s window include calls from an earlier rcd. Calls that
   are not about the remote itself are the exception, and only one kind: a connection that broke when the call was sent to a
   healthy rcd that has since stopped being healthy or been replaced ended with the process it was connected to and opens no
   window. A call sent while rcd was not healthy may have reached the one that is starting, so it opens one if its
   connection breaks; a connection that was never made (refused) opens none, because nothing was sent. A timeout or a
   cancellation opens a window whatever the generation or the health. *Why a host cannot be refused for ever*, from reading
   `RcloneClient.PostAsync`: every call has an explicit timeout (`ConfigTimeout` 10 s for `config/get` and
   `config/create`, driven by a `TimeProvider` timer) and shutdown cancellation; `EnsureRemoteAsync` is a get then a create, so a
   call settles within about 20 s and the 30 s window follows it. No untimed path was found. (rcd itself may still hold a
   request for longer, see the residual risks above.)
3. **A pass sends its calls and returns; it does not wait for them.** Each call settles itself: it records its own result,
   asks for the read-back, and re-arms the retry, all under the coordinator's lock. A host's retry is armed when that host's own
   call settles, not when the whole pass has, so one slow host delays no other host's retry. The retry ladder advances only
   when a new timer is armed for a failure; hosts with a call out are not counted when it is armed.
4. **A host removed from config and put back while its drive is still coming down is supervised again** (this also existed
   before bs-dh6n; it is in scope because removal-and-undo is exactly what a config edit does). Removing a host that is
   already draining upgrades the drain's cause to `ConfigRemoved`, which makes the end of the drain evict it, and nothing later
   names the host again. When a config change that has the host arrives while such a drain runs, the drain becomes an
   ordinary one (`DrainCause.ConfigChanged`), the host is enabled as a host that was added is, and the change is applied as
   for any host (the newest definition when the drain ends). A host the newest config does not have is evicted as before.
   The decision is made from the config the supervisor was last given, not from why the drain began; no state was added.
   (Deciding at the end of the drain from `IHostConfigStore.Current` was tried and withdrawn: `ConfigChangedAsync` applies
   the config it is passed, which may be newer than the store's, and five existing tests say so.)
5. **`FragmentRewriteCoordinator`'s loop ends in one place, under one lock.** It cleared its running flag, released the lock and
   cleared it again in a `finally`, so a change arriving between could start a second loop. Only the `finally` ends a loop now,
   and it decides, under the lock, whether to end or to go round again.
6. **An ADR-022 remount record is put back, with its original deadline, when its attempt is abandoned for a remote that is not
   confirmed.** The attempt spent the record "however it ends", which lost the user's drive for a reason that belongs to Bosun, not
   to the host: it is the same kind of local obstacle as the ones ADR-022's 2026-11-01 amendment keeps a record through. Only the
   abandonment at the check right before `mount/mount` (`DrainCause.RemoteNotReady`) restores it. A deep probe that really
   fails, and a `mount/mount` that fails, still spend the record, and a user unmount, a mode change and a removal still clear
   it. The deadline is not touched at any point, so the record still expires ten minutes after the resume.
7. **A subscriber of `ReadinessChanged` that throws cannot leave the rclone reconcile loop marked as running.** Each subscriber
   is invoked on its own inside a handler guard, and the status handler starts the loop in a `finally`.
8. **Startup and an rclone recovery no longer wait for every host's call before mounting begins.** The ledger already refuses
   an unconfirmed host one by one, and its `Changed` event sweeps a host in the moment it is confirmed, so the wait only made
   every host wait for the slowest one. Startup requests the pass and goes on. The recovery requests it, opens the gate, and
   only then waits for *its own round's* calls (`RequestRoundAsync`, not the older calls still out) before it looks at the
   next restart, so restarts that pile up behind a slow round cost one more round together (`bs-k4yc`).
   *Consequence, stated:* a host whose remote is confirmed before a fault or restart arrives can already be mounting, which
   `bs-k4yc`'s `A_fault_during_the_first_provisioning_is_shown_and_mounts_nothing_until_the_recovery` does not allow for, so that
   test is a race (see the report on bs-dh6n). A mount cut short by the restart ends as the existing drain does; when rcd is
   restarted, a drain that is waiting out its retry timer is taken at once (`OnRcloneRestartedAsync`), because the new process
   holds nothing the old one did.
9. **`GetSnapshot` can be called from any thread.** `MountSupervisor.hosts` is written only on the channel, but the snapshot
   enumerated it from other threads and could throw "collection was modified". Writes and the snapshot's copy take one lock; the
   channel's own reads need none. (Found because mounting now begins while startup is still running.)

**Not proved.** That the installed rclone matches rclone's master in the way decision 1 relies on (concurrent `config/create`
for different remotes). That rcd never holds a request for longer than the 30 s window. That 30 s is anything more than a margin
over the client's 10 s timeouts.

**Tests.** Independent: `Hosting/Independent/RemoteProvisioning/*`. Own: `RemoteProvisioningCoordinatorTests` (same-definition
overlap, a round's own completion, a timeout after the replacement), `RemoteGateTests` (the remount record, the put-back host,
the restart nudge, the snapshot).

### Amendment 3 (2026-12-22, bs-j2tc, bs-v3ka, bs-xpx3): the start and a suspend, and a start that is cancelled

*Proposed engineering decisions, for the maintainer to confirm or change.* Each item says what changed from the text above.

1. **A start that runs after a suspend has run (`bs-j2tc`).** `MountSupervisor.StartAsync` used to adopt surviving mounts whatever
   the supervisor's state, and a suspend that had already run had drained an empty host set, so nothing took those mounts down
   before the sleep. Now, when `suspended` is set as the start's adoption finishes, the start takes down what it adopted with the
   same sweep a suspend makes (every `Mounted` or `Mounting` host to `Draining` with `DrainCause.Suspend`, one batch of unmounts,
   the budget counted from that moment), enables no host (none is probed or mounted while suspended), and leaves the hosts
   `Disabled`, which `ResumeAsync` enables, as it does for every host a suspend left `Disabled`. An on-demand drive adopted this way
   gets the ADR-022 record, as a suspend would give it. This is unreachable through `StartupOrchestrator` (the event source starts
   after the start is queued, so a suspend can only be queued behind it) and is closed for the callers that reach the supervisor
   directly. No state or edge was added. A suspend that is only *pending* when the start runs is unchanged: it is queued behind the
   start and drains what the start adopted.

2. **The probes the start runs are preempted by a suspend (`bs-v3ka`).** This closes the part of "Gap 2" above that concerns the
   start's own probes, and amends ADR-023 decisions 3 and 4 and the text of "D2" for the start only. `MountSupervisor.StartAsync`
   now runs its host loop as a tick (`RunTickAsync`), so `SuspendAsync`'s prologue cancels the token the start's probes are linked
   to, exactly as it cancels a periodic tick's. For each host the start probes the host shallow **before** moving it to `Probing`;
   if a suspend has been called by the time the probe returns (decided by the token alone, so a probe that finishes with
   `Success` just as the suspend arrives is discarded as well), the host is left `Disabled`: no transition, no counter, no
   backoff, no failure row, and the resume enables it behind fresh probes. A host that passed its shallow probe is `Ready` as
   before, and a persistent one's pre-mount deep probe is linked to the same token: a cut deep probe abandons the mount on the
   existing `Mounting -> Draining` edge with `DrainCause.Suspend` (decision 5, D1), not as a failed deep probe. Consequence for the
   suspend budget: a suspend that arrives while the start sits in a slow host's probe no longer waits for that probe (5 s by
   default, up to 30 s); the start returns at once and the suspend action unmounts what an earlier host of the same start
   mounted, inside the budget.

   *Why not the alternatives.* **Splitting the start into one channel command per host** lets a suspend run between hosts but not
   inside one, so a single slow probe still outlasts the budget; it was not enough on its own. **A `Probing -> Disabled` edge** (D2)
   would let the start enter `Probing` first and abandon the probe; it was not taken, because it changes the state-machine table
   and rule 10 for a probe that the same result is reached without: entering `Probing` after the probe leaves the host in exactly
   the state a refused enable leaves it in (`Disabled`). The edge is therefore still absent, and no state or edge was added.
   *Behaviour change to note:* a host whose initial probe is cut short by a suspend is now `Disabled` rather than `Unreachable`;
   it was never a verdict on the host, and the resume probes it again either way.

   *Still not preempted.* The calls that are not probes: the adoption's `mount/listmounts` (10 s) and per-orphan `mount/unmount`
   (30 s), a `mount/mount` already sent (60 s), and drains. A suspend arriving inside one of them still waits for it, as Gap 2
   describes, and that remains the accepted limit.

3. **A cancelled start is torn down like a shutdown (`bs-xpx3`).** The text above made a cancelled start detach the
   subscriptions of the sequence and nothing else: the config handlers of `FragmentRewriteCoordinator`,
   `ConfigReloadHealthReporter` and the provisioning coordinator stayed subscribed, rclone's rcd and the supervisor kept
   running, and the supervisor's own start (which keeps running on its channel after its caller has given up) went on mounting
   hosts with the system events already detached, so no suspend could take those drives down (I8). The generic host does not
   promise a `StopAsync` after a cancelled start (and `App.xaml.cs` passes no token today, so the path is not reached in the
   running application). Decision, keeping the path rather than removing it: on cancellation the orchestrator does what
   `StopAsync` does (marks itself stopped under `lifecycleGate`, `BeginShutdown`, cancels the shutdown token, detaches every
   subscription, disposes the fragment, provisioning and config-reload components, cancels the supervisor loop, stops rcd), with
   one difference: it does not queue `IMountSupervisor.StopAsync`, because that command would wait behind the supervisor's own
   start, which may be inside a call nothing cancels. Cancelling the loop's token cancels the calls the start is in (the
   supervisor's own token is what every rc call is given), and stopping rcd takes every mount with it, as at exit
   (ARCHITECTURE section 6). The teardown is bounded (10 s) and its failure is logged; the cancellation still reaches the host.
   A `StopAsync` that follows waits for that teardown and does nothing else. Only `IMountSupervisor` still calls
   `mount/mount` and `mount/unmount`; nothing new reaches `Mounting`. No state or edge was added. Alternative not taken:
   removing the cancellation path (the start would ignore its token); rejected because the host does pass one, and a start
   that cannot be cancelled blocks the host's own startup timeout.

4. **A host waiting to retry a failed mount, and the other defects of that area (`bs-nhvs`).** Proposed, and each is a
   behaviour change to the rule that "a failed mount is retried on the ladder" (ARCHITECTURE section 4, Backoff):
   (a) `EnableHostAsync` does nothing unless the host is administratively enabled and is still the runtime the supervisor
   holds under its key; a queued enable (a retry timer that had fired, the re-enable a drain queues) could otherwise run for
   a host removed or set to mode none after it was queued, and probe and, if persistent, mount it. (b) Setting a `Disabled`
   host to mode none disposes the retry timer it was waiting on (the `Ready`/`Unreachable` branch already did). (c) A
   mount-affecting edit, and a network change, retry a `Disabled` enabled host at once with the mount-retry ladder reset, and
   a resume resets the ladder as it enables the host; an edit that lands while the failed mount drains does the same when
   the drain completes (`PendingConfig` replaced the definition). Nothing mounts without the probes that precede a mount (I1),
   and none of these acts while the system is suspended or a suspend is pending (I8). The reason: a pause of up to 300 s
   after the very edit or network change that may have fixed the cause is a delay the user cannot see the reason for.
   (d) A persistent host that was refused its mount for a drive letter another host still drained, and is then moved by an
   edit to a free letter, is mounted by that edit (it stayed `Ready` for ever: the drain's completion releases hosts by the
   letter they are configured for now). (e) Reconciliation compares what a letter serves, not only whether it is listed:
   ADR-017 says it catches a mount pointing at the wrong host, and adoption at startup already compares `fs`. A `Mounted`
   host whose letter serves another `fs` is drained as `Automatic`, so it is re-probed and remounted (I1). Not plain
   equality: rclone 1.75.0 adds a `{hash}` suffix to the remote's name when a backend option is overridden (any
   `RCLONE_SFTP_*` environment variable) and turns backslashes into slashes (read from its source), and equality would
   then unmount every healthy drive on every tick. Adoption uses the same comparison.
   (f) `ArmDrainRetryTimer` disposes the timer it replaces. Without it, a drain retry that fired while a suspend was queued
   ahead of it left two retry loops against one drain.
   (g) An enable that waited its turn (a fired retry timer, or the re-enable a drain queues) is dropped if another enable of
   the host has run since it was scheduled. Disposing a timer does not withdraw a command it has already queued, so a
   network change, an edit or a resume could be followed at once by a second attempt at a mount that had just failed.

   *Reported items found to be already fixed or not defects.* "A host re-added while its removal drains is evicted when the
   drain confirms" was fixed by `bs-dh6n` (Amendment 2 item 4: the put-back host's cause is set to `ConfigChanged` and
   `AdministrativelyEnabled` is read from the new definition; `RemoteGateTests` pins it). "A host removed while its drain step
   is in flight can be re-enabled after eviction" is closed by (a): removal clears `AdministrativelyEnabled` first, so the
   queued enable stops; the identity half of the check is additional, since nothing today re-adds the key with a different
   runtime while an enable for the old one is queued.

5. **"Unmount all & re-probe" waits as long as its work can take, says only what it knows, and a command its caller left does
   not run (`bs-745r`).** The limit was a fixed 90 s, justified by a 10 s unmount timeout; the real timeouts are 30 s for
   `mount/unmount` and 10 s for `mount/listmounts`, and the command works through hosts one at a time. Proposed: the limit is
   computed from the hosts at the click (`RepairCommands.SupervisorTimeoutFor`): per mounted host two rounds of unmount and
   verification (the first call may itself outlast the drain's limit, and the forced unmount follows in the same step); per
   other enabled host two probes at the longest configurable probe timeout (30 s) and a `mount/mount` (60 s), since the repair
   re-probes them itself; plus 10 s. When the limit passes the message no longer says nothing was unmounted (it may have drained
   some), and the token the supervisor was given is cancelled: `RepairAllAsync` checks the caller's token before each host, so a
   command still queued does nothing and one under way stops before the next host, leaving what it did in place (the drained
   hosts are re-enabled by their own drains). Only `RepairAllAsync` honours its caller's token this way: a general rule in
   `EnqueueAndWait` would also skip a queued suspend whose caller timed out, which must still unmount (I8). A supervisor that
   has stopped is reported as unable to finish, not as having done nothing. The 3-minute watchdog is unchanged.

---

## ADR-013 — The Terminal profile contract: the config key is the identity

**Status:** Accepted (2026-08-16). Resolves `bs-z0q` and `bs-08g`. Amends ADR-006's
implementation note. **Amendment 1 reverses Decision 1 and withdraws Decision 3.** Amendment 3 is proposed.

**Context.** `docs/ARCHITECTURE.md` §3 said a host's profile commandline is
`ssh <host>` without ever saying what `<host>` expands to, and ADR-006 described
profile GUIDs loosely. E7 and E8 were built independently against that same
sentence, which is not a safe way to build a contract between two components.

Verified research into Terminal's fragment mechanism (recorded on `bs-3ir`)
established that Terminal derives a fragment profile's GUID as
`UUIDv5(UUIDv5(TERMINAL_FRAGMENT_NS, app-name), profile-name)` — the GUID is a
hash of the **name**.

**Decision.**

1. The emitted commandline uses the host's **config key**:
   `ssh example-nas`, or `ssh -t example-nas tmux new -A -s <session>`.
2. Bosun emits an **explicit `guid`**, derived by the documented UUIDv5 algorithm
   from the host's **config key** rather than letting Terminal derive one from
   `display_name`.
3. Using key-based profiles means Bosun's Terminal profiles depend on the user's
   own `~/.ssh/config`. That is a **documented prerequisite**, stated in README's
   Requirements and given a triage row in `docs/OPERATIONS.md`.

**Reasoning.**

*Why the config key and not a fully-specified `ssh -i <key> -p <port> <user>@<host>`.*
The fully-specified form looks more self-contained and is worse. It targets
`user@hostname` directly, so it does **not** match a `Host <alias>` block in the
user's `ssh_config` — which silently discards `ProxyJump`, custom ciphers, agent
forwarding, and everything else configured there. ADR-010 explicitly courts users
with bastion hosts, and `ProxyJump` is exactly how those are reached. `hosts.toml`
does not model any of it and should not; `ssh_config` already does that job well.

The tempting counter-argument — that `hostname`, `port`, `user` and
`identity_file` become dead weight if the terminal profile ignores them — is
wrong. Those four fields are what `config/create` writes into the rclone sftp
remote. They earn their place serving rclone whatever the profile emits.

*Why an explicit GUID from the config key.* Because the GUID is a hash of the
profile name, renaming a host's `display_name` makes Terminal see an entirely new
profile, silently orphaning whatever per-profile customisation the user had
layered onto the old one. The config key is already the stable identity
everywhere else in the system: E2 deliberately separated `Key` from
`DisplayName`, E5 keys supervisor state on it, E8 correlates live sessions to it.
Letting Terminal identity follow `display_name` would make this the single place
where identity means something different.

Owning the derivation costs about twenty lines, and Microsoft publishes a worked
test vector (app `"Git"`, profile `"Git Bash"` →
`{2ece5bfe-50ed-5f3a-ab87-5cd4baafed2b}`) so the implementation is verifiable
rather than hopeful. Use it as a unit test.

**Consequences.**

- README's Requirements section must state that Bosun's Terminal profiles expect a
  matching `Host <config-key>` block in `~/.ssh/config`. This is the one genuine
  cost of the decision and it must not be discovered by a user at the point of
  failure.
- `docs/OPERATIONS.md` gains a triage row: profile opens but the connection fails
  → check for a matching `Host` block.
- E8's `SshCommandLineParser` is already correct under this decision and needs no
  change. The E7/E8 contract should still be pinned by a test that feeds E7's
  actual emitted commandline through E8's parser and asserts it correlates —
  cheap, and it is the contract.
- Bosun may *read* `~/.ssh/config` if validating the prerequisite ever becomes
  worthwhile. Invariant I5 forbids touching Terminal's `settings.json`; it says
  nothing about ssh's config. Not worth building until wanted.

**Amendment 1 (2026-08-17, `bs-dkm`) — Decision 1 is reversed. The commandline
uses the host's own connection details, not its config key.**

Decision 1 was wrong, and the way it failed is the tell.

A host was added through the GUI with hostname, port, user and key all filled in.
Its drive mounted. Its terminal then failed with
`ssh: Could not resolve hostname aws-example-tm` — ssh had been handed the
config key, found no matching `Host` block, fell back to treating the alias as a
literal hostname, and asked DNS to resolve it. The only reason the *first*
configured host worked is that a matching `Host` block happened to already exist
for it.

Both mitigations this ADR specified were in place and neither helped: README's
Requirements paragraph said it, and `docs/OPERATIONS.md` had the triage row. The
prerequisite was documented *and* still discovered at the point of failure, which
is exactly what the Consequences section said must not happen. A trap that is
documented is still a trap.

**The revised decision.** The emitted commandline is:

```
ssh -i "<identity_file>" -p <port> <user>@<hostname>
ssh -t -i "<identity_file>" -p <port> <user>@<hostname> tmux new -A -s <session>
```

*Note (2026-12-23, documentation review; a fact, not a decision):* Bosun now also emits `--` before
`<user>@<hostname>`, so a value that starts with `-` is never read as an option (`FragmentProfileGenerator`).

*Why the original reasoning does not survive.* It rested on a false dichotomy —
that a fully-specified invocation means "`ssh_config` is bypassed". It does not.
ssh matches `Host` patterns against **the target named on the command line**, so a
`Host <hostname>` block still applies and `ProxyJump` keyed on the real hostname
still works. What changes is only that reaching a bastion no longer *requires*
inventing a per-host alias first. And where a command-line option does override
the config file, that precedence is the one a user filling in a dialog expects:
the port they typed wins.

The original ADR also argued that `hostname`/`port`/`user`/`identity_file` "earn
their place serving rclone whatever the profile emits". True, but it proves less
than it appears to: it explains why those fields exist, not why the terminal path
should decline to use them. ADR-019 later put those four fields in a GUI form.
Collecting them in a dialog and then not connecting with them is indefensible.

*What is unaffected.* Decision 2 stands unchanged — the profile `guid` is still
derived from the config key, and the key remains Bosun's stable identity for
supervisor state, session correlation, and fragment identity. The key stopped
being a *network name*; it did not stop being an *identity*.

Decision 3 is withdrawn. There is no longer a prerequisite for README to state.

*Cost, paid.* E8's `SshCommandLineParser` was **not** already correct under this
change — the claim above that it needed none was true only while E7 emitted a bare
target. It now walks the argument list getopt-style rather than matching two rigid
shapes, so a flag's value is never mistaken for the target, and correlating a live
`ssh.exe` back to a host key moved from a dictionary lookup to a hostname match in
`SshSessionMonitor`, narrowed by user and port. An ambiguous match resolves to
**no** host rather than a guess: reporting a session under the wrong host would
show activity on a host that has none.

The E7/E8 contract test the Consequences called for now runs the invocation
through a real `SshSessionMonitor` rather than the parser alone, because with the
key no longer appearing in the command line, a parser-only assertion would no
longer test the property that has to hold — that a terminal opened from a Bosun
profile shows up in the tray under the right host.

*Verified, not assumed.* Against a real `cmd.exe` and the real Windows OpenSSH
binary: a quoted key path containing spaces survives the reconnect wrapper as a
single argv entry (no `/s` needed), and Windows OpenSSH expands a leading `~` in
`-i` itself — so the generator passes the path through unexpanded and stays pure.

**Amendment 2 (2026-11-02, `bs-4ic`, `bs-2s1`) — launch by GUID, not by name.**
Decision 2 makes the GUID the stable identity, but launch sites and the docs still
said `wt -p "<host>"`. That selects by profile **name**, and the name is
`display_name`, not the config key, so it matched only when the two happened to be
equal. Every Bosun launch of a profile (tray "Open terminal", autostart tabs) now
passes the braced GUID — `wt -w 0 new-tab -p "{guid}"` — built in one place,
`TerminalProfileArgument`. Windows Terminal documents `--profile` as accepting a
name or a GUID; the maintainer confirmed on 2026-11-02 that the braced GUID form
opens the right profile on their machine. CLAUDE.md §7 item 1 and
`docs/WORK-BREAKDOWN.md` (E7) state the GUID form.

**Amendment 3 (2026-12-22, `bs-ghrz`, `bs-98hb`, proposed) — the reconnect loop pauses and resets, and two
more config values are checked before they reach Terminal or ssh.**
(1) `session.reconnect` ran its five attempts back to back, so a network that was still down used them all
within seconds, and the count covered the tab's whole life. The loop now waits 5, 10, 20, then 40 seconds
between quick failures (about 75 s), starts the count again after a connection that lasted 60 s, and stops
at once on `cmd.exe`'s 9009 (ssh not found). Any exit code other than 255 ends the tab, as before. The
wait is `ping`, not `timeout`, because `timeout.exe` returns at once when there is no console to read
from. The cap of 5 stays: it is the limit for failures that waiting does not cure (a host that is down, a
refused key). The numbers are an engineering proposal, not a maintainer decision.
(2) `session.tab_color` is checked as `#RGB` or `#RRGGBB` at load, because Windows Terminal reads no
other form. (3) `identity_file` must be an absolute path after `~` expansion, and may not contain `$`:
Bosun, ssh and rclone resolved a relative path against three different folders, and rclone expands `$name`
in `key_file` where ssh does not. Details and the exact rules are in `docs/CONFIG-SCHEMA.md`.

---

## ADR-014 — Unreachable hosts: poll by tier, and make the Mount click mean something

**Status:** Accepted (2026-08-16). Resolves `bs-gaw`. Amends ADR-008 and ADR-011.

**Context.** Independent adversarial testing of E5 surfaced a contradiction
between two accepted decisions.

ADR-011 rule 1 says `probe.interval_seconds` governs polling while a host is
**idle**, naming `Ready` *and* `Unreachable`, and that `0` means do not poll while
idle. Its Consequence paragraph is blunter: "on-demand hosts generate no traffic
until the user mounts one."

`docs/ARCHITECTURE.md` §4 Backoff says `Unreachable → Probing` uses the backoff
ladder, unconditionally, with no exemption for `interval_seconds = 0`. The
implementation follows §4 and polls an `interval_seconds = 0` on-demand host every
300s forever while its server is off.

Taking ADR-011 literally is worse, and this is the part that makes the decision
non-obvious: an `Unreachable` host that is never re-polled can never reach
`Ready`, and transition rule 1 forbids `Mounting` from anywhere else. So the
tray's Mount click on that host becomes a **permanent silent no-op** — the user
clicks, nothing happens, forever, with no error. Today `RequestMountAsync` in
that state logs at Debug and returns.

**Decision.**

1. A host in `Unreachable` is polled on the backoff ladder **if its mount mode is
   `persistent`**. Persistent hosts must keep polling: that is the mechanism by
   which a drive returns on its own, which is `docs/OPERATIONS.md` T2.
2. An **on-demand** host in `Unreachable` is **not** polled. It stays dark until
   the user acts.
3. `RequestMountAsync` on an `Unreachable` host **triggers an immediate probe**,
   and proceeds to mount if it passes. It is never a silent no-op.

**Reasoning.**

The split by tier is what makes ADR-008 and ADR-011 true rather than
aspirational. "On-demand hosts generate no traffic until the user mounts one"
holds literally, because under decision 3 the user's click is precisely what
generates the traffic.

Decision 3 also honours Invariant I1 without weakening it. The click does not
mount; it *probes*, and mounts only if the probe passes. Nothing reaches
`Mounting` except from `Ready` after a passing deep probe, exactly as before — the
user's action simply supplies the trigger that a suppressed timer would not.

The alternative, polling every `Unreachable` host regardless of tier, costs one
probe per down host per 300s. Small, but it is exactly the noise ADR-008 set out
to avoid, and on-demand hosts are frequently the ones that are off.

**Consequences.**

- `docs/ARCHITECTURE.md` §4 gains an explicit rule for `RequestMountAsync` from
  `Unreachable`. "Silently does nothing" is not a defensible behaviour for a tray
  menu item and should never have been reachable.
- ADR-011's Consequence paragraph becomes literally true rather than approximately
  true.
- A persistent host that is unreachable still generates ladder traffic while its
  server is off. That is intended: it is what makes the drive come back without
  the user doing anything.

**Note (2026-11-02, `bs-brb`): the test this ADR cites was rewritten.** Decision 1 above
says persistent polling is "`docs/OPERATIONS.md` T2". When this ADR was accepted, T2 was the
laptop test "close the lid on one network, open it on another". `bs-aya` replaced it (see
ADR-001's amendment): T1 is now an overnight sleep and T2 a network interruption. The decision
is unchanged. The behaviour it names, a persistent host returning on its own once its server is
reachable again, is now exercised by T1 (a wake before the network is up) and by T2 (the link
coming back).


---

## ADR-015 — A user-requested unmount parks the host

**Status:** Accepted (2026-08-16). Resolves `bs-cql`. Clarifies ADR-005 and
`docs/ARCHITECTURE.md` §4 rule 6. Amended below: a config reload no
longer un-parks (`bs-7ck`); a change of mode to `persistent`, or out of `none`, does (`bs-uzy`).

**Context.** Independent adversarial testing of E5 found that a **persistent**
host the user unmounted from the tray drained and then **remounted itself within
the same drain**. `CompleteDrainAsync` auto-re-enabled every host, and
`OnEnteredReadyAsync` auto-mounts persistent hosts on every arrival at `Ready` —
including the arrival immediately following the user's own unmount.

The behaviour was implemented as "stays parked" ahead of this decision, and the
implementation shipped on `main`. This ADR records the reasoning and ratifies it,
rather than leaving live behaviour resting on an unrecorded interpretation.

**Decision.** A user-requested unmount **parks** the host. It stays unmounted
until one of: an explicit user remount, or an application restart. The host
continues to probe normally while parked — it simply does not auto-mount. The
parked state is exposed in the supervisor snapshot.

**Amendment (`bs-7ck`): a config reload no longer un-parks.** This ADR originally
listed "a configuration reload" alongside an explicit remount and a restart, and
`docs/ARCHITECTURE.md` §4 rule 9 said the same. That was written when a reload
meant the user had deliberately opened `hosts.toml` in an editor and saved it —
itself an act of intent, and a rare one.

ADR-019 makes that false. The window now writes `hosts.toml` on **every** host
edit, so under the original wording a drive the user had explicitly unmounted
would come back the next time they changed *any* host's tab colour. The click that
un-parks would be one the user never connected to that host at all.

Parking is deliberately in-memory and is not persisted to config, so a restart
still clears it — that is unchanged and correct: a fresh process has no memory of
a session-scoped decision. What is removed is the middle term. The rule is now
symmetric with how parking is *set*: an explicit user action sets it, and only an
explicit user action clears it.

Found by independent test authorship of `bs-7ck`, which spotted that its spec and
this one disagreed rather than implementing to one and leaving the other stale.

**Amendment (2026-11-07, `bs-uzy`, maintainer decision B): changing a host's mode
from on-demand to persistent un-parks it.** The previous amendment says only an
explicit user action clears what an explicit user action set. Editing a host's
`mount.mode` to `persistent` in the host editor is such an action: it means "use
this drive again". So that one edit now clears the park, and the host then behaves
as an unparked persistent host: if `Ready` it mounts now, if `Unreachable` it
mounts when it next reaches `Ready`, and in any other state the ordinary persistent
paths mount it later. Every one of those mounts still goes through
`TryBeginMountAsync` and its probe (Invariant I1). One `Information` line is logged
when this clears a park.

What does **not** clear a park: any other edit (hostname, idle seconds, tab colour
and so on); a change to `on-demand` (an on-demand host never auto-mounts, so there
is nothing to un-park and the park stays); and a change from `none`, which was not
in the decision (**corrected 2026-11-07, `bs-uzy.1`**: a change *out of* `none` does
clear it, see below).

**Correction (2026-11-07, `bs-uzy.1`, maintainer decision A): two edge cases clear
the park too.** The `bs-uzy` amendment left two cases open; the maintainer decided
both clear the park.

1. *An edit to `persistent` while the user's unmount is still draining.* A park is
   set only when a user-unmount drain completes. Clearing it at the edit therefore
   did nothing: the drain finished afterwards and parked the host as `persistent`,
   so the user's later act was ignored. The edit now marks the in-flight drain so
   its completion does not park; the host goes through the ordinary re-enable
   (probe, then the persistent paths mount it from `Ready`). Nothing is mounted
   from the drain completion, so Invariant I1 holds. A drain that completes with
   the host still `on-demand`, and a `persistent` to `on-demand` edit during a user
   unmount, still park as before.
2. *Any change out of `none`.* `IMountSupervisor.ConfigChangedAsync` already says a
   change from `none` "begins supervising from `Disabled`, exactly as at startup",
   and nothing is parked at startup. So a parked host edited to `none` and later to
   `persistent` (or `on-demand`) is no longer parked. This replaces the sentence
   above that a change from `none` does not clear a park. A change **to** `none`
   still does not clear it.

The same `Information` line is logged when either case clears a park that was
already set.

What this fixes: before, the `Ready` branch of the on-demand-to-persistent change
mounted the host without looking at the park, while the other three persistent
auto-mount sites respected it. A host the user had unmounted, switched to
persistent and back to on-demand, then put through a suspend, was therefore
remounted at wake by the ADR-022 record. That left a host `Mounted` while parked,
which undid the user's unmount. With this amendment `Mounted` and parked no longer
coexist on any path found.

*Rejected: option A, "respect the park"* (add `&& !host.UserParked` at the mount
site, so the switch to persistent leaves the host parked). It is the smaller
change and keeps the amendment above literally true, but a user who deliberately
switches a drive to persistent would then find it still absent, with the tray
showing it parked and no hint that the edit they just made was ignored.

**Reasoning.**

*The spec already says this, read as a whole.* §4 lists "user unmount" as a
`Mounted → Draining` trigger. `Draining`'s only outgoing edge is `→ Disabled`.
`Disabled`'s only outgoing edge is "enable", and its only annotation on the
diagram is "user disables". Followed end to end, a user unmount ends **parked**.
Rule 6 governs a *tier's resting state* — where a host sits when nothing has
happened — not the override of an explicit command. ADR-005 concerns unmounting
on *probe failure* and says nothing about undoing a deliberate instruction.

*And it is what the click means.* Clicking "unmount" and watching the drive
reappear a minute later reads as the tool ignoring you. There are ordinary
reasons to want a letter released: copying a large file locally, a flaky link,
maintenance on the far end, or running a backup that should not traverse a network
mount. Without this there is no in-app way to achieve any of them short of
editing `hosts.toml`.

*Why it still probes while parked.* So the tray can show live reachability. A
parked host that also stopped probing would render as unknown, which looks like a
fault; the whole point is that a drive deliberately absent must not look like a
drive that broke.

**Consequences.**

- `docs/ARCHITECTURE.md` §4 gains rule 9 stating this explicitly. The ambiguity
  existed because the diagram implied it without any rule saying it.
- The tray (E9) must distinguish **parked** from **unreachable** from **mounted**.
  A user who parked a drive should see that they parked it. This joins ADR-012's
  requirement that the icon and status window explain state causally.
- `Disabled` currently conflates three things — never-enabled (`mode = "none"`),
  parked-by-suspend, and drained-and-about-to-re-enable. That conflation is *why*
  this bug existed. A distinct parked state, or an `AdministrativelyEnabled` flag
  the user unmount clears, would make rule 6 decidable rather than inferable.
  Worth revisiting if the supervisor's state handling is touched again.

**Rejected alternatives.**

*Keep auto-remounting and make the UI honest* ("unmount (will remount when
reachable)"). Cheap, and it removes the surprise without removing the problem —
the user still cannot release a drive letter.

*Treat a user unmount as administratively disabling the host until re-enabled.*
Strongest reading, but it makes the persistent tier stop meaning anything for that
host until the user remembers to re-enable it, and a forgotten disable is a worse
failure than a forgotten park — the drive silently never returns, even after a
restart.

---

## ADR-016 — A mounted host is also deep-probed, on its own cadence

**Status:** Accepted (2026-08-16). Resolves `bs-2eg`. Amends ADR-011. Amended below: the
probe of a mounted host is now `vfs/refresh`, not `operations/list` (`bs-8cm`), and the detection bound is 610 s
with the defaults, not 600 s (`bs-gbf`).

**Context.** ADR-011 settled *that* a `Mounted` host is always probed; it did
not revisit *what the probe checks*. `HandleMountedProbeDueAsync` calls only
`ProbeShallowAsync` — a TCP connect to `host:port`. `docs/ARCHITECTURE.md` §3
already states the principle this violates: "TCP success does not imply SFTP
success. Never mount on a shallow probe alone" — but the principle was applied
only to the transition *into* `Mounting`, never to the recurring check on a host
already `Mounted`.

That gap is not an edge case for this project's actual deployment (desktop +
LAN NAS, not the laptop dock/undock scenario the spec was originally framed
around). It is the maintainer's two most likely failure modes:

1. **Overnight sleep.** The desktop sleeps with a mount up. The NAS stays on the
   same LAN and keeps answering port 22, but the SSH channel underneath the
   mount dies — timed out, `sshd` restarted, session reaped. On wake, the
   shallow probe **succeeds**, `ConsecutiveMountedFailures` resets to zero, and
   every filesystem call into that drive hangs. Explorer freezes.
2. **A network interruption** shorter than `failures_before_unmount ×
   mounted_probe_interval_seconds` never trips the shallow-failure threshold,
   but is easily long enough to kill the SSH channel underneath the mount.
   Identical signature once the host returns: probe passes, mount is dead.

Invariant I8 (unmount on suspend) defends case 1 only if the drain completes
before the machine actually sleeps — §3 already documents it as best-effort,
and it does not defend case 2 at all. Nothing else in the state machine watches
for this, because by the only measure ADR-011 established, the host is healthy.
This is an Invariant I2 hole ADR-005's design did not anticipate: ADR-005
assumes it is the host becoming *unreachable* that signals trouble, and in both
scenarios above it never does.

**Decision.**

1. A host in `Mounted` is deep-probed (`operations/list`, via
   `IProbe.ProbeDeepAsync`) on its own recurring cadence,
   `global.mounted_deep_probe_interval_seconds` (default 300s), **in addition
   to**, never instead of, the shallow cadence ADR-011 established. The two
   probes run independently — a change to one's cadence or outcome must not
   affect the other's schedule.
2. The deep probe goes to `rclone rcd` over loopback HTTP, exactly as the
   pre-mount deep probe does, and is bounded by `probe_timeout_seconds`. It
   never touches the mounted drive letter directly (`DriveInfo`,
   `Directory.GetFiles`, a shell enumeration, etc.) — that is precisely the
   call that can hang, and `MountSupervisor`'s channel is *globally*
   serialised (see its class remarks), so one hung enumeration would stall
   every other host's probing and mounting, turning a single dead mount into a
   total supervisor stall. If drive-letter-level verification is ever wanted,
   it must be strictly out-of-band with a hard, enforced timeout — not this
   mechanism.
3. A failed deep probe accumulates on its **own counter**,
   `ConsecutiveDeepProbeFailures`, structurally separate from the shallow
   probe's `ConsecutiveMountedFailures` — never shared, never merged. It drains
   after a **fixed 2** consecutive deep-probe failures — a hardcoded internal
   constant, not a new `[global]` field (see Rejected alternatives for why
   neither "share the shallow counter" nor "make the threshold configurable"
   survived contact with the actual implementation). A successful deep probe
   resets its own counter to zero.
4. `global.mounted_deep_probe_interval_seconds` is a new `[global]` setting,
   default `300`. Absent means `300`, not a validation error — the same
   "absent means default" treatment ADR-011 established for
   `mounted_probe_interval_seconds`, for the same reason (rejecting a whole
   config for a newly-introduced key would break every existing `hosts.toml`
   on upgrade). Zero or negative *is* a validation error, because it would
   disable the cadence this ADR exists to guarantee.

**Reasoning for a fixed threshold of 2, not 1 and not `failures_before_unmount`.**
A deep probe failure is qualitatively stronger evidence than a shallow one: a
shallow (TCP) failure could mean the host rebooted, a firewall blipped, or the
network hiccuped for a moment that says nothing about the mount itself, while a
deep probe failure means the thing that actually serves the drive letter's I/O
just failed to list its own root directory over the very channel the mount
depends on. Treating it as one shallow-probe-equivalent failure against the
*shallow* threshold (default 3, `+1` per deep failure) would mean the tool has
strong evidence of a dead mount and chooses to wait for further ticks anyway —
the "may be too lenient" reading this ADR is scoped to reject — and, worse, the
implementation this ADR originally specified (`+1` against a *shared* counter,
jumping straight to `failures_before_unmount` on a single failure) turned out to
be actively unsafe: see the "Rejected: share the counter" entry below for the
concrete bug it caused. `2` is not `1` because a single loopback-HTTP hiccup
against `rclone rcd` — itself possibly momentarily busy, e.g. mid VFS-cache
flush — should not be instantly fatal to an otherwise healthy mount; the deep
probe is strong evidence, not infallible. `2` is well short of the shallow
default of `3` specifically because the underlying signal is stronger, and it
is a fixed constant rather than a fraction of `failures_before_unmount` so that
tuning the shallow ladder for an unrelated reason (a flakier network, a stricter
SLA) cannot silently make the deep-probe path more lenient than intended.

**Consequence.** Worst-case detection latency for a mount whose SSH channel has
died while the TCP-level host stays reachable is bounded by
`2 × mounted_deep_probe_interval_seconds` (default 600s / 10 minutes) — not by
`mounted_probe_interval_seconds × failures_before_unmount`, which never fires in
this failure mode because the shallow probe keeps succeeding. Ten minutes is
slower, in raw wall-clock terms, than the shallow ladder's own worst case (three
minutes with the defaults) — a comparison worth naming explicitly rather than
glossing over: it is not an apples-to-apples comparison, because two independent
deep-probe failures are qualitatively stronger evidence of a dead mount than
three TCP timeouts, and because the prior state of the world was "never
detected at all." Ten minutes to detect and clear a wedge the tool previously
could not detect *ever* is the actual trade-off this ADR makes, not "ten minutes
instead of three." `docs/OPERATIONS.md` should gain a T-series row for this
scenario once the manual test protocol is next revisited (tracked separately;
not part of this delivery — see the implementer's report).

**Rejected alternatives.**

*Share `ConsecutiveMountedFailures` with the shallow probe, weighting a deep
failure heavily (jump straight to `failures_before_unmount`) rather than `+1`.*
This was the ORIGINAL design for this ADR, and it shipped, briefly, inside this
delivery before being caught: with the shipped defaults (60s shallow / 300s
deep — an exact 5:1 ratio), both timers are armed from the same instant every
time a host enters `Mounted`, so the deep-probe tick and the 5th consecutive
shallow-probe tick land on the *exact same instant*, every cycle, for the life
of every mount. `MountSupervisor`'s channel processes same-instant timer
continuations one at a time, in whichever order they happened to be enqueued —
and with a shared counter, a coincidentally-successful deep probe processed
first could silently reset a shallow-failure streak one tick before it reached
threshold, defeating `docs/ARCHITECTURE.md` §4 rule 3's "exactly N consecutive
failures unmounts" guarantee. This was caught by
`Independent/FailureAccountingTests` (`Exactly_N_consecutive_failures_unmount…`
and `Interleaved_successes_reset_the_count…`) going red against a default
configuration that is a completely ordinary, recommended one — not a contrived
adversarial config. It is an order-dependent race baked into the shipped
defaults, not a one-off test artefact, and no adjustment to the default interval
values would have been a real fix (a user is free to choose any two intervals
where one divides the other — 60/120, 30/300, etc. — and hit the identical
coincidence). Structurally separating the counters removes the race entirely:
neither probe's bookkeeping can be affected by the other's outcome, regardless
of instant-level coincidence or channel-processing order.

*Make the deep-probe failure threshold a new configurable `[global]* field.*
Rejected under this project's "do not add a setting for every knob" style
(`CLAUDE.md` §5) and the fact that no defensible value range presented itself —
unlike `mounted_deep_probe_interval_seconds` (a cadence, naturally expressed in
seconds with an obvious sensible default), a *failure count* threshold's only
principled values are small integers close to `1`, and the reasoning above
already picks `2` without needing a knob. If real-world use ever demonstrates
`2` is wrong, it is a one-line constant to change, not a schema migration.

*Weight a deep failure at the full shallow threshold via a shared counter but
fix the race some other way (e.g. process same-instant timers in a fixed
order).* Considered, and rejected: making correctness depend on a specific,
undocumented processing order for same-instant channel continuations is fragile
in exactly the way the shared-counter design already proved itself to be —
it trades one order-dependent behaviour for a different, only slightly less
fragile one, rather than removing the dependency. Structurally independent
counters are the fix that makes the *order* of same-instant processing
irrelevant, which is the actual property wanted.

*Force a deep probe immediately on every shallow-probe cycle instead of a
separate slower cadence.* Rejected: it would make the deep probe as frequent as
the shallow one, generating continuous SFTP-level traffic against a host the
user is not actively touching in most minutes of the day, for a payoff (faster
detection) that is not actually needed — a 300s cadence with a 2-failure
threshold is already fast enough that the worst case is "wake the desktop, wait
up to ten minutes," not the alternative of a wedge that never resolves at all.

### Amendment (2026-11-02, `bs-gbf`): the detection bound includes the probe time

**Context.** The Consequence paragraph bounds detection at
`2 × mounted_deep_probe_interval_seconds`. Writing the manual test T7 showed the bound is
short. It counts the two waits but not the two probes. Reading the code confirms why:
`HandleMountedDeepProbeDueAsync` re-arms the deep-probe timer only after the probe returns, so
consecutive probes start `D + (time the previous probe took)` apart, and a probe that fails by
timing out takes the whole of `global.probe_timeout_seconds` (`P`), the budget
`HostProbe.ProbeDeepAsync` enforces. A probe that fails fast takes less, so `P` is the ceiling.

**Amendment.** The worst case from a mount's last good deep probe to the start of its drain is
`2D + 2P`, where `D` is `mounted_deep_probe_interval_seconds` and `P` is
`probe_timeout_seconds`: wait `D`, first probe fails (up to `P`), wait `D`, second probe fails
(up to `P`), drain begins. With the defaults (`D` = 300, `P` = 5) that is 610 s, not 600 s.
The unmount that follows the drain's start is not counted in either figure. The decision
(two consecutive failures, own counter, own cadence) and the trade-off argued above are
unchanged; only the arithmetic is corrected. `docs/ARCHITECTURE.md` §6 and
`docs/CONFIG-SCHEMA.md` carry the corrected figure; `docs/OPERATIONS.md` T7 already allows
`2D + 2P`.


### Amendment (2026-11-22, `bs-8cm`): the deep probe goes through the mount's own connections

*Context.* Found by the 2026-11-09 whole-project review, confirmed from rclone v1.75.0 source (read,
not run). Decision 2 says the deep probe goes to rcd "exactly as the pre-mount deep probe does", and
the Context assumes that checks the channel the mount depends on. It does not:

- rcd caches one Fs object per canonical fs string (`fs/cache/cache.go`), and each sftp Fs has its own
  pool of SSH connections (`backend/sftp/sftp.go`, `getSftpConnection`). The deep probe listed
  `bosun-<key>:`; the mount uses `bosun-<key>:<remote_path>`. With a `remote_path` they are two pools,
  and the probe always used a connection of its own.
- A pooled connection is handed out without a liveness check (only `c.closed()`, which sees a death
  the SSH library has already noticed), and an idle mount sends no keepalives. A connection that died
  silently stays in the mount's pool; the next operation on it can block for minutes.
- So a fresh login from the probe succeeded whenever the host was reachable, which is exactly the
  case items 4 and 5 of the v1 definition of done depend on catching.
- rclone closes a pool after `idle_timeout` (default 60 s) unused; the mount's next operation then
  dials a fresh connection. The danger is a dead connection in a pool that is in use.

*Decided by the maintainer:*

1. A `Mounted` host's deep probe calls rc **`vfs/refresh`** on the mount's exact fs string (the VFS
   name `mount/mount` was given), bounded by `probe_timeout_seconds`. That re-reads a directory
   through the mount's own Fs and connection pool. A timeout or error is a deep failure and feeds
   Decision 3's counter and I2 unchanged.
2. The pre-mount deep probe lists the mount's exact fs string (`bosun-<key>:<remote_path>`), not the
   remote root. It therefore also proves `remote_path` exists before the host is mounted.
3. One helper builds the fs string, and the mount, the pre-mount probe and the mounted probe all use
   it; a test pins that they agree.
4. Neither probe touches the drive letter (Decision 2 stands).

*To be checked against real rclone, by the maintainer:* cut the network under a live, in-use mount
(for example a firewall rule blocking the host) and confirm the mounted deep probe fails within
`probe_timeout_seconds`; and confirm `vfs/refresh` on a healthy mount succeeds without visible cost.
If either fails, this decision is reopened.

---

## ADR-017 — State that survived a transition is not trusted

**Status:** Accepted. Resolves `bs-mk4`, `bs-brv`, and item 1 of `bs-u4a`.
Extends ADR-016.

**Context.** Three defects were filed independently, by three different agents,
against three different components:

- `bs-mk4` — a network change force-probes mounted hosts with the **shallow**
  probe only. The deep probe added by ADR-016 keeps its own timer and is not
  forced.
- `bs-brv` — `ResumeAsync` drops `Mounted`/`Mounting` into a `default:` case
  commented *"suspend already drained them"*, and never calls `mount/listmounts`
  at all.
- `bs-u4a` item 1 — `docs/ARCHITECTURE.md` §3's event table gives **network
  change** the stronger treatment ("re-probe all immediately; force-probe mounted
  hosts") and **resume** the weaker one ("re-probe all immediately").

Each was locally reasonable. `bs-brv`'s comment is a correct reading of rule 5 in
isolation. `bs-mk4` is a defensible scope boundary for the epic that introduced
the deep probe. §3's asymmetry was written before either existed.

Together they are one defect wearing three costumes: **the supervisor trusts
mounted state that has just survived a power or network transition.**

That state is the least trustworthy state the application ever holds. Across a
suspend, `rclone rcd`'s child process, the WinFsp driver, the TCP stack and the
SSH channel underneath every mount have all been through a power transition. The
supervisor's belief about what is mounted was formed before all of that and has
been verified against nothing since.

The specification already says so, in the row that matters most —
`docs/ARCHITECTURE.md` §6: *"Machine sleeps with mounts up | Unmount on suspend.
**If we missed it, force-unmount and reconcile on resume.**"* — and §3 agrees from
the other side: *"accept that a forced unmount may be needed on resume."* No
component implements it.

**Decision.**

After **any** power or network transition — resume, or a network address change —
the supervisor does not trust its own mounted state. It re-derives it:

1. **Reconcile against `mount/listmounts` first.** Ground truth before anything
   else. A mount the supervisor believes in that is absent, or present and
   unknown, is corrected before any probe result is interpreted.
2. **Force both probes for hosts that are still `Mounted`** — shallow *and* deep.
   ADR-016's deep probe is the only check that can see a dead channel under a live
   host, and a transition is precisely when that becomes likely.
3. **Resume is at least as strong as a network change**, never weaker. §3's event
   table is corrected accordingly.

**Reasoning.**

*Why the asymmetry was backwards.* A network change means the path to the host may
have altered. A resume means **everything** may have altered — including the local
components doing the mounting. Giving resume the weaker treatment inverts the risk
ordering, and it is what let `bs-brv` look correct in review.

*Why reconciliation comes before probing.* A probe answers "is the host
reachable"; `listmounts` answers "what is actually mounted". After a transition the
second question is the one whose answer we have no basis for, and interpreting
probe results against a stale mount table is how a host gets marked healthy while
its drive letter points at nothing. Since `bs-ka9`, adoption is `Fs`-aware, so
reconciliation is also where a mount pointing at the *wrong host* gets caught.

*Why this costs almost nothing.* Transitions are rare — a sleep/wake cycle a day,
network changes occasionally, and those are now debounced. The cost is one
`listmounts` plus one deep probe per mounted host per transition. Against that: the
current periodic cadence means a dead mount can persist roughly ten minutes after
an event that explicitly told us to look.

*Why a principle rather than three patches.* Three agents independently produced
three locally-sound decisions that combined into a hole. A rule stated once —
*after a transition, re-derive; do not trust* — is checkable in review, and the
next transition-like event added to the system inherits it instead of re-deriving
it badly.

**Consequences.**

- `ResumeAsync` and `NetworkChangedAsync` converge on a shared "re-derive" path
  rather than each hand-rolling a subset.
- `docs/ARCHITECTURE.md` §3's event table and §4 rule 5 both need amending; §6's
  failure row finally becomes implemented rather than aspirational.
- ADR-016's deep probe becomes reachable by force, not only by its timer.
- More probe traffic immediately after a transition. That is the intended trade
  and is bounded by the number of mounted hosts.

**The sub-decision this left open, settled at implementation.**

The question was whether a forced deep-probe failure *immediately after a
transition* is conclusive enough to drain, or must still meet ADR-016's threshold
of two.

**Settled: one post-transition deep failure is conclusive, but only once `rclone
rcd` has answered `core/version`.** The gate is what makes the single failure
safe. Without it the two readings of a failed `operations/list` — "the SSH channel
under this mount is dead" and "rcd has not finished coming back yet" — are
indistinguishable, and acting on the second unmounts a healthy drive on every
resume. With rcd confirmed live, only the first reading remains, and a transition
is corroborating evidence that makes waiting for a second failure a cost paid in
exactly the window where a wedged drive is most likely.

If `core/version` does not answer, the reconciliation does not run at all: the
supervisor cannot distinguish anything without rcd, so it retries on the ordinary
cadence rather than guessing. That is the same posture as I1 — no action on
unverified state — applied to the supervisor's own dependency.

**Rejected alternatives.**

*Fix the three issues separately.* Cheaper now, and it leaves the underlying rule
unstated — so the fourth instance arrives with the next transition-like event.

*Rely on the 30-second periodic reconciliation.* It already exists and did not
prevent any of this. A cadence is not a guarantee tied to an event, and the whole
point of a transition is that it tells you exactly when to look.

*Unmount everything on resume, unconditionally.* Simple, and defensible given the
drives-disappear-and-reappear posture of ADR-005. Rejected because it discards
working mounts that survived a sleep perfectly well, and the daily cost of that
lands on the one user this tool exists for.

---

## ADR-018 — A windowed application that lives in the tray, not a tray applet

**Status:** Accepted. Supersedes the "no main window" clause of
`docs/ARCHITECTURE.md` §2. Extends ADR-012 rather than replacing it.
ADR-019 supersedes the "not a management UI" clause for host definitions.

**Context.** The original design was a tray applet: no main window, a context
menu, and a status window popped on demand. That was a reasonable default for a
daemon — Bosun's real output is drive letters and Terminal profiles, and you
interact with it through Explorer and Windows Terminal, not through Bosun.

Two things pushed against it. ADR-012 loaded real weight onto the visible
surface — the tray icon must encode aggregate health at a glance, and every
degraded state must explain itself *causally* ("`P:` is not mounted — WinFsp is
not installed"), because a user who finds no drive letter will otherwise blame
Windows, the VPN, or the network. And `docs/OPERATIONS.md`'s entire triage story
is "read the transition log", which today means opening a file by hand. A context
menu is a poor host for a diagnostic table, and a popup window that only exists
while you are looking at it is a poor host for watching a resume happen.

**Decision.** Bosun is a normal windowed WPF application that happens to live in
the tray. Concretely:

1. **A real main window.** Taskbar button, Alt+Tab, resizable, remembers its size
   and position. Not a borderless popup anchored to the tray.
2. **Launch context decides visibility.** Started from `shell:startup` at login,
   Bosun starts to tray with **no window**. Started manually, it shows the window.
3. **Closing the window does not exit.** It hides to tray.
   `ShutdownMode=OnExplicitShutdown` stays. Exit is deliberate — tray menu, or
   the window's own explicit Exit.
4. **Taskbar presence only while the window is shown.** A hidden window is not an
   Alt+Tab entry.
5. **The tray icon keeps every obligation ADR-012 gave it.** It is still the
   only always-on surface, because the window is closed most of the time. Nothing
   in Decision 3 of ADR-012 is relaxed.
6. **One instance, enforced** (`bs-2wa`). A second launch shows the running
   instance's window and exits.

**Reasoning.**

*Why rule 2 is not negotiable.* ADR-012 already made this argument in the
opposite direction and it applies unchanged: *"Bosun launches from
`shell:startup`. At login the user is walking away, windows are fighting for
focus."* A windowed app that presents its window every login is precisely the
irritant that trains people to dismiss Bosun reflexively — which would destroy
the signal ADR-012's whole degradation contract depends on. The window is for
when you *asked* for it.

*Why a window at all, given the tool is invisible by design.* Because there are
exactly two moments when you need to look at Bosun, and both were underserved.
When something breaks, you want a table you can read and a transition log you can
scroll — not a balloon that has already gone. And on first run, ADR-012 *already*
specified a window shown actively; that was a special case bolted onto an app
that otherwise had no windows. Making the window first-class removes the special
case rather than adding one.

*Why one instance becomes load-bearing now.* Under the tray-only design the only
launch was autostart, once per login. Once there is a window, "is it running? let
me double-click it" is the obvious user action, and it is the action that starts a
second supervisor racing the first for the same drive letters. The guard is not
polish; it is what makes rule 1 safe. See `bs-2wa`.

*Why not a full management UI.* `CLAUDE.md` §5 stands: no settings UI for what
`hosts.toml` already covers. The window is for *seeing*, not configuring. Host
tiers, drives, colours and probe intervals stay in the config file, which this
tool's one user is comfortable editing. The window's content is state and history
— what is mounted, why it is not, and what happened.

**Consequences.**

- `ARCHITECTURE.md` §2's "A WPF application with no main window" is wrong and is
  amended. The process model is otherwise unchanged: one process, in the user's
  interactive session, `rclone rcd` as a child (ADR-004 untouched).
- E9 grows: window chrome, show/hide/restore lifecycle, launch-context detection,
  and window-state persistence are now in scope alongside the tray icon and
  context menu.
- `bs-2wa` (single instance) becomes a prerequisite for shipping the window, not
  an independent nicety.
- The autostart registration in E10 must pass whatever flag rule 2 keys off, so
  "started by Windows" is distinguishable from "started by the user".
- Two surfaces can now trigger the same action (tray menu and window). Both post
  commands to the supervisor channel; neither mutates state directly. The
  existing E9 rule — *"actions post commands to the supervisor channel; UI never
  mutates state"* — is what keeps that from being a problem.

**Rejected alternatives.**

*Keep the tray applet.* Cheaper, and it is what the spec said. Rejected because
the diagnostic content ADR-012 requires does not fit a context menu, and because
the popup-only status window is unusable for the one thing it is most needed for
— watching state change during a resume.

*Show the window at every launch, including login.* Simpler rule, no launch-context
detection. Rejected on ADR-012's own reasoning about login-time focus stealing.

*A dashboard meant to be left open.* Considered and not chosen as a *goal* — the
window is built to be closed. Nothing here prevents leaving it open, and if that
turns out to be how it gets used, the content is the same either way.

**Amendment (`bs-ww9.3`): the launch-context flag.** The Consequences section above
says E10's autostart registration "must pass whatever flag rule 2 keys off" without
naming it — this records the answer, verified rather than left to be reinvented.

The flag is a command-line switch, `--autostart`, matched case-insensitively and
independent of position (`Bosun.UI.LaunchContextDetector.Detect`, tested in
`LaunchContextDetectorTests`). E10's `shell:startup` shortcut must point at
`Bosun.exe --autostart`; anything launched without that exact flag — a desktop
shortcut, `Bosun.exe` typed at a prompt, a debugger launch — is `LaunchContext.Manual`
and shows the window. A command-line switch was chosen over an environment variable
or a marker file because it is visible in the shortcut's own Target field (so the
autostart registration is self-documenting to anyone who inspects it) and needs no
process-wide state that could leak into a manual launch started from the same shell.

*Note (2026-12-23, documentation review; a fact, not a decision):* the autostart registration was built as a
value under the per-user registry `Run` key, not a `shell:startup` shortcut. It passes the same `--autostart`
flag. The reasons are in `RegistryAutostartStore`'s remarks; no ADR recorded the change until this note. Read
`shell:startup` in this ADR and in ADR-012 as "Windows starts Bosun at login".

**Amendment (`bs-e28`): the launch context also gates `session.autostart`.**
`hosts.<key>.session.autostart = true` opens a Windows Terminal tab for that host only
when Bosun starts with `--autostart` at Windows login (`LaunchContext.Autostart`). A
manual start, a watchdog restart and a user restart open nothing: a restart happens
mid-session, and a second set of tabs is a duplicate the user closes by hand. All
autostart hosts open as tabs of one `wt -w 0` call, once per process, after the Terminal
fragment write succeeds (skipped and logged if it failed). It does not wait for rclone or
a mount and does not react to config reloads. A `mode = "none"` host gets its tab:
autostart is a terminal-session axis, independent of mounting (ADR-008).


---

## ADR-019 — The window edits hosts; `hosts.toml` gets a single writer

**Status:** Accepted. Supersedes ADR-018's "not a management UI" clause and the
"no settings UI" sentence of `CLAUDE.md` §5 **for host definitions specifically**. Amended below;
the `bs-25g0` and `bs-coy8.3` amendments are proposed.

**Context.** ADR-018 drew the window's scope deliberately narrow: *"The window is
for seeing, not configuring. Host tiers, drives, colours and probe intervals stay
in the config file, which this tool's one user is comfortable editing."* That
rested on a premise about the user, and the user has said it is wrong: he wants to
add and edit hosts in the GUI, with sane defaults, and to import much of a host's
detail from an existing Bitvise/Tunnelier profile.

That is the maintainer overruling a scope decision about his own tool, which is
decisive. What follows is not whether, but the two things that are genuinely
hard about it.

**Decision.**

1. **The window can create, edit and delete hosts.** Fields it edits are the ones
   a host actually needs — key, display name, hostname, port, user, identity file,
   mount tier/drive/remote path, session options, probe intervals — with defaults
   pre-filled so a new host is a few fields, not a blank form.
2. **Bosun becomes the sole writer of `hosts.toml`.** Edits are written by Bosun,
   atomically (temp file + replace), and the file remains fully hand-editable when
   Bosun is not running.
3. **Validation runs before a write, not after.** The existing `ConfigValidator`
   is the same gate the file path already uses, so the window cannot produce a
   config the loader would reject.
4. **Import from a Bitvise/Tunnelier profile pre-fills a form; it never writes a
   host directly.** The user confirms before anything is saved.
5. **Import never supplies key material.** See below.

**Reasoning.**

*Why a single writer, and why this is the real risk.* Two writers to one file is
exactly the failure ADR-006 refused to accept for Windows Terminal's
`settings.json` — *"Terminal rewrites it whenever the user changes anything in its
settings UI. Two writers means clobbering."* Bosun already **watches**
`hosts.toml` and reloads on change (E2). Adding a GUI writer creates the same
hazard against ourselves: the user edits the file in an editor while the window
holds older values, then saves from the window and silently reverts them. Making
Bosun the writer, writing atomically, and reloading from what actually landed
keeps one authority at a time. Hand-editing stays supported because it is how the
file is documented and how a broken install gets repaired.

*Why validation moves in front of the write.* A GUI that can save an invalid
config turns a startup-time error into an error the user caused and cannot see.
`ConfigValidator` already enforces the invariants that matter — drive letters in
`[D-Z]`, `vfs_cache_mode` no weaker than `writes` (I6), `network_mode` true (I7),
identity file exists, no duplicate drives or display names. Running it before the
write means the window refuses to save rather than saving something the loader
will reject on next start.

*Why import cannot supply the key, which is the one thing users will expect it
to.* Bitvise keeps keypairs in its own store (`HKCU\Software\Bitvise\Keypairs`),
not as files on disk, and a profile's key material is inside its proprietary
blob. Bosun requires `identity_file` to be a path that **exists** (Invariant I10,
key-based auth only), because that is what `ssh` itself will read. So an imported
host arrives with everything except a key, and the form must say so plainly rather
than leaving a field mysteriously empty. Exporting a key from Bitvise is a
deliberate act in Bitvise's own key manager and is not Bosun's job to automate.

*What the profile format actually is.* Length-prefixed big-endian records, version
tagged in the header (`Tunnelier 9.51`), undocumented. It is not parsed
completely and should not be: the import extracts the fields it can identify
confidently — hostname, username, port — and leaves the rest. Verified across
profiles written by three different versions (7.16, 9.17, 9.51). A partial,
honest extraction that pre-fills three fields is worth far more than a brittle
full parse that breaks on the next Bitvise release.

**Consequences.**

- `IHostConfigStore` grows a write path. It currently only loads and watches.
- The window's own reload must not fight the file watcher: a write Bosun made
  should not be re-processed as an external change.
- `CLAUDE.md` §5's "no settings UI for options the configuration file already
  covers" now has a stated exception for host definitions. It still holds for
  *global* tuning — probe timeouts, backoff ladders, the rc port — which stay
  file-only, because those are set once and never touched.
- Deleting a host that is currently `Mounted` has to drain it first; it cannot
  simply vanish from the config while a drive letter is live.

**Rejected alternatives.**

*Keep the window read-only.* What ADR-018 said. Rejected because the premise it
rested on — that the user prefers editing TOML — turned out to be false, and a
premise about the user is the user's to correct.

*Let the window edit a copy and ask the user to merge.* Avoids the two-writer
problem by refusing to solve it. Rejected as busywork.

*Parse the Bitvise profile format completely.* Attractive, and it would recover
port forwarding and SFTP settings too. Rejected for now: undocumented, version
tagged, and the marginal fields are ones Bosun has no model for anyway.

**Amendment (2026-12-22, `bs-25g0`, proposed): the import no longer reads a port.** The "*What the profile
format actually is*" paragraph above lists the port among the fields the import extracts. It was the one of
the three that was never verified against real profiles: the parser took the four bytes after the username
as the port when they were between 1 and 65535, but in a format of length-prefixed strings those bytes can
be the next string's length. A wrong port that looks deliberate is worse than the default, so the import now
extracts hostname and username only and leaves the port at 22, and the form's import notice tells the user
to check the port against their Bitvise profile. If a later look at real profiles identifies where the port
is stored, reading it can be added back with a test built from that layout.


**Amendment (`bs-kj5`): the editor will not write over a file that failed to reload.**
Every write is built from `IHostConfigStore.Current`, which after a failed reload of a
hand-edited `hosts.toml` is the previous *good* config. Saving then rewrote the whole file
from that older model and the hand edit was gone, with no backup and no sign that Bosun
had ever refused it (`ConfigReloadFailed` had no subscriber). Decided by the maintainer
(option A): while the file on disk failed its last reload, `SaveHostAsync` and
`DeleteHostAsync` refuse, write nothing and create no `.bak`, and return a failure that
names the errors and says to fix the file and save again. The host editor already shows a
write failure's `Error`. Bosun also logs the errors and reports the Degraded
`config.reload-failed` health issue, which stays until a later reload succeeds.

- The store records the last reload failure (set before `ConfigReloadFailed` is raised,
  cleared by any successful reload or by Bosun's own write). It is exposed to the writer
  through the concrete `HostConfigStore`, not `IHostConfigStore`, for the same reason
  `AdoptSelfWrite` is: the interface has many fakes.
- **Stale state.** A hand edit saved a moment before a host-editor save has not been
  reloaded yet (debounce, read retries), so `Current` and the recorded failure both still
  describe the file before the edit. The store therefore tracks "a change notification was
  seen whose reload has no outcome yet", and the writer waits for that outcome before it
  reads `Current`. The wait is bounded by the store's own timers and released on dispose;
  it costs a second save made within the debounce window of Bosun's own previous write a
  short wait for the watcher's echo to be recognised.
- **Not covered.** An edit that another program saves in the instants between that check
  and the writer's atomic rename is still overwritten. That is the window of any
  read-modify-write on a shared file; closing it would need a lock the user's editor would
  have to honour.
- Every `ConfigReloadFailureReason` blocks writes, including `ReadFailed` (a file that
  stayed empty or locked): the store cannot say the file is safe to replace.
- The banner offers no repair buttons for this issue: restarting Bosun onto a `hosts.toml`
  that does not load only turns it into `startup.config-invalid`.

**Amendment (`bs-0vp`): the editor will not write over settings Bosun does not recognise.**
Tomlyn binds a file into the raw model and ignores any table or key the model does not map,
so a misspelt key or a table from a newer Bosun loaded without a word, and the next
host-editor save regenerated the whole file from the model and deleted it. Decided by the
maintainer (option B, 2026-12-04): an unknown table or key is **accepted with a warning, not
rejected**, and saves are refused while the loaded file has any.

- On every load (startup and reload) `UnknownConfigKeyFinder` walks Tomlyn's syntax tree
  against a schema it builds by reflection from the `TomlPropertyName` attributes of the raw
  model, so there is no second list of keys to keep in step. Each unknown table or key is
  reported with its dotted path and 1-based line (`hosts.nas.mount.drve (line 14)`); an
  unknown table is reported once, as the table. The segment under `[hosts]` is the user's
  host key and is never unknown.
- The store exposes them as `HostConfigStore.UnknownKeys` (and as a default member of
  `IHostConfigStore`, so the interface's many fakes are untouched). They are replaced
  together with `Current`, kept through a failed reload (the store still serves the earlier
  file), and emptied by Bosun's own write.
- The writer reads them in the same settled step as the reload-failure check
  (`WaitForSettledStateAsync`), so a save racing a hand edit that adds a key waits for the
  outcome and then refuses. A failed reload is reported in preference: the file is then not
  what `Current` was built from. The refusal writes nothing and makes no `.bak`.
- Each load with unknown keys logs one warning listing them all, and shows the Degraded
  `config.unknown-keys` health issue (`ConfigReloadHealthReporter`) until a load with none.
  No repair buttons: the fix is editing the file.

**Amendment (2026-12-23, `bs-t1u3`, `bs-06jr`, proposed): a setting Bosun used to have is ignored, not
unknown.** A proposed engineering decision, not one the maintainer has made. `global.start_with_windows` and
`hosts.<key>.probe.deep_probe` were read and written back and nothing acted on them, so they are removed
from the model, the writer, the first-run template and the host form. The deep probe itself does not change:
it always ran, whatever `deep_probe` said, and still does (Invariant I1, ADR-016). `[probe]` and its
`interval_seconds` stay required (ADR-011); `deep_probe` no longer is.

Bosun itself had written both lines into every file it saved. Under the rule above each of those files
would then have shown the `config.unknown-keys` issue and refused every save until its owner deleted the
lines by hand. So the raw model names the two keys as retired (`RetiredTomlKey` on the class of their
table), and `UnknownConfigKeyFinder` does not report them there, whatever their value or TOML type. The
parser never binds them, so a value of the wrong type, once a config error, is now ignored too. The next
save from the host editor leaves the lines out; that loses nothing, because they had no effect. In any
other table, or spelt differently, they are still unknown keys. One cost: an earlier Bosun requires
`deep_probe`, so it refuses a file this version has saved until the line is added back.

**Amendment (`bs-425x`): the watcher sees renames, and the writer checks the disk and keeps one backup.**
The two protections above (`bs-kj5`, `bs-0vp`) work only if the watcher fires. It did not for the
commonest way of saving a file, writing a temp file and renaming it over the original: the watcher's
`NotifyFilter` lacked `NotifyFilters.FileName`, so a rename or replace over `hosts.toml` raised no event
(0 of 10 observed, 10 of 10 with the flag). An outside edit was then never loaded, and the next host-editor
save rebuilt the file from the stale model and erased it. Bosun's own saves are renames too, so the
one-shot "pending self-write text" was never consumed, and a later in-place edit followed by an undo back
to that text was taken for Bosun's echo and ignored. Decision: keep one `hosts.toml.bak` beside the file,
holding the previous content, replaced on each save.

- **Watcher.** `FileName` is added, and `Deleted` is reported (a rename away or a delete is also "go
  check"). The filter is the file's exact name, so the writer's temp files and `hosts.toml.bak` raise
  nothing.
- **Echo suppression is a comparison with what is loaded, not a one-shot arming.** The store keeps the
  exact text `Current` was built from. A reload that reads that text finds nothing new and is skipped,
  however many events one save raised and even if it raised none. Undoing an edit back to text Bosun wrote
  is therefore a change like any other. One consequence: a save from an editor that leaves the content
  identical no longer raises `ConfigChanged`. If the file failed its last reload and now reads as the
  loaded text again, the failure is cleared and `ConfigChanged` is raised once, because that is how the
  health issue and the host editor learn it is over.
- **Disk check.** `HostConfigWriter` compares the file on disk with the loaded text once it has
  settled (after the pending-reload wait of `bs-kj5`) and again just before it replaces the file, because
  validating, serialising and flushing take time. A difference, whether changed, missing or unreadable,
  refuses the save or delete: nothing is written, no `.bak`. A missing file is not re-created from the
  model, since that would undo a deliberate delete. The store also starts a reload when it finds a
  difference, so the retry is judged against the file as it now is. The configuration the write is
  built from and the text it was loaded from are one snapshot taken under the store's lock, and the
  last look compares the disk with that text, not with whatever the store holds by then: an outside
  edit that lands and is reloaded while the write is being validated and flushed refuses the save,
  and the edit stays on disk. The refusal comes after the failed
  reload refusal and before the unknown-keys one, because unknown keys describe the loaded text, which is
  then not the file's. This closes every writer path (`SaveHostAsync`, `DeleteHostAsync`); there is no
  other writer. **The look is repeated before every attempt at the replace**, not just once: the replace
  is retried for up to about 385 ms (`bs-8e6`), and an edit saved during that time, or a second save
  that finished while the first waited, must not be overwritten. What it still cannot close is the
  interval between the last look and the rename inside `ReplaceFile`, which is one system call; whatever
  lands in it is in `hosts.toml.bak`, not lost.
- **A momentarily unreadable file is retried.** An exclusive hold of a few milliseconds (antivirus, the
  indexer, `bs-8e6`) at the first look or at a look before a replace attempt costs an attempt within the
  same delays, and refuses only when they are used up; a changed or missing file refuses at once. No
  reload is started for an unreadable file.
- **A recorded failure is looked at again when a save asks.** A reload failure stays recorded until a
  later reload supersedes it, and closing a file that was locked, or fixing a bad edit with a program
  that raises no event, tells the store nothing. A save therefore reads the file again: if it reads as
  it did when it failed (or is still unreadable), the same recorded failure refuses the save; if it
  reads differently it is judged at once, on the saving thread, as a reload would judge it.
- **A reload never publishes over something newer than what it read.** The store counts its
  publications. A reload that read the file before a save replaced it finds the count changed and reads
  again, instead of putting the pre-save configuration back in memory. A reload superseded by a newer
  change notification leaves the timer and the in-flight flag to that notification.
- **One backup, made by the replace itself.** The temp file replaces `hosts.toml` with
  `File.Replace(temp, hosts.toml, hosts.toml.bak)`, so the old file *becomes* the backup. It holds the
  file as it was before the latest *successful* save, which matters because a save regenerates the whole
  file and drops hand-written comments (confirmed); a save that fails leaves the earlier backup alone.
  An earlier version copied the file to the backup and then renamed over the original; an edit landing
  between the two was in neither file. Replace and Move were compared on this machine: Replace failed
  with the old `hosts.toml`, the old `.bak` and the temp file all intact when the target was open without
  delete-sharing, when it was read-only, and when `.bak` was locked, read-only or a directory; it
  succeeded when the target was open with delete-sharing, and it keeps the target's attributes on the new
  file. Its costs: a moment (two renames) in which `hosts.toml` does not exist, and Windows' documented
  `ERROR_UNABLE_TO_MOVE_REPLACEMENT_2` case, in which the original is left only under the backup name; the
  writer renames it back when the backup is exactly the text the save was built from (not reproduced
  here, so untested). **A crash between the two renames** leaves no `hosts.toml`, the user's file as
  `.bak` and the new text in `.hosts.toml.tmp-*`; so a failure leaves the old file in place, but a crash
  does not. The startup bootstrapper treats exactly that signature (no `hosts.toml`, a `.bak` and a leftover
  temp file) as an interrupted save: it renames the backup back, logs a warning and writes no template
  (if the rename fails it throws, naming the backup, and startup reports an unreadable configuration). A
  missing file with no leftover temp file is a deliberate delete and gets the template as before. Leftover
  temp files are removed at startup once `hosts.toml` is in place, so the signature cannot go stale; this
  runs before the store and writer exist and under the single-instance guard, so no running save owns one. `File.Move` with overwrite, which `bs-8e6` chose, has neither cost but cannot make
  the backup. **If the replace cannot keep a backup the save is refused**, with nothing written:
  the backup is the recovery path for the file that is the only record of what the user asked for, and
  skipping it silently would remove that protection when something is wrong with the disk. A read-only
  `hosts.toml` is refused up front with a message saying so; Bosun does not clear the attribute. The
  temp file is removed on every path. `.bak` and the temp-file pattern are gitignored beside
  `hosts.toml` (they hold the same hostnames and key paths).
- **Flush.** The temp file is flushed to disk (`FlushFileBuffers`) before the rename; the rename could
  otherwise reach the disk before the data and a power loss could leave an empty file.

**Amendment (`bs-coy8`, 2026-12-22): import from other tools; a key path may be filled in, key material never.**
*The maintainer chose the sources, having been told that a key file's path would be filled in, and chose to leave Termius
out. The rules below are the engineering decisions that follow.* Decision 4 (import pre-fills a form,
the user saves) extends from Bitvise to five more sources: the OpenSSH client config (`~/.ssh/config`),
FileZilla's `sitemanager.xml`, PuTTY's and WinSCP's saved sessions (registry, and `WinSCP.ini` for WinSCP)
and the sftp remotes of `rclone.conf`. They share one result shape (`ImportedConnection`) and the same
rules.

- **Decision 5 is read as "no key material", not "no key path".** Bitvise keeps its keys inside its own
  store, so nothing could be filled in. The other tools name a key *file*; filling that path in is not
  supplying key material. `identity_file` must still exist when the host is saved (I10) and goes through
  `ConfigValidator` like any typed value; an importer applies the same host, user, port and key-path rules
  first, so what reaches the form is valid or absent. A PuTTY `.ppk` path is returned with a marker that it
  needs converting to OpenSSH format, because neither `ssh` nor rclone reads `.ppk`; the conversion is a
  separate step (`bs-coy8.2`).
- **Saved passwords and passphrases are never read.** Importers keep only the fields they name (the
  registry seam can only read named values; ini and XML readers skip every other line or element
  unread). A password in a result, log line or exception text is a bug.
- **Read-only, bounded, untrusted.** Nothing is written to another tool's store. Files have a size limit,
  XML is parsed with DTDs prohibited and no external resolver, and a malformed or encrypted source is a
  failure result, not an exception. Values from the files are checked before use and shown with control
  characters removed.
- **Converting a `.ppk` writes a second copy of a private key.** The maintainer asked for automatic conversion
  (`bs-coy8.2`). This is the one exception to "import never supplies key material", and only for a key file the user already
  has. A key without a passphrase is converted in Bosun's own code: .NET has the cryptography it needs, and no Windows tool
  was found that converts without a window. The file's integrity check and the match between its private and public halves
  are verified first. The copy is a new file, never an overwrite, readable only by the current Windows user from the moment
  it exists; the `.ppk` is not changed. Bosun does not delete the copy later: the host needs it, and it is the user's file.
  It must not be written to a drive a host mounts, which would send it to that server. A passphrase-protected key is
  recognised and refused for now. The maintainer chose to convert those keeping the passphrase and to mount through the SSH
  agent, once a test shows that rclone can sign in that way (`bs-coy8.4` to `.6`).
- **`ssh -G` can run commands.** For the OpenSSH config, Bosun lists concrete `Host` names itself (following
  `Include`) and asks `ssh -G` what one chosen name means, so ssh's own matching rules apply and are not
  copied. `-G` evaluates `Match` blocks, and a `Match exec` block runs its command (seen with
  OpenSSH_for_Windows 9.5p2 on a made-up config), so only the entry the user picked is resolved. ADR-013 already allows Bosun to
  read `~/.ssh/config`; running ssh is the new part.
- **A jump host is not carried over.** An entry using `ProxyJump` or `ProxyCommand` (or a PuTTY or WinSCP
  proxy or tunnel) gets a notice: rclone's mount does not read ssh config, so it would not go through the
  jump host.

**Amendment (`bs-coy8.3`, 2026-12-22): the import window. Proposed engineering decisions, not decisions the maintainer has made.**
The window has one **Import...** button, in place of "Import from Bitvise...", for the six sources above (Bitvise's
file-picker flow is now one source among them). These are the rules the code follows where the amendment above
left room, for the maintainer to confirm or change.

- **Nothing is read until the user picks a source, and a source is read from its standard place:**
  `%USERPROFILE%\.ssh\config`; `%APPDATA%\FileZilla\sitemanager.xml`; PuTTY's registry key; for WinSCP the registry key, and
  `%APPDATA%\WinSCP.ini` when the registry has no saved sites; the rclone file named by Bosun's `rclone_config_path`. FileZilla,
  WinSCP (the `.ini`) and rclone also take a file the user chooses; Bitvise always does. A source that is not there is
  reported with the place that was looked in, not as an empty list.
- **One connection at a time, and an unusable one is shown but cannot be picked.** A connection whose host (any case), user and
  port already match a configured host is marked in the list and noted in the form, never blocked.
- **`ssh -G` runs after the pick, for the picked name only** (refining the `ssh -G` rule above): choosing the OpenSSH source
  lists names without running ssh. A name ssh would read as an option or a URL is listed and cannot be picked. When the
  resolved user equals the current Windows account name, which is what ssh reports when the config sets none, the form's notice
  says it may be a guess; the value stays filled in.
- **A `.ppk` conversion is offered, never silent, and needs two answers**: yes to a plain-language explanation (a new copy
  in OpenSSH format, no passphrase, readable only by this Windows account, the `.ppk` unchanged), then a save dialog whose default
  is `PpkDestination`'s suggestion. On refusal, a cancelled dialog, a failure, or a passphrase-protected key (recognised before
  anything is asked, and said to be protected, not convertible yet, and unable to mount a drive today), the key file field stays
  empty and the form's notice says why. If the host is then not saved, the user is told where the new key file is.
- **Where a key may be read from or written to** is `KeyLocationPolicy`, enforced in code and not only in the dialog: not a UNC or
  device path, not a network drive, not a drive letter a configured host mounts (`ConfigValidator`'s own
  `identity-file-on-mounted-drive` test, shared rather than copied), and for a destination also a full path that `identity_file`
  can hold (`ConfigValidator`'s character rule) with nothing already there. The suggestion is beside the `.ppk` unless that place
  breaks a rule or is the user's `~/.ssh`, then `%LOCALAPPDATA%\Bosun\keys`, created only after the user agrees. A `.ppk` on such a
  place is not opened at all. The user may still choose `~/.ssh` in the dialog.
- **The form is prefilled, not saved.** The import controller holds no `IHostConfigWriter`. The remote folder fills only the
  `remote_path` field; the tier stays `on-demand`, as for any new host. The short name is derived from the entry's label
  (`ShortNameDeriver`, formerly the Bitvise-only `BitviseShortNameDeriver`).
- **The window reads off the UI thread, blocks a second action while one runs, cancels the read when closed, and is held open only
  while a converted key is being written** (so the user is always told where the file went).


---

## ADR-020 — Bosun detects and repairs its own failures

**Status:** Accepted (2026-10-01). Amended below; the `bs-qdry` amendment is proposed.

**Context.** On 2026-09-28 a drain's `mount/unmount` call timed out. `HttpClient`
reports a timeout as `TaskCanceledException`, which every rc catch site treated as
shutdown. The exception killed the supervisor's single channel loop, and the
orchestrator swallowed the loop's death as "normal shutdown". For 2.5 days no host
was probed, drained, or remounted, and nothing said so. On 2026-10-01 the frozen
instance was killed by Windows (AppHang). Its `rclone rcd` child survived, still
holding the rc port with the dead instance's credential. Every later launch got
HTTP 401 on `core/version` and showed the misleading "did not respond within 15s"
on every host (bs-x57, bs-772, bs-o5x).

The individual bugs are fixed in their own issues. This ADR covers the
maintainer's requirement that comes out of them: **failures of this class must be
caught and repaired by Bosun itself, or be fixable by the user in one click with
an accurate explanation. Fixing them must not need a coding agent.**

**Decision.**

1. **The rcd child is bound to Bosun's lifetime by the OS.** It runs inside a
   Win32 Job Object with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`. However Bosun dies
   (crash, AppHang kill, Task Manager), rclone dies with it.
2. **A stale rcd is killed automatically.** At startup, if the rc port is held by
   an `rclone.exe` whose command line is exactly Bosun's own
   (`rcd --rc-addr 127.0.0.1:<rclone_rc_port>` and Bosun's `--config` path) and
   which runs as the current user, Bosun kills it, logs that it did, and
   continues. Any drives it held go away with it. That is consistent with I2,
   and startup crash recovery plus a fresh probe (I1) remount them. Bosun never
   kills a port holder that does not match exactly. It reports that holder by
   PID and image path instead.
3. **A watchdog checks the supervisor loop.** It runs independently of the loop it
   watches. It compares the loop's liveness signal against a threshold that is
   comfortably above the longest single bounded rc action (the 60 s
   `mount/mount` timeout) and above the reconciliation cadence. When the loop has
   died or stalled, the watchdog logs at Error and recovers by **restarting the
   Bosun process**. The restart is rate-limited: at most 3 automatic restarts in
   any 1 hour. Past that limit it stops trying and leaves the health banner up,
   so a persistent fault cannot become a restart loop.
4. **Health is a first-class, visible state.** Bosun keeps one application-health
   model: rclone process status with its *real* cause, supervisor loop liveness,
   and the watchdog's last action. When health is not OK, the window shows a
   banner naming the specific cause, and the tray icon or tooltip reflects it.
   Per-host rows are not used to carry an application-wide fault.
5. **Repair actions, one click each:** *Restart rclone* (restart rcd, then
   reconcile every host from scratch, per the E3 brief), *Unmount all &
   re-probe*, and *Restart Bosun*.
6. **Diagnostics bundle.** *Copy diagnostics* writes one zip, under
   `%LOCALAPPDATA%\Bosun\diagnostics\`, and reveals it in Explorer. The zip
   contains recent logs, the health model, every host's state and last
   transition reason, the rclone processes and the rc port's owner, mapped drive
   letters, and the version and build. Secrets are excluded: no rc credential,
   and no key contents. *Amended (bs-1kt, bs-6bc, bs-egu):* the bundle does not need the
   mount supervisor or the rc client. They are read inside the sections that use them, so when
   either cannot be built (the case bs-4js surfaces) those sections read `unavailable: <reason>`
   and the log tail, config, health issues and a new `startup.json` (which holds
   `SupervisorFaultMessage`) are still written. It also holds `rclone-mounts.json` (`mount/listmounts`,
   asked only after `core/version` answers) and `%TEMP%\Bosun\bootstrap-failures.log` if present.
   A failure to write the bundle, and a bundle written with collection problems, are shown through
   the dispatched, window-owned prompt (the bs-3hx pattern), never an inline `MessageBox`.
   *Amended (bs-idzn; proposed engineering decision, for the maintainer to accept or change):* three things.
   (1) `summary.txt` says in plain words which personal details remain in the bundle (host names and
   addresses, user names, key file paths, mounted folders, drive letters, the `remote_sessions` identifiers,
   the Windows user name in paths, log and event text) and what was removed, so a person can decide whether
   to share the zip. The text is one table in `DiagnosticsPrivacyNotice`, and tests hold it to what the
   collectors write. (2) After a new bundle is written, only the newest 5 are kept in `diagnostics\`: Bosun
   deletes older ones whose whole name is one it writes (`bosun-diagnostics-yyyyMMdd-HHmmss[-n].zip`), as
   plain files directly in that folder, never a link or a folder, never the new one; a file it cannot delete
   is logged and skipped. Five is a fixed number, not a setting. (3) The redactor also covers Bearer tokens,
   `CF-Access-*` header values and the `CF_Authorization` cookie, JWTs, URL user-info with or without a
   password, and secret-named `name = value` and `"name": "value"` pairs, including inside TOML inline
   tables. Every pattern has a match timeout and all but one cannot backtrack; a line that times out is
   removed, not passed through.
7. **Application shutdown is bounded.** Exit completes within a fixed bound even
   when the supervisor is wedged. If the loop has died, pending
   `EnqueueAndWait` callers are failed rather than left waiting forever.

**Reasoning.**

*Why the process restart is the recovery and an in-process loop restart is not.*
A stalled loop may still be awaiting inside an action that holds per-host state.
Starting a second loop over the same state would break the one-consumer
guarantee the state machine relies on. A process restart is the "reconcile from
scratch" the E3 brief already requires after any rcd restart: the Job Object
ends the old rcd, the startup crash-recovery path adopts or clears leftover
mounts, and every host is probed before it is mounted (I1). It is the one
recovery whose correctness the existing design already proves.

*Why auto-kill a stale rcd and not ask.* The 2026-10-01 failure left every host
broken until a human found a PID. The exact-command-line, same-user match
identifies a process only Bosun would have launched. Leaving it alive helps no
one, because Bosun cannot authenticate to it.

**Consequences.**

- `RcloneProcessService` gains a Job Object and a port-holder check. The
  health-check fault message names the real cause (401 from another process,
  port held, child exited with code N) (bs-o5x).
- `MountSupervisor` exposes `IsLoopRunning` / `LastLoopActivityUtc` (bs-x57). The
  watchdog depends on these, not on log scraping.
- The single-instance mechanism must allow a self-restart handoff: the new
  instance waits for the old one to exit.

**Rejected alternatives.**

*Restart only the loop in-process.* Rejected for the reason above.

*Notify only, never auto-recover.* Rejected. The incident ran 2.5 days because
nothing acted, and the maintainer asked for the opposite.

*Unlimited automatic restarts.* Rejected. A deterministic startup fault would
turn into a restart storm that hides the banner.

**Amendment (`bs-6to`): how Decisions 3 and 7 were built.** Choices the decision text
left open, recorded so they are not relitigated:

- *Threshold: 3 minutes.* The loop stamps its liveness at every action boundary and when
  every rc call or probe returns, so the longest honest silence is one call: 60 s for
  `mount/mount`. 3 minutes is 3x that and 6x the 30 s reconciliation tick. Dead and
  stalled loops are judged the same way, from the last stamp, so a dead loop is acted on
  after the same threshold, not sooner. Checked every 15 s.
- *Waking from sleep is not a stall.* A gap between two watchdog checks of more than
  4 intervals means the machine slept; the watchdog then measures silence from the wake,
  not from the loop's stamp from before the sleep.
- *The restart limit survives the restart.* History is a small JSON file
  (`%LOCALAPPDATA%\Bosun\watchdog-restarts.json`, beside `hosts.toml`) written before the
  restart is requested. If it cannot be written, the watchdog does not restart and says
  so. A launch that fails still counts against the limit.
- *Handoff.* The old instance launches the new one with `--restarted-by-watchdog <pid>`
  first, then exits. The new instance waits up to 30 s for that pid to exit before it
  tries the single-instance mutex. If the old process outlives the wait nothing is killed:
  the mutex decides, and the overrun is recorded.
- *Bounded exit: 15 s.* A deadline timer is armed when exit begins (a watchdog restart
  arms it too). If shutdown has not finished, it logs at Error and calls
  `Environment.Exit`, with a 5 s backstop thread that terminates the process outright if
  `Exit` itself blocks. 30 s for the handoff wait is twice that.
- *Pending supervisor commands fail, they do not wait.* When the loop exits for any
  reason, every command waiting on it fails with `SupervisorStoppedException`, and later
  commands fail at once. A caller's cancellation token now releases its wait.

**Amendment (`bs-aoz`): how Decision 5 (the repair actions) was built, and two follow-ups from
`bs-6to`.** Choices the decision text left open:

- *"Unmount all & re-probe" is a repair, so it does not park (ADR-015).* A user unmount parks a
  host because it says "keep this down". A repair says "drop everything and start clean". The
  supervisor therefore has a separate command, `IMountSupervisor.RepairAllAsync`, whose drain
  cause (`DrainCause.Repair`) re-enables the host exactly as an automatic drain does and never
  sets `UserParked`. A persistent host remounts only through `Disabled -> Probing -> Ready ->
  Mounting`, so it is probed (shallow, then deep) after the unmount and before the remount
  (Invariant I1). An on-demand host rests in `Ready` and stays unmounted. The repair issues its
  first drain attempt for every mounted host before it re-enables anything. After that, each host
  comes back on its own as soon as rclone confirms *its* unmount. A host whose unmount rclone does
  not confirm stays `Draining` (retrying) rather than reaching `Disabled`, and it does **not** hold
  back the others. (An earlier wording of this paragraph said all drains complete before any host
  is re-enabled. Read literally, one wedged drive would then keep every host down for good; the
  independent bs-aoz tests caught the contradiction, and this is the intended behaviour.) Every
  other enabled host is re-probed at once with its backoff
  reset; one waiting out a failed-mount pacing timer gets a fresh attempt from the first rung.
  The command is refused while suspended (Invariant I8).
- *A repair does not un-park either.* A host the user unmounted earlier is not mounted, so there
  is nothing to drain, and it stays parked (still probed). ADR-015's amendment says only an
  explicit action on that host clears a park; a repair click for another problem is not one.
  The alternative, remounting everything the repair touches, would bring back a drive the user
  took down on purpose to run a backup, with nothing on screen to say why.
- *"Restart rclone" adds one public method, `RcloneProcessService.RestartAsync`, and no second
  launch path.* It stops the supervise loop (so the loop does not read the kill as a crash), kills
  the old rcd and waits for it to exit, then calls the same `AttemptStartAsync` the first start
  and every crash restart use. The port guard, Job Object and fault messages all apply. The
  status goes to `Starting` before the old process is touched, which closes the mounting gate.
  The supervisor learns that rcd's mounts are gone from the `Healthy` transition that
  `StartupOrchestrator` already turns into `OnRcloneRestartedAsync` (reconcile against
  `mount/listmounts`). Nothing assumes it.
- *Restart Bosun reuses `IAppRestarter` with a `RestartKind`.* A manual restart launches the
  replacement with `--restarted-by-user <pid>` (the watchdog's flag is `--restarted-by-watchdog`),
  and drops `--autostart` so the window shows. It is never recorded in the watchdog's restart
  history: the repair command has no reference to that store, so it cannot be. A manual restart
  neither counts against the 3-per-hour limit nor is blocked by it.
- *A watchdog restart starts hidden.* `--restarted-by-watchdog` is a `LaunchContext` of its own
  that does not show the window, whether or not `--autostart` was present. The user's restart
  shows it.
- *The "Bosun restarted itself" notice (`watchdog.restarted`, Degraded).* The old instance writes
  the reason into the restart-history file in the same write that counts the restart
  (`Last: { At, Reason }`); the new instance reads it. The restarts list is unchanged, so an old
  file loads (no reason) and an old build reading a new file still enforces the limit. A record
  older than 10 minutes belongs to an earlier restart and is not used. The notice then says the
  reason was not recorded. It clears on Dismiss or 24 hours after it appears.
- *Where the buttons are and in what order.* The tray has a "Repair" submenu and the banner has
  the same actions, both through `HostActionDispatcher.Repair`. All three repairs are always
  offered while the banner is up. `rclone.*` issues lead with Restart rclone; every other issue
  leads with Restart Bosun; the restart notice leads with Dismiss.
- *Confirmation.* A modal dialog behind `IRepairPrompt`. Unmount all and Restart rclone ask only
  when a drive is mounted. Restart Bosun always asks. *Amended (bs-3hx):* it was first a plain
  `MessageBox` shown inline from the tray menu's `Click`, with no owner. On the real machine it
  flashed and closed without a click and the repair was skipped: `Click` is raised after the menu
  has started to close, an owner-less `MessageBox` takes the thread's active window (the menu's own
  popup), and WPF reports a message box destroyed without an answer as "No". It is now queued on
  the dispatcher at Background priority, owned by the main window (shown and activated first), and
  is a small code-built window so that No and "closed with no answer" are different results. The
  log says "declined" only for No, and "not confirmed" otherwise.
- *A stuck Unmount all does not lock out Restart Bosun.* Each repair has its own in-flight guard,
  and Unmount all gives up after 90 s and says so. *(Amended 2026-12-22, `bs-745r`: the limit follows the hosts and the real timeouts, see ADR-012 Amendment 3 item 5.)*

### Amendment (2026-11-09, bs-u68d): an rcd that stops answering is restarted

*Context.* `RcloneProcessService` restarted rcd only when the process exited. An rcd that stays alive
but stops answering rc calls (one cause was found by the 2026-11-09 review: its output pipes were
never read, fixed in bs-0lq) left every mount wedged, and nothing recovered it.

*Decided by the maintainer:* while rcd is Healthy, Bosun checks every 30 s that it still answers. After
3 failed checks in a row it restarts rcd automatically. A restart drops every mount; the mounts of a
hung rcd are usually wedged already, and the restart ends in the same reconcile-from-scratch as a
crash restart (I1 still holds: nothing remounts without a fresh probe).

- *The call is `rc/noopauth`*, not `core/version`. Both are answered without the mount lock
  (`mountMu`, see the bs-6lu amendment), so a busy rcd in a long `mount/mount` still answers: in
  rclone v1.75.0 the rc server runs each request on its own goroutine with no shared queue
  (`fs/rc/rcserver/rcserver.go`, `fs/rc/jobs/job.go`). `core/version` also reads the Windows version
  from the registry on every call, which a liveness check does not need. `rc/noopauth` needs the rc
  credential, so it also confirms the process answering is still Bosun's own. Read from rclone's
  source, not measured.
- *Each check has a 10 s timeout.* Only failures in a row count; one success resets the count.
- *The restart uses the crash-restart path.* The check marks rcd Faulted with a fault kind of its own,
  so the health banner names the cause, kills the process and confirms its exit, and the supervise
  loop starts a new one, so the port guard, the Job Object and the Healthy transition that triggers
  the reconcile all apply. It is not a second restart mechanism.
- *Sleep does not count.* No check runs while a suspend is pending or the machine is asleep, and the
  count starts again from zero at resume, so a check that straddles a sleep cannot cause a restart.
- *It is not rate-limited separately.* Each restart is a full start attempt, and a new rcd must answer
  before the checks resume.

*Not changed:* the watchdog (Decision 3), which restarts Bosun when the supervisor loop stalls, and
the manual Restart rclone repair (Decision 5).

### Amendment (2026-12-04, bs-7nc): a drain that stays stuck gets one rclone restart

*Context.* A drain whose `mount/unmount` never confirms escalated once (a second, identical unmount) and
then retried every 5 s forever (ARCHITECTURE §4 rule 4). The two liveness checks above do not see the
failure that causes it: an rcd stuck holding its mount lock still answers `rc/noopauth` (that call does
not take the lock), and the supervisor loop is busy, not stalled, so the watchdog stays quiet. Nothing
restarted it, the channel spent most of its time inside hung `mount/unmount` calls, and the window said
only "unmounting...". The 2026-12-04 re-check (troubleshooter) found this; no live occurrence is known.

*Decided by the maintainer (option A):* once a drain has escalated and is **still unconfirmed 2 minutes
later**, Bosun requests **one** rclone restart itself and raises a health issue. `Draining -> Disabled`
still happens only when `mount/listmounts` confirms the drive gone; the restart is a way to make that
true, not a way around it.

- *Counted from the escalation* (`StuckDrainRestartAfter`, a constant, not a config key), not from the start
  of the drain. A suspend resets the count at the resume: the hours the machine slept are not time an unmount
  was stuck. No request is made while a suspend is pending or in force (I8).
- *The restart path is the Repair menu's:* `IRcloneProcessRestarter.RestartAsync`, so the port guard, the Job
  Object and the Healthy transition that reconciles every host all apply. It is **fired off the supervisor
  channel and never awaited there**: a finished restart ends in `OnRcloneRestartedAsync`, which waits for
  the channel, so awaiting the restart from inside a channel step would deadlock. The task logs its own
  failure. The supervisor marks the restart as a repair first (as the Repair menu does), so the mounts it
  drops are not reported as unexpected unmounts.
- *One restart per drain episode.* A restart serves every drain under way when it is requested, so two stuck
  hosts cost one. A drain still unconfirmed after it is **not** restarted again: it keeps its 5-second retries
  and its health issue, and a person acts.
- *And one per 10 minutes, for the whole supervisor* (`StuckDrainRestartMinInterval`). Only automatic restarts
  count: a manual Restart rclone neither starts the ten minutes nor is held back by them. A restart drops every
  mount, so an rcd that wedges again right after one must not be restarted in a loop. A drain held back by
  this keeps its issue and its retries, and gets its restart when the limit lapses if it is still stuck.
- *The health issue* is `mount.drain-stuck`, **Degraded**: Bosun still runs and the other hosts are still
  supervised (Faulted is for "cannot do its core job": rclone not running, the loop dead), and the automatic
  repair is already under way. It names the drive and host, and says whether the restart has been spent. It
  clears when the drain confirms. The banner leads with **Restart rclone** for it.
- *No state or transition is added*, and Invariants I1 and I2 are unaffected: the restart drops mounts, and
  nothing remounts without a fresh probe.

*Not changed:* the `rc/noopauth` liveness check, the watchdog, and the manual Restart rclone repair.

### Amendment (2026-12-06, bs-92d): rclone's mount calls stuck with no drain under way

*Context.* The bs-7nc amendment covers a drain that stays stuck. It leaves a gap found while reading the code
for bs-92d (an inference from the bs-mua and bs-5ga analysis; not reproduced). `rclone rcd` runs every
`mount/*` call under one mutex (`bs-6lu`), and `core/version`, `rc/noopauth` and `vfs/*` do not take it. A
handler that hangs holding it therefore leaves both liveness checks and every mounted drive working, while
each `mount/listmounts` waits behind it. If no host is draining, bs-7nc has nothing to fire on. This can
happen when the reconciliation's own orphan `mount/unmount` hangs, or when rcd keeps the lock after Bosun
abandoned a call at its timeout (the handlers ignore their context). The reconciliation's `mount/listmounts`
then times out on every tick (10 s each), and the only trace was the repeating-fault log warning
(`LogRepeatedRcFault`). No health issue, no restart; drift was not corrected; it was fixed only when some host
next needed a mount or unmount, which then hung the same way.

*Decided by the maintainer (option C):* when the reconciliation's `mount/listmounts` times out on consecutive
ticks, Bosun raises a Degraded health issue (the banner leads with Restart rclone) **and** requests one
automatic rclone restart, with bs-7nc's limits.

- *The trigger* is **3 consecutive timeouts** (`MountSupervisor.StuckMountCallsAfter`, a constant, not a config
  key), about a minute and a half at the 30-second reconciliation interval. Only the reconciliation's call
  counts (`ReconcileAsync`, which the periodic tick, the re-derivation after a resume or network change, and
  the post-restart reconciliation all use); a drain's verification and the startup call do not. A timeout is an
  `RcloneRcTimeoutException`. A failure that a suspend preempted does not count, and nothing counts while a
  suspend is pending or in force, or while any host is draining (below).
- *What ends or resets the count.* A `mount/listmounts` that answers resets it to 0 and ends the episode. A
  failure that is **not** a timeout (connection refused, which means rcd is down and `RcloneProcessService`
  already reports that; an HTTP error or an unusable response) also resets it to 0, because the run is of
  consecutive *timeouts*, but it does **not** end the episode or clear the issue: only an answer does. So an
  rcd that refuses connections while it is restarted and then times out again is still the same episode, and
  is not restarted a second time. A resume resets the count to 0, as it restarts bs-7nc's two minutes: the
  hours the machine slept, and the first calls after the network returns, are not stuck time.
- *The episode* is one run of consecutive timeouts from the third until the next answer. In it Bosun requests
  **one** restart. If rcd still times out afterwards, it is not restarted again: the issue stays and says so,
  and a person acts.
- *And one per 10 minutes, shared with bs-7nc.* The two triggers use one record of the last automatic restart
  (`StuckDrainRestartMinInterval`), so a stuck-drain restart and a stuck-mount-calls restart within ten minutes
  of each other cost one, in either order. The one held back keeps its issue, which says why, and is requested
  on the first timeout (or, for a drain, the first 5-second retry) after the limit lapses, if it is still
  stuck. The manual Restart rclone neither starts the ten minutes nor is held back by them. When no restarter
  exists (rclone is not managed by this process) the issue is raised and the log says so once.
- *Both triggers share one code path* for the request: the restart is marked as Bosun's own first (so the
  mounts it drops are a repair, not an unexpected unmount), fired off the channel and never awaited there, and
  its outcome (requested, healthy, not healthy, failed) is posted back to the channel to reword the issue. Each
  issue keeps its own wording and its own record of its own restart. bs-7nc's behaviour is unchanged.
- *The health issue* is `rclone.mount-calls-stuck`, **Degraded**: mounted drives keep working (`vfs/*` takes
  no lock), what stops is mounting, unmounting and checking them. It says that, says what Bosun did about the
  restart, and clears at the next successful `mount/listmounts`. The `rclone.` prefix puts Restart rclone
  first in the banner (`RepairActionPlan`).
- *A stuck drain is bs-7nc's job.* A drain that wedges rcd also makes the reconciliation time out, but the
  maintainer's decision covers only mount calls stuck with **no drain under way**. So a timeout is **not
  counted while any host is `Draining`**: the count is set to 0 instead, and the drain keeps bs-7nc's two
  minutes after its forced unmount and bs-7nc's restart, unchanged. Counting it would only fire first and hold
  that restart back for ten minutes. The count starts again once no host is draining. An episode already under
  way keeps its issue and its spent restart until a `mount/listmounts` answers, whatever the hosts do.
- *No state or transition is added*, and Invariants I1 and I2 are unaffected: the restart drops mounts, and
  nothing remounts without a fresh probe.

*Not changed:* the `rc/noopauth` liveness check, the watchdog, bs-7nc's stuck-drain restart and the manual
Restart rclone repair.

### Amendment (2026-12-22, bs-qdry; proposed, for the maintainer to confirm): rcd supervision survives an unexpected error, and `mount/listmounts` is read strictly

*Context.* The whole-project code review of 2026-12-21 found that `RcloneProcessService`'s supervise loop caught only
its own cancellation. Any other exception faulted the loop task for good: nothing restarted rcd again, and *Restart
rclone* and shutdown rethrew the exception when they awaited the task. This is the failure shape ADR-020's context
describes (a loop that dies and says nothing), one level down. No trigger has been observed; the possible sources are
the launcher (`Process.Kill` documents `Win32Exception` and `AggregateException`, and the launcher caught only
`InvalidOperationException`), the port guard, and a `StatusChanged` subscriber that throws.

*Proposed engineering decisions* (an implementer's reading of the review; none of this has been put to the maintainer):

- *An unexpected exception ends one pass of the loop, not the supervision.* It is logged at Error with the exception
  (repeats of the same exception type once per `FaultReminderInterval`, as bs-qcs does for start faults), a new fault kind
  `SupervisionFailed` is published, and whatever process was running is killed and released. The loop then waits
  `RestartDelay` and tries again exactly as after a crash. Subscribers to `StatusChanged` therefore learn that rcd can
  no longer be trusted and the mounting gate closes (I1, I2); the next `Healthy` is the usual reconcile-from-scratch
  signal. The first start, a requested restart and shutdown are covered the same way, so *Restart rclone* and shutdown
  work after a fault. An `OperationCanceledException` that is not the loop's own token is a fault, not a shutdown
  (ADR-020's context).
- *One failing `StatusChanged` subscriber no longer breaks the service.* Each subscriber is invoked on its own; an
  exception is logged and the others still hear the change (the `Healthy` event is what makes the supervisor reconcile).
- *The health banner has no wording of its own for `SupervisionFailed` yet.* `AppHealthService` falls through to "rclone
  is not running" with the fault message as the detail. A tailored title is a follow-up outside the rclone service.
- *No growing restart delay, for now.* The review asked whether an rcd that becomes healthy and stops again within
  seconds, restarted every 5 s for ever, should back off. A version was built (5 s, then doubling to 60 s, starting over after
  60 s healthy, on a resume and on a manual Restart rclone) and dropped. It would have changed a documented rule (a fixed
  `RestartDelay`; this ADR's text and ARCHITECTURE §6 say "restart it"), and two independent whole-application spec
  suites assume a restart five seconds after each crash (`StartupWorld.RetryRcloneAsync`, and
  `An_rclone_that_keeps_crashing_costs_a_bounded_number_of_calls_each_time` in the remote-provisioning world), so adding it
  means rewriting specs outside the rclone service. Whether a crash loop should be slowed is a trade between how long drives
  stay down after a one-off crash and how much churn (every restart drops every mount and runs a full reconcile) a real
  crash loop causes; neither the issue nor the ADRs settles it. A crash loop is not silent: each stop is a Warning in the log
  and the health banner says "rclone stopped unexpectedly". If the maintainer wants a limit, the existing precedent is
  bs-7nc's one automatic restart per 10 minutes, which is a different mechanism from a delay. A pinning test
  (`An_rcd_that_keeps_stopping_soon_after_it_becomes_healthy_is_restarted_after_the_same_delay_every_time`) makes
  adding one a deliberate change.
- *`mount/listmounts` with no `mountPoints` list is a failed read.* rclone's `mount/listmounts` builds
  `mountPoints := []MountInfo{}` (cmd/mountlib/rc.go, read from rclone master, not measured against a running rcd) and
  returns it under `mountPoints`, so "nothing mounted" is `{"mountPoints":[]}`, never an absent key. `RcloneClient`
  used to read an absent key, `null`, or a non-array as an empty list, and skipped entries that were not objects; both now
  throw `RcloneRcException`. Every caller already treats an exception as "could not read": a drain's verification assumes
  the drive is still mounted (§4 rule 4), the reconciliation skips the tick, startup crash recovery logs and carries on, and
  the diagnostics bundle writes `unavailable`. So a body Bosun did not understand can no longer make the reconciliation
  drain or remount a host. `operations/list`, the deep probe before a mount, is read the same way: a reply with no `list`
  array fails the probe (I1) instead of passing as an empty folder.
- *Smaller fixes in the same area.* A process that failed its health wait, or exited on its own, has its handle disposed
  (it was leaked). The "did not confirm exit" warning is reachable (it never was). A `Process.Kill` that throws is logged and
  the wait for the exit decides, instead of ending shutdown. The port-owner WMI calls (connect, query, `GetOwner`) carry a
  10 s timeout; a timeout is a `ManagementException`, which `RcPortGuard` already reads as "unknown holder" (never killed).
  Timeouts are timeout sources built with the `TimeProvider` constructor, not a timer calling `Cancel()`, which could throw
  `ObjectDisposedException` on a timer thread when its source was disposed first.

*Not changed:* the `rc/noopauth` liveness check, the watchdog, the 5 s restart delay, bs-7nc's and bs-92d's automatic
restarts and the manual Restart rclone repair.

---

## ADR-021 · Restore Claude Code sessions that Windows Terminal lost

**Status:** Accepted (2026-11-01; proposed the same day). Extends Bosun's scope (`CLAUDE.md` §1),
narrows `CLAUDE.md` §4's trimming rule and the interop rule for one new, non-WPF project,
and amends ADR-020 §6 (what the diagnostics bundle may contain).

*Note (2026-12-23, documentation review; a fact, not a decision):* **mostly not built** (`bs-vqh`). The code has the
`[claude_sessions]` settings, the `wt.exe` argument builder and the process snapshot. It does not have the hook
helper, the plugin writer, the classifier or the restore service, so turning the setting on restores nothing yet.

**Context.** The maintainer runs several Claude Code sessions at once, each in its own
Windows Terminal tab, and drives most of them through Remote Control from the Desktop app,
a phone, and tablets. A reboot, a logoff, a shutdown, or Terminal exiting for any reason
kills every one of those processes.

Terminal's own "Open windows from a previous session" (`firstWindowPreference:
persistedWindowLayout`) does not cover this. It brings back tabs and titles, the working
directory when the shell reports it, and in recent versions the buffer text, but not
processes: each tab comes back as a fresh shell, the conversation is not resumed, and Remote
Control is off. Getting back to work means finding each session in `claude --resume` by
hand, while the phone lists sessions that will never answer.

Claude Code already has the resume half. `claude --resume <session-id>` reloads a
conversation from its transcript, from any directory. What is missing is a record, kept
outside the processes that die, of which sessions were open, where, and whether each one
ended on purpose.

Bosun already runs all day in the user's interactive session, already enumerates processes
(E8), and already launches `wt.exe` (`IExternalLauncher`). That makes it the natural owner.

**Decision.**

1. **Scope.** Bosun restores interactive Claude Code sessions that were running in Windows
   Terminal tabs on this machine and were killed by a reboot, a shutdown, a logoff, or
   Terminal exiting. Out of scope: sessions hosted elsewhere (Desktop app, VS Code), sessions
   running on a remote machine inside an SSH tab (those want tmux on the remote end),
   non-interactive `claude -p` runs, and sessions in an elevated Terminal window (restoring
   them would silently drop the elevation).

2. **Tracking is done by Claude Code hooks, shipped as a Claude Code plugin.** The plugin
   (`bosun-claude-sessions`, in a directory marketplace named `bosun`) registers
   `SessionStart`, `UserPromptSubmit` and `SessionEnd` in its `hooks/hooks.json`, each with an
   explicit `timeout`. Bosun generates it under `%LOCALAPPDATA%\Bosun\claude-plugin\` and owns
   it the way it owns the Terminal fragment. The user installs it once, with
   `claude plugin marketplace add` and `claude plugin install`. Bosun never edits
   `~/.claude/settings.json`, for ADR-006's reason: Claude Code rewrites that file from
   `/config`, and two writers clobber each other.

3. **The hooks run a small helper executable, not `Bosun.exe`.** `bosun-claude-hook.exe`
   (new project `src/Bosun.ClaudeHook/`) reads the hook payload from stdin, writes or updates
   one record, and exits 0 on every path, including its own failures, within an internal
   deadline well under the hook `timeout`. It never writes to stdout: Claude Code adds a
   `SessionStart` or `UserPromptSubmit` hook's stdout to Claude's context. A tracking fault
   must never disturb a Claude Code session. Hooks are registered in exec form (`command` plus
   `args`, with `${CLAUDE_PLUGIN_ROOT}`), so no shell should sit between Claude Code and the
   helper (Assumption 4 below). The helper reads process facts through its own P/Invoke file,
   not `System.Management`, which does not suit NativeAOT. It is not `Bosun.exe` because the
   single-instance guard (`bs-2wa`) would hand the call to the running instance and exit, and
   because `Bosun.exe` is a compressed single-file bundle that decompresses on launch, a poor
   fit for `SessionEnd`'s shared 1.5 second default budget.

4. **One record per Claude Code process, not per session ID.** `/clear` and `/resume` replace
   the session inside a running process, and `SessionStart` fires again with `source` set to
   `clear` or `resume`; the helper overwrites that process's record. A record holds:

   | Field | Source |
   |---|---|
   | Session ID, `cwd`, transcript path, session title (when set) | Hook payload (`session_id`, `cwd`, `transcript_path`, `session_title`) |
   | Claude Code process: image path, PID, creation time | The helper's parent process |
   | Tab root process: image path, PID, creation time | The ancestor whose parent is the `WindowsTerminal.exe` ancestor |
   | Terminal process: PID, creation time | Nearest `WindowsTerminal.exe` ancestor |
   | Tab identity and profile | `WT_SESSION`, `WT_PROFILE_ID` from the environment |
   | Logon session: ID and logon time | The helper's own token |
   | `prompted` | See below |
   | Last `SessionEnd` reason, and whether its Terminal process was alive at that moment | `SessionEnd` payload (`reason`) and a liveness check |
   | Helper version | Build constant |

   `prompted` is set by the first `UserPromptSubmit`. On `SessionStart` it is `true` when
   `source` is `resume` or `fork` (the transcript already has a conversation), `false` for
   `startup` and `clear`, and unchanged for `compact`. `UserPromptSubmit` fires on every
   prompt, so the helper returns at once when `prompted` is already set.

   The helper writes no record, and removes any it wrote, when: the environment has no
   `WT_SESSION` or there is no `WindowsTerminal.exe` ancestor (a process launched from a tab,
   such as VS Code, inherits `WT_SESSION`); the Claude Code process's command line carries
   `-p` or `--print`; or its token is elevated. Checking these at `SessionStart` rather than
   in Bosun means a `-p` run killed by a reboot was never tracked, and an elevated process's
   command line, which a medium-integrity Bosun cannot read, never needs to be read.

   Records live in `%LOCALAPPDATA%\Bosun\claude-sessions\`, one JSON file per process,
   written atomically (temp file, then rename). Bosun moves a record into `dispatched\` when it
   restores it and deletes records; the helper never touches `dispatched\`.

5. **Classification.** Bosun evaluates records on a short timer while running, and once at
   startup. Process identity is PID plus creation time, never PID alone, with creation times
   compared at 1 ms resolution: the helper and Bosun may read them through different APIs
   with different precision, and an exact comparison would read a live session as dead and
   open a duplicate.

   | # | Situation | How Bosun knows | Outcome |
   |---|---|---|---|
   | 1 | The session is still running | PID and creation time match a live process | Keep watching |
   | 2 | The user ended it: `/exit`, Ctrl+D, `/logout` | `SessionEnd` reason `prompt_input_exit` or `logout` | Delete the record |
   | 3 | It was opened and never used | `prompted` is false | Delete the record |
   | 4 | Its transcript is gone (Claude Code's `cleanupPeriodDays` sweep, or deleted by hand) | The transcript path no longer exists | Delete the record |
   | 5 | Reboot, shutdown, or logoff | The record's logon session (ID and logon time) is not the current one | Restore at startup |
   | 6 | The user closed that tab or window | Claude Code process gone, and its `WindowsTerminal.exe` outlived it by at least a grace period; or `SessionEnd` recorded its Terminal alive | Delete the record |
   | 7 | Terminal exited: a crash, an update, or closing the whole app | Claude Code process gone and its `WindowsTerminal.exe` gone too, within the grace period | Pending: restore when Terminal is next launched |

   Rows are evaluated in order and the first match wins. Row 5 must precede rows 6 and 7,
   because after a logoff or reboot the Terminal process is gone too. The logon session, not
   the boot time, decides row 5: a logoff does not change the boot time, and neither does
   Windows' default "Shut down" with Fast Startup on. `SessionEnd` reason `other` is ambiguous
   and never counts as deliberate on its own. `clear` and `resume` are not ends; the
   `SessionStart` that follows updates the record. While Windows is ending the session
   (`SystemEvents.SessionEnding`), Bosun stops classifying altogether, so a tab that dies
   moments before its Terminal during logoff is not mistaken for row 6.

   Two accepted limitations. Closing the last tab, or the only window, also ends Terminal, so
   it matches row 7 and is restored at the next Terminal launch; Terminal's own session restore
   behaves the same way when the last window is closed. And a tab closed while Bosun is not
   running, followed by a logoff or reboot before Bosun runs again, is restored unless its
   `SessionEnd` recorded the Terminal alive (Assumption 1 says whether it can).

6. **After a reboot, shutdown, or logoff, restore at startup without asking.** The maintainer
   chose automatic reopening over a tray prompt. Restore is a `StartupOrchestrator` step right
   after the Terminal fragment write, ungated in the same way: it never waits for or depends on
   the rclone chain, catches every exception, and reports failure into the health model
   (ADR-012 Decision 1, ADR-020 §4). A record whose session ID is already held by a live
   record (for example, the user resumed it by hand) is deleted, not restored. The rest are
   moved to `dispatched\`, and one `wt.exe -w 0` invocation opens a tab per session, chained
   with `;`:

   ```
   new-tab -p <WT_PROFILE_ID> -d <cwd> --title <title> <tab root> <keep-open> <claude> --resume <session-id>
   ```

   Claude Code runs inside the tab root it was started from, so `/exit` leaves a prompt in that
   folder as before: `pwsh.exe` and `powershell.exe` get `-NoExit -Command`, `cmd.exe` gets
   `/k`. When the tab root is the Claude Code process itself (a profile that runs `claude`
   directly), there is no wrapper. Any other tab root gets no wrapper either, and the tab
   closes when Claude Code exits. `<claude>` is `claude` resolved by the shell; with no
   wrapper, it is the recorded Claude Code image path, because `wt.exe` cannot launch the npm
   `claude.cmd` shim by name. The title is the session title when set, else the folder name,
   and is only the tab's first label: Claude Code may set its own.

   A launch is confirmed, not assumed: `wt.exe` is an app-execution alias, so a started process
   proves nothing about the tab. A dispatched record is confirmed when a new record with the
   same session ID appears, and is then deleted. One not confirmed within a timeout is reported
   by title in the window and in the toast ("Could not resume 'auth refactor'"), and stays in
   `dispatched\` to be retried at the next trigger (the next Bosun start or Terminal launch). After
   three unconfirmed attempts Bosun stops retrying it: the record stays listed in the window as
   "Could not resume", with a Dismiss action that deletes it, and no further toast is raised for
   it. Without the cap, a session whose folder was deleted or moved would raise the same failure
   at every login and Terminal launch indefinitely. The toast reports confirmed restores
   ("Restored 4 Claude Code sessions after restart"), per ADR-012's rule that state changes are
   communicated causally.

7. **After Terminal exits, restore when Terminal is next launched.** Bosun watches for a new
   `WindowsTerminal.exe` and dispatches pending records with `-w 0`, which targets the most
   recently used window; that should be the one just opened (Assumption 7). At the process
   level, closing the whole Terminal app on purpose and Terminal crashing look the same.
   Reopening into the next launch is right for both; reopening immediately would fight a
   deliberate close. Pending records are files, so they survive a Bosun restart.

8. **Remote Control comes back through Claude Code, not Bosun.** With `remoteControlAtStartup`
   set to `true` (in `/config`: "Enable Remote Control for all sessions"), every interactive
   start connects, a resume included (Assumption 5). Bosun passes no Remote Control flags.

9. **The window shows what Bosun is tracking.** The main window lists tracked, pending and
   unconfirmed sessions. Tracking that reports nothing is a visible state, not silence: a live,
   Terminal-hosted Claude Code process in Bosun's snapshot with no record for more than a
   minute raises "Claude session tracking is not reporting. Is the Bosun plugin installed in
   Claude Code? Sessions started before it was installed are not tracked." A record whose
   helper version differs from Bosun's raises "The Bosun plugin in Claude Code is out of
   date" with the update commands.

10. **The helper ships inside `Bosun.exe`.** It is embedded as a resource, and
    `IClaudePluginWriter` writes it into the plugin directory under a versioned file name, so a
    helper that a hook is running at that moment is never overwritten in place. The release
    stays one artifact; `release.yml` attaches nothing new.

11. **One configuration switch.** `[claude_sessions] enabled`, `false` when absent. Turning it
    on leads to a plugin the user installs into their own Claude Code configuration, which is
    not something to do unasked. With it `false`, Bosun neither classifies nor restores, and
    leaves existing records alone.

**Reasoning.**

*Why hooks and not process inspection alone.* Bosun can enumerate Claude Code processes and
read their command lines, but a command line names the session only when the session was
started with `--resume <id>`. Mapping a fresh `claude` process to its transcript means
guessing from `cwd` and file times, and `/clear` changes the right answer mid-process. The
hook payload carries `session_id` and `cwd` directly, at the moment they change.

*Why per process.* What a reboot destroys is a tab running a process. The session ID inside
it is an attribute that changes.

*Why the logon session decides row 5.* It is the boundary that actually kills the processes.
Boot time misses logoff and Fast Startup shutdowns, which are the commonest ways this user's
sessions die besides Restart.

*Why "is its Terminal still alive" decides deliberate closes, with a grace period.* What
`SessionEnd` reports when a tab is closed with its X is undocumented, and may be nothing. The
process-level test does not depend on it: a tab that went away while Terminal kept running was
closed by choice. The grace period exists because Terminal ending is not instantaneous: its
tabs' processes can die a moment before it does, and a single timer tick in that gap would
otherwise delete records that row 7 should keep. If testing shows a reliable `SessionEnd`
signal for a tab close, it strengthens row 6; it does not replace the process-level test.

*Why `prompted`, and why a resume counts as prompted.* The real cost of automatic reopening is
bringing back sessions nobody wanted, and a session opened and never used is the commonest of
those. A resumed session already holds a conversation; treating it as unused would drop every
restored tab at the next reboot unless the user had typed into it in between.

*Why confirmation by record.* The only reliable evidence that a tab resumed is the resumed
process announcing itself through the same hook. Anything earlier, such as `wt.exe` starting,
can succeed while the tab fails (the folder is gone, `claude` is not on the profile's PATH).

*Why the helper filters `-p` and elevation, not Bosun.* At `SessionStart` the helper's parent
is alive and readable, and the helper's own token answers the elevation question directly.
Bosun sees a process only when its timer happens to run, and cannot read an elevated
process's command line at all.

*Why one window.* A record knows its tab (`WT_SESSION`) but not which Terminal window the tab
was in. Restoring into one window is predictable; reconstructing window layout is Terminal's
own job, and the user turns that off (Consequences).

*Why automatic restore does not contradict ADR-012 and ADR-018 on login-time focus.* Those
rules keep Bosun's own windows and dialogs from appearing at login, because a notification
that appears every login trains the user to dismiss it. For this user a restore will follow
most reboots. It is still not a notification: it opens the Terminal tabs the user would
otherwise reopen by hand, and only when there are sessions to reopen.

**Consequences.**

- `CLAUDE.md` §1 gains a fifth responsibility, and §4 gains the helper. §4's "never set
  `PublishTrimmed`" rule exists because trimming breaks WPF. The helper is a console app,
  published with `PublishAot` (which trims) so it starts in milliseconds and stays small. The
  rule now covers every WPF project, `Bosun.ClaudeHook` is the one exception, and it must never
  reference WPF or the `Bosun` project. The same wording goes into `Directory.Build.props`,
  `release.yml`, and the `.claude/agents/` definitions that repeat the rule, because subagents
  do not inherit `CLAUDE.md`.
- NativeAOT is a new build dependency: it needs the MSVC build tools ("Desktop development with
  C++") on every machine that builds the helper. Because Decision 10 embeds the helper in
  `Bosun.exe`, that is every machine that builds `Bosun` at all, including every `dotnet build`
  and `dotnet test` (agent worktrees and CI's test job), not only release publishing. The helper
  build must be incremental (declared inputs and outputs) so an unchanged helper adds no time to
  a build. The maintainer accepted this requirement (2026-11-01) over embedding the helper only
  at publish, which would leave development builds unable to run the feature. `scripts/dev-setup.ps1` installs or checks for
  them, and CI's Windows runner already has them. If they prove a problem, a self-contained,
  untrimmed console helper is the fallback, provided its measured cold start is well under the
  `SessionEnd` budget; record the switch as an amendment.
- The interop rule ("Win32 interop stays behind `ISessionMonitor`") gains one exception, the
  helper's own interop file. On Bosun's side, the Claude Code process snapshot (PID, creation
  time, image, logon session) sits behind `ISessionMonitor`'s existing interop layer. The rule
  already has one unrecorded exception inside `Bosun`: ADR-020's Job Object
  (`Rclone/Process/Interop/Win32ProcessJob.cs`) is P/Invoke outside `ISessionMonitor`. This ADR
  records that exception rather than adding to it: nothing else in `Bosun` gains P/Invoke.
  Reading another process's logon session needs new token calls (`OpenProcessToken`,
  `GetTokenInformation`), and they go in `SessionMonitor/Interop/`.
- Nothing subscribes to `SessionEnding` today: `ISystemEventRegistrar` exposes only
  `PowerModeChanged` and `SessionSwitch`. Decision 5's freeze needs a new registrar method.
- `CLAUDE.md` §6's worktree-safety rules extend to this feature: no default-suite test may
  launch `wt.exe`, read or write `%LOCALAPPDATA%\Bosun\claude-sessions\`, or write
  `%LOCALAPPDATA%\Bosun\claude-plugin\`. The classifier is sent to `test-author`, like E5.
- `HostConfigTomlWriter` must round-trip `[claude_sessions]`. Under ADR-019 Bosun is the sole
  writer of `hosts.toml`, so a host edit in the window that dropped the section would silently
  turn the feature off.
- The user turns off Terminal's "Open windows from a previous session". Otherwise Terminal
  reopens the same tabs as plain shells beside Bosun's restored ones. `docs/OPERATIONS.md`
  says so.
- A watchdog restart (ADR-020 §3) cannot duplicate tabs: a live process's record is never
  restored, a session ID already live is never restored, and a dispatched record is not
  dispatched again until its confirmation times out.
- **ADR-020 §6 amendment.** Diagnostics bundles may be attached to public issues, and records
  hold folder paths, transcript paths and session titles. The bundle includes each record's
  classification state, timestamps, end reason, process facts and helper version, and omits
  `cwd`, the transcript path and the title.
- The default test suite never touches real records, the real plugin directory, or `wt.exe`.
  Classification is a pure function over records, a process snapshot, the current logon
  session, and a clock, and the `wt.exe` argument list is built by a pure function too.

**Assumptions the E13 spike must confirm.** These are the parts of the design that rest on
undocumented behaviour or on inference. The spike records what it finds as an amendment here,
and any assumption that fails reopens the decision that rests on it.

1. What `SessionEnd` reports, if anything, for each of: closing a tab with its X, closing a
   window with its X, killing `WindowsTerminal.exe`, logoff, Restart, and Shut down with Fast
   Startup on, and whether the helper can still check its Terminal's liveness at that moment.
2. `WT_SESSION` and `WT_PROFILE_ID` reach the hook process's environment.
3. The parent chain from the Claude Code process up to `WindowsTerminal.exe`: that a tab's root
   process is a direct child of `WindowsTerminal.exe`, including in an elevated window and with
   the npm `claude.cmd` shim in between. Windows parent PIDs can be stale once a parent exits,
   so an ancestor counts only if it was created before its child.
4. Under exec form, the helper's parent is the Claude Code process itself, for both the native
   install (`claude.exe`) and an npm install (`node.exe`).
5. `remoteControlAtStartup: true` reconnects a session started with `claude --resume <id>`.
6. Whether a directory-marketplace plugin loads in place or from a copy in Claude Code's plugin
   cache, and exactly what the user runs after Bosun writes a new helper version.
7. `wt.exe -w 0 new-tab ...`, issued just after a new `WindowsTerminal.exe` appears, lands in
   that new window rather than racing its startup.
8. At logoff and shutdown, Bosun sees `SessionEnding` before Terminal starts tearing tabs down.
9. The helper's measured cold start, which must sit well inside the `SessionEnd` budget even at
   logoff, when the machine is busy.
10. `claude --resume <id>` keeps the same `session_id` in its `SessionStart` payload. Decision 6
    confirms a restore by matching that ID; if a resume gets a new ID, confirmation never
    succeeds and every restored session is reported as failed.
11. `SessionEnd` hooks share a 1.5 second default budget. Decision 3's case for a separate
    NativeAOT helper rests on this figure.

Not every item is settled by the same instrument. The hook-logging spike settles 1 to 6, 10
and 11; item 6 needs a real `claude plugin marketplace add` and `install`, uninstalled
afterwards. Items 7 and 8 are about Terminal and Bosun, not hooks, and need their own small
probes: a script that runs `wt.exe` just after Terminal starts, and a test program that logs
`SessionEnding` against tab teardown. Item 9 can only be measured once the helper exists, so it
belongs to the helper's own issue.

**Open decisions (filed as `needs-decision`; not part of this ADR):**

- **Pinning.** Sessions reopened every time Bosun starts, even after a deliberate close,
  keyed on session name rather than ID: a name set with `--name` or `/rename` survives
  `/clear`, and `claude --resume <name>` resumes an exact match directly (Claude Code's
  sessions documentation). Same shape as the persistent mount tier. Whether the maintainer
  wants it is undecided.
- **Recently closed.** Whether deliberately closed sessions stay reachable from the tray or
  window for a while, rather than being forgotten at once.

**Rejected alternatives.**

*Rely on Terminal's own session restore.* It restores layout, not processes.

*Write hooks into `~/.claude/settings.json`.* ADR-006's two-writers problem, in a file Claude
Code rewrites whenever the user changes a setting.

*Ask before restoring.* Simpler to get right, and rejected by the maintainer in favour of
automatic reopening.

*Restore only sessions the user registered.* Fails in exactly the case that motivated this
ADR: the session nobody thought to register before the reboot. Registration survives as the
pinning question above, which is a different job ("always open"), not crash recovery.

*Detect reboots by boot time.* Misses logoff, and misses Windows' default shutdown with Fast
Startup on, both of which kill every session.

*Run `Bosun.exe` as the hook command.* The single-instance guard and the startup cost, as in
Decision 3.

*Reopen immediately when Terminal exits.* Fights a deliberate close of the whole app.

*Delete a record once `wt.exe` starts.* `wt.exe` starting does not mean the tab resumed; a
failed resume would lose the session without a word.

---

## ADR-022 — An on-demand drive the user mounted comes back after a sleep

**Status:** Accepted (2026-11-01). The maintainer made each choice below in conversation on
2026-11-01 (`bs-u4a` item 6, `bs-hrg`). Mirrors ADR-015.

**Context.** Invariant I8 drains every mounted host before the machine sleeps. On resume a
persistent host comes back on its own (§4 rule 6). An on-demand host does not: it rests in
`Ready`, so a drive the user mounted from the tray twenty minutes before closing the lid is
gone after wake, and the user has to click Mount again. ADR-015 settled the reverse case, a
user's unmount that Bosun must not undo. Nothing recorded whether a suspend may undo a
user's mount. Independent testing of E6 found the gap (`bs-u4a` item 6).

**Decision.**

1. When suspend arrives, the supervisor records, in memory, each on-demand host that is
   `Mounted` or `Mounting`. It then drains them under I8 as before.
2. After resume, such a host takes the ordinary path back (`Disabled → Probing`). If that
   **first** post-resume probe reaches `Ready`, the supervisor mounts it exactly as a user
   click would, through `Ready → Mounting` (Invariant I1 is unchanged).
3. If that first probe does not reach `Ready`, the record is dropped. The host shows
   `Unreachable` and stays unmounted; a later click mounts it as usual. Bosun never mounts it
   later on its own, on whatever network the machine has moved to by then.
4. The remount is a new mount: the idle-unmount timer starts fresh.
5. The record is cleared by: the remount itself, a user unmount, the host being removed from
   the config or its mode changed, or a restart of Bosun. It is never persisted.
6. Scope is suspend only. An on-demand drive drained because its host failed (probe failure,
   deep probe after a network change) does not come back on its own; rule 6 still governs it.

**Reasoning.** The user's click expressed intent that the suspend did not revoke; the suspend
drain exists for safety (I8), not because the user changed their mind. Requiring the first
post-resume probe to pass keeps I1 intact, and dropping the intent when it fails keeps the
remount tied to the moment of wake, which is when the user expects it. A mount that appears
hours later on another network would be a surprise of the kind ADR-015 exists to prevent.

**Consequences.**

- `docs/ARCHITECTURE.md` §4 gains a rule stating this, next to rule 9.
- One more piece of per-host, in-memory state in the supervisor, set only by suspend.
- ADR-015's note that `Disabled` conflates several meanings applies here too: a host
  suspend-drained with this record is a fourth reading of `Disabled`.

**Rejected alternatives.**

*Keep the intent until the host is next reachable.* On-demand hosts that are `Unreachable`
are not polled (ADR-014), so this would need new polling after wake, and it produces the
late surprise mount described above.

*Carry the idle time used before the sleep.* More state for little gain; a drive that was
nearly idle-expired would unmount soon after wake, which reads as a fault.

*Leave it as it is.* Simple and safe, and declined by the maintainer: remounting by hand after
every wake is the friction the on-demand tier was not meant to add.

### Amendment (2026-11-01, bs-hrg): a local obstacle keeps the record

**Context.** Decision 3 said the record is dropped "if that first probe does not reach `Ready`",
and the implementation went further: it spent the record at the first probe whatever happened
next. Independent testing found two cases where that loses the user's drive for a reason that
has nothing to do with the host. If `rclone rcd` is restarting across the sleep, mounting is
unavailable (`MountingAvailability`) when the probe reaches `Ready`, the remount is refused, and
nothing ever retries it. If rcd has not answered `core/version` at the resume re-derivation
(ADR-017's gate), the remount went ahead anyway, failed against the dead rcd, and was never
retried. The maintainer decided on 2026-11-01 that both keep the record.

**Amendment.**

1. If the first post-resume probe reaches `Ready` but the remount cannot go ahead because
   mounting is unavailable, the record is **kept** and the host rests in `Ready`.
2. The same applies if `rclone rcd` failed ADR-017's `core/version` gate at resume. The remount
   is not attempted against an rcd that has just failed to answer.
3. When mounting becomes available again, or rcd answers again, the host is probed once more.
   If that probe leaves it `Ready`, it is mounted as a click would be (deep probe first, I1).
   If not, the record is dropped.
4. Unchanged: a failed first probe for a host-side reason drops the record (decision 3). The
   clear conditions of decision 5 still apply, and a user unmount or a mode change clears a
   waiting record exactly as it clears one that is not yet probed. Nothing mounts while the
   system is suspended (rule 5, `bs-bv0`); a suspension with a record waiting keeps the record
   and resume resolves it.

**How it is detected.** The supervisor keeps no new state machine edge. The
record stays on the host's runtime; one flag, `rcdAnswering`, remembers whether the last
`core/version` call succeeded. The gate "has cleared" when any of these happens:

- `SetMountingAvailabilityAsync` goes from unavailable to available. This is the existing
  "mounting became available" hook, which until now swept persistent hosts only. The startup
  orchestrator calls it when WinFsp or rcd health changes, so it covers an rcd that restarted.
- `OnRcloneRestartedAsync` runs. The supervisor does not take the report on trust: if the flag
  says rcd failed the gate, it asks `core/version` again first.
- The 30-second reconciliation tick finds `core/version` answering, but only while a record is
  waiting and the flag says rcd failed the gate. This third route exists because rcd can stall
  across a resume without exiting. Nothing then calls `OnRcloneRestartedAsync` or changes the
  availability, and without the tick the record would wait indefinitely.
- A network change or a resume re-derivation that finds `core/version` answering.

In each case the sweep does nothing while any gate (suspended, unavailable, `rcdAnswering`) is
still closed, so a host is never probed for a decision that cannot be taken. The re-probe is the
ordinary in-place probe of rule 10; a `Ready` or `Unreachable` host is not sent through `Probing`.
The record is cleared as the host enters `Mounting`. A remount whose own deep probe or
`mount/mount` fails while mounting is available is therefore not retried, as before, and so is
a deferred one.

**Reading I chose, for the maintainer to confirm.** The amendment says that when mounting
becomes available "the host is probed once more; if Ready, mount; otherwise drop the record".
I read "a remount that fails while mounting is available" in the brief as outside it, because
the amendment concerns obstacles that stop the attempt from being made. If the maintainer wants
a failed deferred attempt retried, that is a further amendment.

**Consequences.**

- A record can now outlive the resume. It is held in memory only, and a Bosun restart still
  drops it. It has no timeout: if mounting never becomes available, the record waits until the
  user unmounts or remounts the host, changes its mode, or restarts Bosun. When it finally
  resolves it is guarded by a fresh probe, so it cannot mount a host that is not reachable
  now, but it can mount on a network the user has since moved to. That follows from the rule as decided; an expiry would be a further amendment.
- `ARCHITECTURE.md` §4 rule 9a is updated.
- No new state, transition or rc call. Only `IMountSupervisor` still calls `mount/mount`.

### Second amendment (2026-11-01, bs-ane): a waiting record expires ten minutes after the resume

**Context.** The first amendment above lets a record outlive the resume, and its Consequences
say it has no timeout and that "an expiry would be a further amendment". This is that
amendment. Without it a record kept because mounting stayed unavailable could mount a drive
hours later, on a network the user had since moved to, which is the late surprise mount that
decision 3 exists to prevent.

**Amendment.** The maintainer decided on 2026-11-01 that a record which is **waiting** (kept
because mounting was unavailable, or because `rclone rcd` failed ADR-017's `core/version`
gate) expires **10 minutes after the resume**. When it expires:

- the record is dropped, with an Info log line;
- the host is not remounted automatically, and rests in whatever state it was in (normally
  `Ready`, as an on-demand host does);
- a user click mounts it exactly as before.

Decision text, the first amendment's rules and the other clear conditions are unchanged. A
record that is not waiting (the first probe resolved it) never meets the limit.

**Details I chose, for the maintainer to confirm.**

- **A second suspend and resume restarts the ten minutes.** The record survives the sleep under
  the first amendment, and each wake is a new "waking up", so the limit counts from the latest
  resume. Time spent suspended does not count: the deadline is cleared at suspend and set again
  at resume, and nothing expires while the system is asleep. A record that was already past its
  limit when the next suspend arrived is dropped there, not revived by the wake.
- **The limit is a named constant** (`MountSupervisor.RemountRecordWaitLimit`), not a config
  option. The boundary is inclusive: at exactly ten minutes the record is expired.
- **No timer.** The deadline is stored with the record and checked where a waiting record would
  otherwise be resolved: the deferred sweep (before its gates are tested, so an expired record is
  never probed for), the resume and first-probe resolution, suspend, and the 30-second
  reconciliation tick, which drops it so it does not linger in memory and stops the tick's
  `core/version` polling on its behalf. Dropping can therefore be up to one tick late with no
  event to prompt it, but it can never mount in that gap: every route that mounts checks first.

**Consequences.**

- The first amendment's "it has no timeout" no longer holds; the wait ends at the limit, or
  sooner by any clear condition.
- One more in-memory field per host (the deadline). Not persisted, not in `HostMountSnapshot`.
- `ARCHITECTURE.md` §4 rule 9a is updated. No new state, transition or rc call.

**Note (2026-11-02, `bs-brb`):** the Context's "closing the lid" is the laptop-era phrasing
ADR-001's amendment retracted. On the desktop this runs on, the event is the machine going to
sleep; the Decision is unchanged.

### Note (2026-12-21, `bs-dh6n`): a remote that is not confirmed is one more local obstacle

Decision 5 lists "the remount itself" among what clears the record, and the code spent it at the start of every attempt.
An attempt that is abandoned right before `mount/mount` because the host's rclone remote is not confirmed for its definition
(ADR-012, amendment of 2026-12-21) is not the remount: Bosun's own state stopped it, as it does when mounting is unavailable or
rcd did not answer (the 2026-11-01 amendment). The record is put back with the deadline it had. A deep probe or `mount/mount`
that really fails still spends it. The Decision text above is unchanged.

---

## ADR-023 — A suspend preempts routine checks

**Status:** Accepted (2026-11-02). The maintainer decided it in conversation on 2026-11-02
(`bs-4in`; `bs-7d7` and `bs-4ca` share its mechanism and are decided with it). Extends Invariant
I8 and ADR-017. It adds no state, no transition and no rc call.

**Context.** Windows gives the suspend handler about two seconds; `global.suspend_unmount_timeout_seconds`
defaults to 3 (`bs-ajh`). The supervisor's channel runs one action at a time, and `SuspendAsync` was an
ordinary command on it, so it waited for whatever was running. Independent review of `bs-obf` found the
worst case, and the troubleshooter's analysis of 2026-11-02 (at `9a93b77`) measured it:

- One hung recurring check is enough. A mounted on-demand host's shallow tick is a probe plus a
  `vfs/stats` sample, up to 5 s plus 5 s. With the host's other ticks queued behind it, about 30 s;
  each further on-demand host with an idle clock adds 20 s.
- The I8 gate was the `suspended` flag, which the suspend action sets only when it is dequeued. Work
  queued **ahead** of the suspend could still send `mount/mount` in the meantime: a user's click, the
  auto-mount of a persistent host whose idle probe was queued, a resume's sweep. A drive created in the
  seconds before sleep survives the sleep, which is what I8 exists to prevent.
- Rule 5 says the budget counts "from the moment suspend arrives". The code counted from when the suspend
  was dequeued (`bs-7d7`), so a suspend that had waited its whole budget in the channel still allowed a
  further whole budget.
- `HostProbe` reports a cancelled probe as the outcome `Cancelled`, not as an exception, and the mounted
  handlers count every outcome other than `Success` as a failure. Any fix that cancels a probe by linking
  a token therefore turns every suspend into an `Automatic` drain (with a toast) for a host one failure
  short of its threshold. The same flaw already existed at shutdown (`bs-4ca`).

**Decision.**

1. **The gate closes on the caller's thread.** `SuspendAsync` increments a `pendingSuspends` counter
   before it queues anything; the suspend action decrements it as its first statement. Every place that
   used `suspended` as an I8 gate reads `suspended || SuspendPending` (`MountingSuspended`) instead:
   `TryBeginMountAsync`, `RequestMountAsync`, `RepairAllAsync`, the mount-retry callback, the re-enable
   after a drain, and the remount-record resolution and sweep. `EnableHostAsync` returns before
   `SetState(Probing)` while a suspend is pending; the host stays `Disabled` and resume enables it. It is
   a counter, not a flag, because suspend, resume, suspend can be pending together.
2. **A suspend preempts the recurring tick that is running.** Five timer callbacks run under
   `RunTickAsync`, which publishes a per-tick `CancellationTokenSource`: the idle probe, the mounted
   shallow probe (including its VFS sample), the mounted deep probe, the idle-unmount fire and the
   reconciliation tick. The prologue of `SuspendAsync` calls `CancelAsync()` on the running one. It is
   `CancelAsync`, never `Cancel`: `Cancel` runs the registered callbacks (the linked sources that release
   a hung probe or rc call) inline, on the calling thread, which in production is `SystemEvents`' single
   notification thread. The prologue never throws and never blocks; a fault in it is logged. The order is
   fixed: increment, then cancel, then queue. A tick that starts while a suspend is pending sees the
   counter, cancels itself and skips its I/O, so ticks queued ahead of the suspend do no work either.
3. **"Preempted" is decided by the token, never by the outcome or the exception type.** When a tick's
   preemption token is cancelled, whatever its I/O returned is discarded, `Success` included. No counter
   (`ConsecutiveMountedFailures`, `ConsecutiveDeepProbeFailures`, `Backoff`), state, VFS bookkeeping,
   `rcdAnswering`, warning or repeating-fault entry changes. The tick re-arms its own timer and logs one
   Information line. The probe wrappers keep two tokens apart: the supervisor's own token (shutdown), which
   alone decides their catch filter, and the preemption token, which is only linked into the token the probe
   is handed. Using one token for both would let a cancellation escape and strand a `Mounted` host with no
   probe timer (ADR-011, I2).
4. **Not preempted:** drains, `mount/mount` once sent, commands (resume, network change, user actions,
   repair, config change, `OnRcloneRestartedAsync`), and the probe that `EnableHostAsync` is already running.
   There is no `Probing -> Disabled` edge and none is added. *(Amended 2026-12-22, `bs-v3ka`: the probes the supervisor's
   start runs are preempted, with no edge: see ADR-012 Amendment 3 item 2.)* *(Amended 2026-11-06, `bs-5ga.1`: the call a
   command has in flight is still never cancelled, but a command that works through several hosts now
   declines to start the next one once a suspend is pending. See the amendment below.)*
5. **D1: a mount that has passed its deep probe is abandoned if a suspend is pending.** After the deep probe
   passes and before `mount/mount` is sent, a pending suspend abandons the mount on the existing
   `Mounting -> Draining` edge with `DrainCause.Suspend`. It is not a mount failure: no counter, no retry
   backoff, no failure row. An on-demand host keeps or gets the ADR-022 remount record, because by the time
   the suspend action runs this host is no longer `Mounting` and the action cannot set it. A deep-probe
   *failure* still wins and is still a mount failure. The VFS baseline sample that follows a mount is
   skipped while a suspend is pending.
6. **D5: idle-probe ticks skip while `suspended`**, as the mount-retry callback does. The timer is still
   re-armed. The forced probes of resume, network change and "retry now" are commands and still probe.
7. **`bs-7d7`: the budget counts from arrival.** The arrival time is read from the injected `TimeProvider` on
   the caller's thread and passed into the suspend action; suspend drains start their clock from it, and a
   host already draining gets the deadline `arrival + budget`.
8. **`bs-4ca`: a probe that returns while the supervisor's own token is cancelled is shutdown**, whatever it
   returned. The probe wrappers throw `OperationCanceledException` in that case, so a cancelled probe is not
   counted as a failure and a host one failure short of its threshold is not drained as `Automatic` while
   Bosun exits. This is the same check as decision 3, applied to the other token.

**What is not preempted, and why.** A drain is what a suspend wants; cancelling its `mount/unmount` would
abandon the one thing the budget is for. `mount/mount` once sent has an unknown outcome if cancelled, and a
half-made mount is the worse state to hand to a suspend. A command changes state the suspend is about to
reason about; cancelling it leaves the change half-applied, and which commands are safe to cancel is a
separate question (D3, below). The enable probe runs in `Probing`, which has no edge to `Disabled`.
What remains is bounded by those actions and not by the number of hosts' routine checks. The adapter's race
against the budget (`WaitForSuspendDrainAsync`) stays as the backstop for it.

**Rejected alternatives.**

*A priority lane for suspend.* Let the suspend jump the channel. It breaks suspend, resume, suspend: the
second suspend would run before the resume it follows, and the resume would then run last, leaving the
machine "resumed" as it goes to sleep. It also reorders every command queued ahead of the suspend (a
user's unmount, for one), so each would run against state the suspend had already changed. The
troubleshooter ruled it out on those two grounds (`bs-4in` notes). The counter gives the same early gate
without reordering anything.

*Make the suspend's drain not wait behind the channel.* The drain is channel work; running it beside the
channel gives up the single-writer discipline that §5 depends on.

**Not taken, and deferred.**

*D2: a `Probing -> Disabled` edge, so an enable probe in flight could be abandoned.* Not taken. It would add a
transition and change rule 10 (`Probing` is one-shot) for a probe that is bounded by the probe timeout. The
early return in `EnableHostAsync` closes the part of the hole that matters, which is a probe *starting*.

*D3: preempting commands.* Deferred to its own issue. It needs a decision per command. *(2026-11-06,
`bs-5ga.1`: still deferred, and now rejected for the multi-host case in favour of the between-hosts check in
the amendment below. Cancelling a command in flight remains not done.)*

**Consequences.**

- `docs/ARCHITECTURE.md` §3, §4 rules 5 and 10 and §5 are updated. The `SuspendAsync` prologue is the one
  piece of supervisor code that runs off the channel; it increments a counter and cancels a token and
  does nothing else.
- Existing tests whose meaning changed: the ones that reached `Ready` through an idle tick *while suspended*
  now use "retry now" (D5), and the ones that suspend during a held deep probe now see an abandoned mount
  (D1). Each was reworded against its stated intent, not edited to pass; the mount-in-flight interleaving
  they used to cover is kept as its own test with `mount/mount` held open.
- A `mount/mount` request queued ahead of a suspend is now refused with "the system is suspended", the same
  refusal as during the suspend (`bs-oly`). It used to mount and be drained a moment later.
- *(Was a residual; closed 2026-11-07, `bs-5ga.3` -- see the amendment at the end of this ADR.)* A suspend
  that arrives during the VFS baseline sample that follows a mount used to wait for it (at most one probe
  timeout), because the sample is the tail of a command and not a tick. It now cancels the sample.
- Residual (`bs-5ga` item 1, accepted 2026-11-07 by the maintainer): a host that reaches `Ready` inside an
  idle-probe tick starts its mount in that tick, and the mount's pre-mount deep probe is not handed the
  tick's preemption token (pinned by
  `The_deep_probe_of_a_mount_started_inside_a_tick_is_not_cancelled_and_the_mount_is_abandoned_cleanly`).
  A suspend that arrives during it waits for it, at most one probe timeout (5 s by default, past the
  roughly 2 s Windows allows), so other hosts' unmounts can land after the machine has slept; resume
  reconciles (ADR-017). The host being probed never mounts: D1 abandons the mount once the probe returns.
  This is the same wait the decision already accepts for a user's "retry now" and an enable probe. Making
  that probe preemptible was considered and not taken: it changes the I1 mount-entry path every mount
  goes through, and a mistake there books a suspend as a mount failure, for a race that needs a host
  coming back, its probe hanging and the lid closing during that probe.
- The counter is not decremented if the supervisor loop is already dead. Nothing can mount without the loop,
  so the closed gate costs nothing.

### Amendment (2026-11-06, bs-5ga.1): multi-host commands stop between hosts while a suspend is pending

**Amendment.** Decision 4 leaves commands unpreempted, and the commands that reach every host were the
largest piece of work a suspend could still wait behind. Resume and a network change run the ADR-017
re-derivation (`core/version`, `mount/listmounts`, then for each `Mounted` host a forced shallow probe and a
forced deep probe) and then probe each `Ready` or `Unreachable` host; "Unmount all & re-probe" and the
deferred-remount sweep walk the hosts the same way. With the machine going to sleep, a suspend that arrived
during any of these waited for the rest of the walk: up to about 5 s (a probe at the default
`probe_timeout_seconds`) per remaining probe, against the roughly 2 s Windows allows.

The maintainer decided on 2026-11-06 (option B of `bs-5ga` item 3): **commands are still not preempted, but a
command that works through several hosts checks for a pending suspend before it starts the next unit of work
and stops if one is pending.** Option C, full D3 (cancel the command in flight and treat a cancelled forced
probe as "preempted, not failed" in ADR-017's gate), was rejected: nothing in flight is cancelled here, so that
handling is not needed, and decision 3's rule is not extended to commands.

*What it does.* The check is `MountSupervisor.StopForPendingSuspend`, which reads the same `pendingSuspends`
counter as the decision-1 gate. It reads `SuspendPending` and not `MountingSuspended`: commands that
legitimately run while the system is suspended (a network change) keep probing. It runs before:

- `core/version`, `mount/listmounts` and each `Mounted` host's forced shallow probe, and between that host's
  shallow and deep probes (`ReDeriveAfterTransitionAsync`, shared by resume and network change);
- each host of resume's loop, of network change's loop, and of the deferred-remount sweep
  (`SweepDeferredRemountsAsync`, which `NetworkChangedAsync`, `SetMountingAvailabilityAsync`,
  `OnRcloneRestartedAsync` and the reconciliation tick reach);
- each drain of "Unmount all & re-probe" and each host of its re-probe step.

A single-host command (`RequestRetryNowAsync`, a mount or unmount click) has no next host and is unchanged.

*Note (2026-11-07, `bs-5ga.2`, maintainer decision A): a repair that stops reports it.* "Unmount all &
re-probe" used to stop between hosts and then return normally, so the click reported success for a repair that
only partly ran. It now throws `RepairStoppedException` (reason "the computer is going to sleep") from either
loop, the drain step or the re-probe step, and `RepairCommands` shows that in the same dialog, with the same
fail-soft path, as a refused repair (`RepairRefusedException`, `bs-mhs`), worded so it does not say "nothing was
unmounted" (some of it ran). The two stay distinct: refused means nothing started (the system was suspended or
a suspend was already pending when the command was dequeued), stopped means partway. The outcome is otherwise
unchanged: work already done stays done, hosts the repair did not reach are left for the suspend (drained as
`DrainCause.Suspend`, so an on-demand one gets its ADR-022 record and returns at wake, rule 9a; a completed
repair would have left it `Ready`), and no counter or backoff is touched. A repair that completes before any
suspend is pending still returns normally. The other stopped commands (resume, network change, the sweep) are
background work with no caller to tell and are unchanged.

*Note (2026-11-07, `bs-5ga.5`, maintainer decision A): a repair whose suspend arrives in its last step reports
it too.* `bs-5ga.2` covered a suspend that stops the repair before the next host. A suspend that becomes pending
during the last drain, or during the last re-probe, leaves nothing to skip, so the repair returned normally,
yet a host it drained ended `Disabled`: decision 1 does not re-enable a drain that completes while a suspend is
pending (the drain's completion and the queued re-enable both refuse), so the "then re-probe" half did not
happen for it. The repair now throws `RepairStoppedException`, same reason and same log path, when it reaches
its end with a suspend pending **and** a host it drained still waiting for that re-enable (`Disabled`, or
`Draining` whose drain will complete under the suspend). It is not a bare "a suspend is pending at the end",
because the two differ in one case: a repair that drained nothing and had already re-probed every host when
the suspend arrived did all of its work, and still returns normally. When something was drained the two agree,
since the suspend stays pending until after every re-enable this command queued has been refused. Only what the
caller is told changes: no host state, counter, timer or the suspend's handling. A repair that completes with
no suspend pending returns normally, and one refused before it starts is unchanged (`RepairRefusedException`).
One window remains by construction: the re-enables run in continuations queued behind the command, so a
suspend that arrives after the command has returned and before one of them runs leaves that host `Disabled`
with the repair already reported complete. Resume re-enables it, as for any `Disabled` host.

*The bound.* A suspend now waits behind **one call in flight**, not one per remaining host: `core/version`
(client timeout 5 s), a forced probe (`probe_timeout_seconds`, default 5 s), or `mount/listmounts` (client
timeout 10 s). Two caveats, stated so the bound is not read as tighter than it is:

- A forced probe whose failure drains the host is a longer unit: the drain's `mount/unmount` (30 s client
  timeout) and its `mount/listmounts` verification are part of the host's step and are not preempted
  (decision 4). "Unmount all & re-probe" starts with drains, so its in-flight unit is one drain.
- `rclone rcd` takes one lock around `mount/mount`, `mount/unmount` and `mount/listmounts` (`bs-6lu`), so a
  `listmounts` that arrives while an unmount or mount holds the lock waits for it, up to its 10 s client
  timeout. `core/version` and the probes do not take it.

*What a skipped host is left as.* Exactly as it was: no state change, no failure counter touched (so nothing
counts toward `failures_before_unmount`, and nothing is booked `Automatic`), no backoff reset, no remount record
dropped, and **no timer disposed**. Every call site checks before it resets a backoff or disposes a timer; the
forced-probe helper disposes the host's timer first, so a check placed after it would strand the host.
Nothing is left unprobed afterwards, by state:

- `Mounted`: its shallow and deep timers are still armed, and the suspend that is pending drains it
  (`DrainCause.Suspend`; an on-demand host gets its ADR-022 record).
- `Ready` and `Unreachable`: its idle-probe timer is still armed (it skips and re-arms while suspended, D5), and
  the resume that follows the suspend force-probes it (rule 5; no tier split).
- `Disabled` and administratively enabled: re-enabled by that resume. (`EnableHostAsync` already returned before
  `Probing` while a suspend is pending, so resume's loop was safe for these hosts before this change.)
- A host holding an ADR-022 remount record keeps it: the suspend leaves records in place and clears only their
  deadline, and resume sets a new deadline and resolves them.

A pending suspend cannot be cleared without running: `SuspendAsync` queues its action before it returns, the
action decrements the counter as its first statement, and a caller that gives up still leaves the queued action to
run. So the case "pending, then no suspend" does not arise; the case "suspend ran, no resume followed" is the
ordinary one in which every drained host waits for resume, and skipped hosts are no worse off than the rest.

*Not changed, and why.* These are loops over hosts that this amendment deliberately leaves alone:

- **Config reload** (`ApplyConfigChangeAsync`). Stopping would drop part of the new definition; a changed host's
  forced probe cannot be skipped either, because an `Unreachable` on-demand host has no timer to probe it later.
- **`ReconcileAsync`'s drain loop**, the `mount/unmount` it issues for each mount rclone no longer lists.
  The re-derivation does stop before it starts `ReconcileAsync`. (Settled 2026-11-07, `bs-5ga.3`: these
  are drains and orphan unmounts, so decision 4 already covers them -- see the amendment at the end of
  this ADR.)
- **A drain in flight**, and the drain a forced probe's failure starts (decision 4).
- **Startup.** `EnableHostAsync` already declines to start a probe while a suspend is pending.

*Consequences.* `docs/ARCHITECTURE.md` §3 and §4 rule 5 now say that a multi-host command stops between hosts.
The test that pinned "commands are not preempted" (`SuspendPreemptionTests`, "retry now") is still true for the
call in flight and for a single-host command; its comment now says so. `SuspendStopsMultiHostCommandsTests` pins
the new behaviour.

### Amendment (2026-11-02, bs-5o4): the suspend sweep unmounts all hosts, then verifies

**Amendment.** ADR-023 makes sure the suspend is not kept waiting behind routine checks. It left the
suspend's own work serial: `RunSuspendAsync` drained each `Mounted` or `Mounting` host in turn, and one
drain step is `mount/unmount`, `mount/listmounts`, and (past the budget) a forced `mount/unmount` and
another `mount/listmounts`. Against a stuck `rclone rcd` a step takes up to about 80 s (30 + 10 + 30 + 10),
so host N's unmount was not even requested until hosts 1 to N-1 had each finished one, and the later
hosts were not unmounted before the machine slept (Invariant I8).

The maintainer decided on 2026-11-02: **on suspend, send every `mount/unmount` first, then verify them;
every drive gets its unmount request inside the budget.** Built as follows (`docs/ARCHITECTURE.md` §4
rule 5 has the behaviour):

- The suspend moves every host to `Draining` with no rc call, then sends all the `mount/unmount` requests
  together (every call is started before any is awaited; each keeps its own 30 s `RcloneClient` timeout),
  verifies with one `mount/listmounts`, and escalates what is still listed and past the budget the same
  way (all forced requests together, one more `mount/listmounts`). Concurrent requests were chosen over
  sequential-without-verification because a stuck call would still hold the next host's request for its
  whole 30 s timeout; concurrent puts the last host's request on the wire at the instant of the first's.
- The per-host `Draining` state, the escalation flag, the arrival-counted budget (`bs-7d7`) and the
  per-host retry timer are unchanged; no state or transition was added. Only the rc calls run
  concurrently; every state change and log line stays on the channel. Only `MountSupervisor` makes the
  calls.
- Scope: the suspend sweep only. Hosts that were already `Draining` when the suspend arrived keep the
  behaviour of `bs-u4a` item 4 (each is re-driven one at a time after the sweep). The general drain path
  is not changed for any other drain cause. *(The parenthesis is superseded 2026-11-07, `bs-mua.1`: the
  already-`Draining` hosts' re-issue now goes in the sweep's batch. See the note at the end of this
  amendment.)*
- Not changed, and left open: a host that is still unconfirmed after the sweep retries on its own timer,
  so when several reach the same deadline their re-issued requests run one host's step at a time. Each
  of them has already had its first request issued.

*Note (2026-11-02, independent review of `bs-5o4`).* The sweep awaits every request before
verifying, on the channel, so one hung `mount/unmount` (up to its 30 s timeout) delays the other hosts'
verification and forced unmount past arrival plus the budget. Accepted rather than adding per-host
continuations: every host's first request still leaves at arrival, which is what I8 needs; a second
identical request at 3 s or 30 s both land after Windows has slept (~2 s); resume reconciles
(ADR-017). `docs/ARCHITECTURE.md` §4 rule 5 states this.

*Correction (2026-11-06, bs-6lu; the maintainer's decision, option A).* The amendment above and its first
note say the request phase "takes as long as its slowest call, not the sum". That is wrong against the real
`rclone rcd`, and is corrected here rather than rewritten out of the record. rcd holds one package-level mutex
(`mountMu`, `cmd/mountlib/rc.go`, checked at rclone v1.75.0) for the whole of `mount/mount` (including the SFTP
connect), `mount/unmount` (including the WinFsp unmount and an up-to-10 s poll for the drive letter to go),
`mount/listmounts`, `mount/types` and `mount/unmountall`; `core/version`, `operations/list` and `vfs/*` do not
take it. The `mount/unmount` and `mount/listmounts` handlers ignore their context, so a call Bosun times out on
keeps running in rcd and keeps the lock. What is true: Bosun sends every host's unmount at arrival, and the
amendment removed Bosun's own per-host round trips (the serial drain step of up to about 80 s per host). What
is not: rcd executes those requests one at a time, so the sweep takes the **sum** of the unmounts, and one
hung unmount holds the rest inside rcd (their drives stay mounted) until it ends, however many requests are
already on the wire. The verification `mount/listmounts` and any forced unmount queue behind it too.
**Accepted as a residual**: Bosun cannot parallelise around rcd's lock. A separate `rclone rcd` per host
would, and was considered and rejected for now. The per-unmount latency on the maintainer's machine is unmeasured;
manual test T1 will show it. The test fake (`HoldableRclone`) now models the lock, and the tests that assumed
parallel unmounts were rewritten to the real behaviour. `docs/ARCHITECTURE.md` §4 rule 5 states this.

*Amendment (2026-11-07, bs-mua.1; the maintainer's decision, option B of `bs-mua` item 1; option A,
"document as won't-fix", was recommended and declined).* This replaces the statement above that hosts
already `Draining` when the suspend arrives are "re-driven one at a time after the sweep". They are not any
more. Such a host, when the suspend budget shortens its forced-unmount deadline (`bs-u4a` item 4), now has its
unmount re-issued in the sweep's arrival batch: `RunSuspendAsync` moves the `Mounted`/`Mounting` hosts to
`Draining`, counts the budget for the already-`Draining` hosts, and passes both groups to
`DrainAllForSuspendAsync` (swept hosts first, then the re-driven ones: a swept host has never had an unmount
sent, an already-draining one has). All requests are started before any is awaited, so with a stuck rcd a
later already-`Draining` host's request no longer waits behind an earlier host's whole step (up to about 80 s
each) on Bosun's side. The re-driven hosts then share the sweep's one `mount/listmounts` and its forced-unmount
phase. A host whose deadline the budget does not shorten is still not re-issued.

*What is unchanged:* each host's drain cause (a user unmount still parks it, a removed host is still
evicted, an idle timeout stays an idle timeout, a probe-failure drain stays `Automatic`), its single
`Draining` transition-log entry, its once-only escalation flag, and the arrival-counted budget (`bs-7d7`).

*What it does not do:* make rcd faster. `rclone rcd` runs `mount/*` calls one at a time under one lock
(`bs-6lu`, above), so this removes Bosun-side serialisation only; the sweep still takes the sum of the unmounts
inside rcd, and a hung one still holds the rest. The sweep's own accepted residuals (verification and forced
unmount wait for every request to return) apply to the re-driven hosts too.

*A request already in flight (decided here, not before).* Every rc call a drain makes is awaited on the
supervisor's channel, which runs one action at a time. So a host's own unmount (a retry step stuck on a slow
rcd) has returned, or timed out, before the suspend action starts; the suspend waits behind it, as ADR-023
decision 4 already says (drains are not preempted). The batch then sends that host exactly one re-issue. No
host is in the batch twice (a host is either `Draining` or `Mounting`/`Mounted` when the two lists are
taken), so two unmounts for one drive are never in flight from Bosun together, and nothing new is cancelled.
`docs/ARCHITECTURE.md` §4 rule 5 states this.

*Accepted residual (2026-11-07, `bs-mua` item 2; the maintainer's decision, option A):* a host still
unconfirmed after the sweep retries on its own drain-retry timer, so when several are due together their
re-issues run one host's step at a time. Not batched. Those retries fire at or after the suspend budget, so
after the machine has slept, and every host's first request already left at arrival; the cost is a slower
recovery at wake against a stuck rcd, where resume queues behind those steps. rcd runs `mount/*` calls one at
a time anyway (`bs-6lu`), so combining due retries into one step (about 40-60 lines, moderate risk) would
remove only Bosun's own round trips. A retry step already queued on the channel before a suspend can still
send one extra unmount for a host the batch left unconfirmed; that is part of this residual.

*Clarifications (2026-12-06, `bs-mua.2`; the maintainer's decision: record the current behaviour, change
nothing).* Four edge cases the bs-mua.1 independent tests found the text silent on. Each is pinned by a test.

1. *A second suspend.* The comparison that decides whether a deadline is shortened uses the deadline in force,
   including one an earlier suspend shortened. A host the first suspend swept, or shortened, and that is still
   unconfirmed and not escalated, is not re-issued by a second suspend and its deadline does not move: first
   arrival plus the budget is always earlier than second arrival plus the budget.
2. *A `Draining` host left out of the batch* (its deadline was already sooner) is not verified by the batch's
   `mount/listmounts`, which lists only the batch's drives. If its drive has gone, its own drain-retry timer
   completes the drain.
3. *Escalation against a stuck rcd.* A re-driven host escalates when the batch's request phase returns, not
   at arrival plus the budget: nothing can escalate while the channel waits on rcd, and a forced unmount would
   queue behind rcd's lock anyway (`bs-6lu`). "Aims the next check at the new deadline" holds only when the
   request returns before that deadline.
4. *Already-escalated hosts stay out of the batch, and that filter is needed.* Escalation is decided when a
   drain step's unmount returns, so a step stuck in rcd when suspend arrives can escalate after arrival plus
   the budget; the budget would then look like a shortened deadline, and without the filter the batch would
   send that host an ordinary unmount on top of its forced one. `RunSuspendAsync` says so beside the filter.

### Amendment (2026-11-07, bs-5ga.3): a suspend preempts the post-mount VFS baseline sample

*Maintainer decision B; option A (close as covered by the skip-when-pending check) was recommended and declined.*
This replaces the residual bullet in Consequences ("a suspend that arrives during the VFS baseline sample that
follows a mount waits for it"). The sample is the tail of a mount command (or of the idle tick that began the
mount), so it has no tick source of its own for the `SuspendAsync` prologue to cancel. It now runs under a source
of its own, published in one field (`runningBaselineSample`) that `PreemptRunningTick` cancels beside the running
tick's source: the same `CancelAsync` on the caller's thread, and the same preemption-token check
(`TickPreempted` semantics) afterwards, so nothing about it is a second mechanism. The source is unpublished
before it is disposed, and a cancel that loses the race to the disposal is swallowed.

*A preempted sample is "no baseline taken", not a failed poll.* It is discarded before any bookkeeping: no
baseline, no `UploadFailureCount`, no `VfsPollFaultLogged`, no idle-clock restart, no counter, no backoff, no
warning (one Information line). It cannot reach the fail-closed "Which VFS" path of rule 7, so idle-unmount
eligibility is unchanged: the idle timer, armed at the mount, runs on exactly as it does after a baseline poll
that failed. The mount itself had already succeeded, so the host stays `Mounted` and the suspend drains it with
`DrainCause.Suspend`. Only a suspend preempts the sample; a sample that fails any other way is the failed poll it
always was. If the suspend does not arrive, nothing changes. A suspend already pending still skips the sample
(decision 5).

*Decision 4, spelled out for `ReconcileAsync`.* Its drains, and the `mount/unmount` it issues for each mount that
rclone no longer lists (orphans), are drains: decision 4 already says they are not preempted, and a pending
suspend does not cancel them. (The reconciliation tick's own `mount/listmounts` call stays preemptible, decision
2, and a preempted one acts on nothing; it is the unmounts after it that finish.) This closes `bs-5ga` item 4.

### Amendment (2026-12-06, bs-5ga.4): startup adoption's sample is preempted the same way

*Maintainer decision A (fix it); option B (record it as a residual) was offered and declined.* When startup
adopts a mount that survived a crash (ARCHITECTURE §6), it takes one VFS sample of the adopted host to set the
activity baseline. That sample used to run with no preemption token, so a suspend arriving during startup
adoption could wait up to one probe timeout for a hung `vfs/list` or `vfs/stats`. It now goes through the same
path as the post-mount baseline above: skipped if a suspend is already pending, cancelled if one arrives while it
is in flight, and a cancelled sample is "no baseline taken", not a failed poll. The adopted host stays `Mounted`
and the suspend, queued behind startup, drains it with `DrainCause.Suspend`. Nothing else about adoption changes.

### Amendment (2026-12-06, bs-bx06): the reconciliation tick skips while suspended

*Maintainer decision A (skip); option B (keep it and record the delay as a residual) was offered and declined.*
Decision 6 (D5) made only the idle-probe ticks skip while `suspended`; the reconciliation tick went on calling
`mount/listmounts` every 30 seconds, and `core/version` when a remount record was waiting. It now does the same
as D5: while `suspended` (from the suspend action until the resume) a reconciliation tick does no rc I/O and logs
one Information line. The timer is periodic, so there is nothing to re-arm; the first tick after the resume runs
as usual. The tick's drop of expired remount records still runs first (it costs no call), though in practice it
finds none: ADR-022's second amendment clears every record's deadline at the suspend. While a suspend is only *pending*,
decision 2 already applies (the tick is preempted).

*Why.* On the real machine timers do not fire while it sleeps, so this matters in two short windows: between the
suspend action and the sleep, and between waking and the resume. In the second, a `mount/listmounts` into a stuck
rcd sits ahead of the resume on the channel for up to its 10-second call timeout, delaying the remounts. Little
is lost by skipping: Bosun mounts nothing while suspended, a drain still under way verifies against
`mount/listmounts` on its own timer, and the remount-record sweep the `core/version` call would enable is gated
by `MountingSuspended` anyway. `bs-92d`'s stuck-mount-calls count already ignores this window. The one thing
given up: a mount made outside Bosun during the suspended window is not removed until the resume's
re-derivation reconciles (or, if rcd does not answer it, the first tick after the resume). Bosun never makes such
a mount, so this is accepted.

---

## ADR-024 · Start and resume Claude Code sessions remotely, from a Claude conversation

**Status:** Accepted (2026-11-08; proposed 2026-11-07). The maintainer asked for the capability,
made each choice in the addenda in conversation on 2026-11-07, and accepted it on 2026-11-08 with
the assumptions listed under "Where this stands" still unverified. A failed assumption reopens the
decision resting on it. Nothing here was built at acceptance. Extends Bosun's scope (`CLAUDE.md` §1), adds the first
network-reachable surface Bosun has had, and shares machinery with ADR-021.

*Note (2026-12-23, documentation review; a fact, not a decision):* **partly built** (`bs-4xw`). The code has the
`[remote_sessions]` settings, the tool framework, the development-area path guard, and an MCP listener on loopback
that checks Cloudflare Access tokens. It does not have any tool, the pseudo console, or any tunnel or connector
setup. No result is recorded yet for the assumptions below. The addendum of 2026-12-22 (`bs-4xw.24`) is proposed.

**Where this stands (2026-11-07).** The text below is kept as first written; dated addenda at the end
record what has been decided since, and they win where the two differ.

- Decided: an existing remote desktop as the safety net, then specific tools that Bosun runs Claude
  Code for in a pseudo console it owns, not a Windows Terminal tab (supersedes Decision 1's "open a
  Windows Terminal tab"). Tools are a fixed, modular list inside the development area, sessions use
  the normal permission settings, Bosun returns each session's name and its link when printed,
  repositories are always private, Peek is deferred, configuration is a `[remote_sessions]` table.
- Open question "how Remote Control is turned on unattended": answered. `claude --remote-control`
  at launch; the one-time "Enable Remote Control?" prompt is visible to Bosun in the pseudo console.
  Decision 4's "first spike" is now `bs-4xw.3`.
- Open questions "what an authenticated caller may do", "where the development area is configured"
  and "what the way to reach the session is": answered in the addenda.
- The way in: shape B, a connector in regular Claude chats through a Cloudflare Tunnel (addendum
  "the way in is shape B").
- Settled during implementation planning, not a decision: how this shares code with ADR-021.
- Changed on 2026-11-09 after a design review: Bosun never hands a brief to a session as a prompt
  (addendum `bs-4xw.19`), and a missing development folder switches off only the tools (addendum
  `bs-4xw.16`).

**Assumptions (unverified at acceptance).** Each names the issue that checks it and what happens if
it fails.

1. A Cloudflare-hosted sign-in works with claude.ai's connector: Access "Managed OAuth" or, if that
   fails (`anthropics/claude-ai-mcp#410`), a Worker running `@cloudflare/workers-oauth-provider`
   (`bs-4xw.5`). If neither works, the way in is reopened.
2. Claude Code's interactive UI, its trust prompt and the "Enable Remote Control?" prompt work in a
   Bosun-owned pseudo console, with the workstation locked, and the session is reachable through
   Remote Control (`bs-4xw.3`; the probe's own mechanics passed with a stand-in program on
   2026-11-07). If not, sessions open in Windows Terminal tabs and prompts are answered through the
   remote desktop; the pseudo-console decision is reopened.
3. `claude --remote-control <name>` gives the session that name in the Claude app (`bs-4xw.3`). If
   not, the hand-back decision is revisited.
4. A remote desktop tool reaches the signed-in session from the phone (`bs-4xw.2`).

**Context.** The maintainer spends much of his day driving Claude Code sessions remotely, from a
phone, while away from the workstation. Often something comes up that needs a new Claude Code
session and none is running on the workstation. Today that means waiting until he is at the desk.
The same gap exists for an existing project that has no live session: nothing is open in it, so
there is nothing to connect to.

He wants to close the gap from inside a Claude conversation. For a new project, he and Claude
settle the concept in chat; when he gives the go-ahead, Claude does the setup on the workstation
without him. For an existing project, Claude lists what is there and reopens it.

This is a handoff, not remote control by Claude. Once a session is running on the workstation with
Remote Control enabled, he switches to Claude Code Remote Control and works there. Sessions tend to
stay up once started, so the hard part is only getting one started and connectable.

Bosun already runs all day in the user's interactive session (I3), already launches `wt.exe`
through `IExternalLauncher`, and under ADR-021 already knows which Claude Code sessions exist and
how to resume them with `claude --resume <id>`. That makes it the natural owner.

**Decision (proposed).**

1. **What it does.** Given a project, open a Windows Terminal tab in that project's directory, start
   Claude Code in it, and turn Remote Control on, then return the way to reach the session. A
   conversation in the Claude app triggers it. It is a one-time handoff per session; it does not
   keep driving the session afterwards.

2. **Shape.** A local service owned by Bosun on the workstation.
   - The core is a plain local API, so it is useful on its own and could be described by a UTCP
     manual later. A thin MCP layer sits in front of it so the Claude app can use it as a custom
     connector. As far as known, the Claude app's connectors speak MCP only; this is unverified.
   - It is exposed through a Cloudflare Tunnel, with Cloudflare Access so only the maintainer can
     reach it.
   - The Claude connector expects OAuth, so sign-in has to come from Access acting as the identity
     layer rather than from a static service token. Whether that works today is unverified.
   - Tunnel credentials and tokens are secrets and stay out of the repository (I9).

3. **Tools.** Ten, all accepted by the maintainer:

   | Tool | Purpose |
   |---|---|
   | Workstation check | Machine awake, service healthy, Claude Code logged in. A clear answer instead of a silent failure. |
   | List projects | Directories in the development area. |
   | Create project | New folder, a brief written from the concept agreed in chat, a terminal there, Claude Code started with the brief, Remote Control on. |
   | Open or resume project | Terminal in an existing project, Claude Code started, Remote Control on. Resumes the prior conversation by default. |
   | List resumable sessions | A project's saved conversations with last-active time and a one-line summary, so one can be picked in chat. |
   | List running sessions | Live sessions Bosun launched, with how to reach each, to avoid duplicates. |
   | Close session | Shut down a finished session. |
   | Clone and open | Clone a GitHub repository into the development area and start a session in it. |
   | New-project setup | `git init`, create the GitHub repository, set up Beads and Graphify, so new projects start the same way. |
   | Peek at session | Recent output of a running session, for a status check. |

4. **Order and effort.**
   1. Groundwork, the largest piece: the local service, the tunnel, OAuth through Access, the MCP
      layer, and starting a terminal plus Claude Code plus Remote Control reliably with nobody at
      the keyboard. The first spike is proving Remote Control can be turned on unattended.
   2. Low effort once the groundwork exists: workstation check, list projects, create project,
      open project.
   3. Moderate, because Bosun must track the sessions it launches: list resumable sessions and
      resume, list running sessions, close session.
   4. Moderate, mostly scripting: clone and open, new-project setup.
   5. Hardest after the groundwork: peek at session. Windows Terminal does not expose a tab's
      contents to other processes, so this may need sessions launched in a way that captures
      output.

**Open questions.** To be filed as `needs-decision`; not part of the decision above.

- How Remote Control is turned on unattended, and whether it can be at launch rather than by
  typing into the session afterwards.
- Whether Cloudflare Access can act as the OAuth provider the Claude custom connector requires,
  and what the maintainer's current Access setup already allows.
- What an authenticated caller may do. The service creates directories and starts processes, so
  authentication is the whole security boundary. Whether it may only act inside the development
  area, and never run an arbitrary command, is to be confirmed.
- Where the development area is configured. Bosun's configuration has no such setting today
  (`docs/CONFIG-SCHEMA.md`), so a key has to be added or an existing location reused.
- How this shares code with ADR-021: the session records, the process snapshot, and the
  `claude --resume` launch through `IExternalLauncher`. It may also need its own opt-in table, as
  `[claude_sessions]` has, since it opens a path into the machine.
- What "the way to reach the session" is: a Remote Control link, a session name, or something
  else, and whether the tool can return it in the same call.

**Consequences, if accepted.** `CLAUDE.md` §1 gains a fifth responsibility. A new project holds
the service and the MCP layer, and it must not reference WPF (the same rule as `Bosun.ClaudeHook`).
Default-suite tests must not launch `wt.exe`, start Claude Code, or touch the tunnel. The work is
filed as Beads issues from this ADR; no `TODO.md` or plan file is added.

### Addendum (2026-11-07): two candidate shapes, A under investigation, B the fallback

The maintainer asked for the simpler shape below to be investigated, and for the shape in Decision 2
to be kept as the fallback. The maintainer is sceptical that A will give the functionality wanted. Neither is
chosen; the status stays Proposed.

**Shape B, the fallback (Decision 2 as written above).** A local service owned by Bosun, a thin MCP
layer, a Cloudflare Tunnel with Access. It stays the plan of record if A falls short, and is not to be
dropped because A is being looked at. Two findings from the 2026-11-07 research apply to it whichever
way A goes: a claude.ai custom connector on a Pro/Max account authenticates by OAuth (dynamic client
registration or a client ID metadata document) or not at all, so Cloudflare Access service tokens are
not an option; and the authorisation server's metadata must be reachable from Anthropic's egress range,
so an Access policy has to let those requests through.

**Shape A, under investigation: Claude Code's own Remote Control server mode.** `claude
remote-control` (present in the installed Claude Code 2.1.319) is a long-running process that keeps a
directory reachable from the Claude app; the app can start new sessions on it (`--spawn
same-dir|worktree|session`, `--capacity`). The connection is outbound only, so nothing is exposed to the
internet and there is no tunnel, OAuth or MCP layer to build. Bosun's part would be to keep such a server
running in the development area (it already runs all day, I3) and to restart it when it dies. A session
started from the phone on that server would then do the work of the ten tools itself: create a project,
or open a Windows Terminal tab in another project with `claude --remote-control` (or `claude --resume
<id> --remote-control`) and report how to reach it.

Known gaps in A, to be settled by the investigation (`bs-` issue filed 2026-11-07):

- The first run of `claude remote-control` asks "Enable Remote Control? (y/n)" once, and a directory
  not yet trusted asks "Trust <directory>?"; without a terminal the trust prompt fails. A brand-new
  project folder would meet it with nobody at the keyboard.
- Choosing the folder from the phone is not documented: a server serves the directory it was started
  in.
- `--continue` and `--session-id` reattach only for about four hours after the server stops; older
  conversations need `claude --resume` in a new terminal.
- No documented service mode; the process must stay running. Windows is not named explicitly in the
  Remote Control documentation.
- Whether a session can find out the URL or name of a session it launched, so it can hand it back.
- Peek at a running session has the same Windows Terminal limit as in B.

Sources: code.claude.com/docs/en/remote-control.md, settings-reference.md (`remoteControlAtStartup`),
cli-reference.md; claude.com/docs/connectors/building/authentication; support.claude.com article
11175166.

### Addendum (2026-11-07): reaching the workstation remotely, maintainer decision A

The maintainer wants a working way to do these things remotely, whether by remote desktop or by
specific tasks Bosun automates. Decided, in this order:

1. **An existing remote desktop tool as the safety net, set up first.** Chrome Remote Desktop
   (shares the signed-in console session, outbound connection, phone client) or Windows RDP over a
   private network path. Nothing is built in Bosun for this. It covers the "Trust this folder?"
   prompt and anything the tools below do not. A remote-control server of Bosun's own (VNC-style)
   is rejected: existing tools are safer than anything Bosun would expose.
2. **Specific tasks Bosun automates, built afterwards** (the tools in Decision 3). Finding behind
   the design: Bosun cannot send keystrokes to a locked workstation, and cannot read a Windows
   Terminal tab, so it cannot answer a prompt in a Terminal tab while the maintainer is away. Instead,
   Bosun would start Claude Code in a pseudo console (ConPTY) it owns, which works while the
   workstation is locked. Bosun can then see a trust prompt, relay it, and answer it through Claude
   Code's own prompt when the maintainer approves. That is not an edit of `~/.claude.json`, so
   ADR-021 Decision 2 holds. The same mechanism gives Peek at session its output. The cost: such
   sessions have no visible Terminal tab (they are reached through Remote Control) and end if Bosun
   exits. Unverified: that Claude Code's interactive UI, including Remote Control, runs normally
   under a ConPTY host with no window. To be proved by a spike.

The status stays Proposed.

### Addendum (2026-11-07): what the remote tools may do, maintainer decision A

- Bosun's tools are a fixed list. They act only inside the development area, and none of them runs a
  command passed in by the caller. Anything outside the list goes through the remote desktop.
- Sessions they start use the maintainer's normal Claude Code permission settings, exactly as a
  session started at the desk. Bosun passes no permission-mode flag. Approval prompts reach the
  maintainer through Remote Control.
- **Modular, so tools can be added.** Each tool is one class behind one small interface (its name,
  description, parameters, and handler), registered in one list. Adding a tool is a new class, one
  registration line, and its tests; nothing else changes. This is compile-time modularity, not a
  plugin system (`CLAUDE.md` §5): no tools are loaded at runtime from outside Bosun.

### Addendum (2026-11-07): handing back the session, maintainer decision A

Bosun names every session it starts (for example `bosun · <project>`) and always returns that name,
which the maintainer can find in the Claude app's session list. If the session prints its Remote
Control link, which Bosun can read from the pseudo console, the link is returned too. A missing link
is not a failure. Whether the link is printed is checked by spike `bs-4xw.3`.

Correction to the issue list given in conversation: ADR-021 Decision 8 does not forbid reading a
Remote Control session id. And restored sessions reconnecting is already ADR-021 Assumption 5
(`remoteControlAtStartup`), so it is not an ADR-024 issue.

**Sleep (2026-11-07).** Already covered: the maintainer never lets the workstation sleep. Nothing is
built for it. The workstation check cannot report "asleep"; if the machine ever is, the remote
desktop app showing it offline is the signal.

**Peek at session (2026-11-07).** Left out of the first build. The maintainer may add it back if a
gap shows up in use; as a modular tool reading the pseudo console's recent output, it is one more
class. Tracked as a deferred `bs-` issue so it is not forgotten.

**GitHub repository visibility (2026-11-07, maintainer decision A).** New-project setup always
creates a private repository under the account `gh` is signed in as. The tool has no option to make
one public; the maintainer does that on GitHub by hand. The workstation check confirms `gh` is signed
in.

**Configuration (2026-11-07, maintainer decision A).** A table of its own, off unless set:

```toml
[remote_sessions]
enabled          = false                        # ADR-024
development_area = "%USERPROFILE%\\Development"  # required when enabled; must exist
```

Bosun refuses to start the tools when `enabled = true` and `development_area` is missing or does not
exist. `%VAR%` tokens are kept literal and expanded at use, as `rclone_config_path` is. Separate
from `[claude_sessions]`: restore acts only on the machine, these tools open a way in from outside.
`docs/CONFIG-SCHEMA.md` changes only when the ADR is accepted (done 2026-11-08).

### Addendum (2026-11-07): the way in is shape B, maintainer decision B

Requests reach Bosun through a connector in the maintainer's regular Claude chats: Bosun's tools
behind a thin MCP layer, exposed through a Cloudflare Tunnel with Cloudflare Access as the sign-in
(Decision 2 as first written). Shape A's always-running Remote Control server session is not the way
in. What carries over from the other addenda: the remote desktop safety net, sessions started in a
Bosun-owned pseudo console, the fixed modular tool list, session names and links, private
repositories, and the `[remote_sessions]` table.

Still unverified, and the first thing to settle: whether Cloudflare Access can act as the OAuth
authorisation server a claude.ai custom connector requires (dynamic client registration or a client
ID metadata document), with the authorisation server's metadata reachable from Anthropic's egress
range. If it cannot, a different sign-in in front of the tunnel has to be chosen.

**Sign-in research (2026-11-07, desk only, `bs-4xw.5`).** Cloudflare Access has a "Managed OAuth"
mode that on paper meets the connector's needs: OAuth metadata, dynamic client registration with an
allowed-redirect list, and the normal Access policy limiting sign-in to one email. But
`anthropics/claude-ai-mcp#410` (June 2026, closed "not planned", reproduced by several people since)
reports claude.ai web and mobile failing against it while Claude Code works with the same URL. The
suspected cause is a missing RFC 8707 `resource` parameter; no fix was found. The documented fallback
is a Cloudflare Worker running `@cloudflare/workers-oauth-provider` that does the sign-in itself,
admits only the maintainer, and forwards to the tunnel. Whether the Access route works today can only
be settled by trying it.

### Addendum (2026-11-09): Bosun never submits the brief, maintainer decision (`bs-4xw.19`)

Found by the 2026-11-09 design review. Decision 3's "Create project" row says Claude Code is "started
with the brief". The caller is a Claude conversation, which may have read mail, documents or web
pages, and the maintainer's Claude Code runs in `auto` permission mode. A brief handed to the session
as its first prompt would therefore be a command supplied by the caller, acted on with no human
step. Sign-in does not help: the caller is properly signed in. That contradicts "none of them runs a
command passed in by the caller".

Decided:

- **Create project writes the brief to a file in the new project and starts the session idle.**
  Bosun never types, pastes or passes the brief, or any other caller-supplied text, to a session as
  a prompt. The maintainer sends the first prompt through Remote Control (for example "read
  BRIEF.md and start").
- This holds for every tool, not only Create project: no tool parameter is ever delivered to a
  session as a prompt or as a command-line argument that Claude Code reads as a prompt. A new tool
  that needs to is a new decision.
- The file's name is fixed by Bosun (`BRIEF.md`), not chosen by the caller. It must never be a file
  Claude Code reads on its own (`CLAUDE.md`, anything under `.claude\`, `.mcp.json`), or the brief
  would reach the session without the maintainer's prompt. The wider rule for tools that write files
  is `bs-4xw.18`.
- **Not changed:** sessions still use the maintainer's normal permission settings, and Bosun passes
  no permission-mode flag. The review also proposed starting Bosun's sessions in ask-first mode; the
  maintainer declined that.

Supersedes "Claude Code started with the brief" in Decision 3. Built in `bs-4xw.11`.

### Addendum (2026-11-09): a missing development folder switches off only the tools, maintainer decision (`bs-4xw.16`)

The configuration addendum says Bosun "refuses to start the tools" when `development_area` is
missing or does not exist. As first built (`bs-4xw.6`), both cases were configuration errors, and a
configuration error rejects the whole file: with the folder renamed or deleted, Bosun would not
start, reloads were rejected and host edits could not be saved.

Decided:

- `enabled = true` with no `development_area` value stays a configuration error (rule
  `remote-sessions-development-area-required`). There is still no default folder.
- Whether the folder exists is **not** a configuration error. It is checked each time a remote tool
  runs. While the folder is missing, the tools refuse and say so, and the rest of Bosun (mounts,
  profiles, session restore) runs as normal. When the folder comes back, the tools work again
  without a restart.

Following from that, not a separate maintainer decision: a value the path guard refuses as an area (a
relative path, a network path, a whole drive) is treated the same way. The tools stay off and Bosun
reports why; it is not a configuration error.

### Addendum (2026-11-09): the clone tool takes repositories from an owner allow-list, maintainer decision (`bs-4xw.20`)

The design review (`bs-4xw.20`) found that Clone and open can run someone else's code. A repository's
`.claude/` hooks run as the maintainer once Claude Code starts in a trusted folder, and
`C:/Users/Barry/Development` is marked trusted in `~/.claude.json`. If the Claude conversation that
drives the tools reads hostile text and is talked into cloning an attacker's repository, the
attacker's hooks could run on the workstation in one tool call.

The first proposal (no trust approval through a tool; clone only the maintainer's own repositories;
refuse to open a clone that contains `.claude/` or `.mcp.json`) was rejected by the maintainer: nearly
all the maintainer's own repositories contain `.claude/`, so it would have refused the work the
feature exists for.

Decided: **one rule, on the clone tool only.** Clone and open clones a repository only when its owner
is on an allow-list.

- The list is the signed-in `gh` account, plus any owners or organisations named in
  `[remote_sessions] clone_owners` (optional, default empty).
- The tool takes a GitHub repository as `owner/name`. It does not take a URL, and it clones from
  github.com only.
- The owner that is checked is the one GitHub reports for the repository, not the text the caller
  sent, so a renamed or transferred repository is judged by where it lives now. Owner names compare
  without regard to case.
- A refused owner is a tool error that names the owner and says how to allow it. Nothing is cloned.

Everything else is unrestricted by this decision:

- No tool checks a project for `.claude/` or `.mcp.json`.
- Open or resume project opens any existing folder in the development area.
- The trust-prompt relay stays as designed in decision A.

Still to be checked, in the `bs-4xw.3` spike (step 4): whether trust on a parent folder covers a new
folder beneath it. If it does, new projects and clones start with no trust prompt. If it does not,
who answers the prompt for a new folder comes back to the maintainer as its own question.

Accepted by the maintainer as residual risk:

- A fork under the maintainer's account passes the owner check and carries someone else's content.
  It exists only because the maintainer forked it.
- A third-party repository can still be reached in two steps: a running session clones it with
  `git clone`, then Open project opens it. This is the exposure the maintainer already has at the
  desk. The phone-side approval of connector tool calls is the only human step in that chain, and
  only while it is left on "ask". How claude.ai applies that setting to this connector is not
  verified.
- A project's `.mcp.json` servers are believed to need their own approval in Claude Code before they
  start, which would leave hooks as the main exposure. Not verified on this machine.

### Addendum (2026-11-09): which characters a project name may contain, maintainer decision (`bs-4xw.17`)

The path guard (`bs-4xw.7`) stops a name from leaving the development area. A project name is also
handed on to other programs (`git`, `gh`, `claude`), and there some characters take on meaning: shell
characters (`& ; % ! $ ^` and the backtick), a leading `-` (read as an option), and Unicode
lookalikes that Windows best-fit conversion turns into `\`, `:`, `.` or `"` for a program that reads
its arguments through an ANSI entry point (confirmed on this machine with code page 1252).

The design review proposed letters, digits, `.`, `_` and `-` only. Checked against the maintainer's
development folder on 2026-11-09, that would have refused 10 of 59 projects, whose names contain
spaces.

Decided. A project name is accepted only when all of these hold:

- every character is an ASCII letter, an ASCII digit, a space (U+0020), `.`, `_` or `-`;
- the first character is a letter or a digit;
- the last character is not a space or a dot (Windows strips them);
- it is 1 to 64 characters long.

The rule applies to every project name a tool accepts: an existing project, a new one, and the folder
a clone lands in. The path guard's existing checks (reserved device names, links, the area boundary)
still apply as well.

Known and accepted: folders whose names start with a dot (worktree holders such as
`.holdfast-worktrees`) and folders with non-ASCII names cannot be opened through the tools. On
2026-11-09 the development folder had three of the first kind and none of the second.

Not decided here: which characters a path *inside* a project may contain (the guard's multi-segment
`Resolve`). No tool takes such a path from a caller yet; it is settled with the rule for tools that
write files (`bs-4xw.18`).

Because names may contain spaces, every program Bosun starts with a project name in its arguments is
started with an argument list quoted by Bosun, never through a shell, and with `--` before positional
arguments where the program supports it. That is a build rule for `bs-4xw.8`, `bs-4xw.11` and
`bs-4xw.13`, not a new decision.

### Addendum (2026-11-09): no tool takes a path to write to, maintainer decision (`bs-4xw.18`)

The path guard (`bs-4xw.7`) limits where a tool writes, not what. Inside a project there are files
that make other programs run commands: `.claude\settings.json` (Claude Code hooks), `.git\hooks\`
and `.git\config` (`core.hooksPath`, `core.fsmonitor`). A tool that wrote caller-supplied content to
a caller-chosen path would be a way to run a command passed in by the caller, against Decision 3.

Decided:

- **No tool takes a path to write to.** A tool that writes a file uses a name fixed in Bosun's code.
- **The only caller-supplied content any tool writes is the brief**, into `BRIEF.md` in a new
  project (`bs-4xw.19`).
- Everything else a new project contains is written by Bosun's own templates or by the fixed setup
  programs (`git init`, `gh repo create`, Beads, Graphify), never from caller text.
- A tool that needs to write anything else, or to take a path inside a project for any purpose, is a
  new decision. That decision also settles which characters such a path may contain (left open by
  the `bs-4xw.17` addendum, which covers project names only).

What this costs, accepted by the maintainer:

- Content cannot be sent from the phone conversation into an existing project through the tools.
  Files (including images and large documents) reach a project without a model in between: the
  maintainer uploads them to a drop folder in the repository (from GitHub in the phone's browser) or
  to a synced cloud folder, and tells the running session to use them. That is the maintainer's own
  practice and needs no Bosun code. A file the maintainer commits is no more exposure than a commit
  made at the desk.
- A project whose session will not start (for example a broken hook) cannot be repaired through the
  tools. The remote desktop safety net (decision A, `bs-4xw.2`) covers it, by design.
- New-project setup cannot take caller text for `CLAUDE.md` or other files Claude Code reads on its
  own, since that text would reach the session as a prompt with no step by the maintainer.

Not verified: whether Remote Control on the phone accepts attachments directly (a check for the
`bs-4xw.3` spike).

### Addendum (2026-12-04): the MCP layer uses the official SDK on ASP.NET Core, maintainer decision A

`bs-4xw.10` needs a library to serve MCP over streamable HTTP to `cloudflared`. Three options were
put to the maintainer: (A) the official C# SDK, `ModelContextProtocol.AspNetCore`, on ASP.NET Core
and Kestrel; (B) MCP written by hand over `HttpListener`, with no new dependency; (C) ASP.NET Core
without the SDK. **A was chosen.**

Why: the parts most likely to break against claude.ai are the streamable HTTP transport, sessions
and protocol version negotiation. With A they are maintained upstream as the MCP specification
changes. With B or C Bosun would own them, and a mistake would show up as the phone connector
failing to connect, which is hard to diagnose remotely. Bosun's own code is the loopback-only
binding, the origin checks and the mapping from `ToolRegistry` to MCP.

The dependencies, all in `Bosun.Remote`:

- `ModelContextProtocol.AspNetCore` 2.4.1, the stable 2.x line. Pulls in `ModelContextProtocol`,
  `ModelContextProtocol.Core` and `Microsoft.Extensions.AI.Abstractions`.
- The ASP.NET Core shared framework (`Microsoft.AspNetCore.App` framework reference).
- `Microsoft.IdentityModel.JsonWebTokens`, to verify the Cloudflare Access token's signature and
  claims. Signature checking for a request that comes from the internet is not written by hand.
- `Microsoft.Bcl.Cryptography` 10.0.16, referenced directly only to raise the version the token
  library brings in (`bs-pfhs`, 2026-12-11). JsonWebTokens 8.25.0, the latest, depends on 10.0.2,
  which advisory GHSA-jhxf-6qff-p2jg (a .NET denial of service, published 2026-12-10) covers up to
  10.0.15. NuGet's audit treats that as an error, so without the pin nothing builds. Drop the
  reference once a JsonWebTokens release depends on a patched version.
- Tests only: `Microsoft.AspNetCore.TestHost`, so the server is exercised in process without a
  network.

What it costs: measured on 2026-12-04 with a scratch app published self-contained, single-file, for
win-x64. A plain console app was 70.1 MB; the same with ASP.NET Core and the SDK serving one tool
was 100.6 MB. About **30 MB** is added to `Bosun.exe` once `Bosun` references `Bosun.Remote`. The
token library is not in that figure. Accepted.

Measured on the real app (`bs-4xw.21`, 2026-12-04), once `Bosun` references `Bosun.Remote`: the
same publish of `Bosun.exe` went from 63.1 MB to 75.0 MB, about **12 MB**, token library included.
The scratch figure above overstated the cost.

Scope of `bs-4xw.10`: the server, its origin checks and its tests, inside `Bosun.Remote`. The
settings it needs (listening port, tunnel hostname, Access team domain, audience tag, the allowed
identity) and starting it from Bosun are a separate issue, because they add configuration keys.

### Addendum (2026-12-04): the listener's settings and how Bosun starts it, maintainer decision A (`bs-4xw.21`)

The keys are flat in `[remote_sessions]`: `listen_port` (default 47821), `tunnel_hostname`,
`access_team_domain`, `access_audience`, `allowed_email` and `service_token_client_id`. Each one is
documented in `docs/CONFIG-SCHEMA.md`. With `enabled = true`, the host name, team domain and
audience are required, at least one identity is required, and the port must be 1 to 65535.
`enabled = false` checks nothing and binds nothing. The validator reuses the options object's own
host-name rule and runs its `Validate()` as a last step, so a config that validates always builds
options the server accepts.

Behaviour choices made while building it, recorded so they are not re-decided by accident:

- A blank `allowed_email` or `service_token_client_id` counts as not set; a value with leading or
  trailing whitespace is an error rather than silently trimmed.
- `listen_port` is written back only when it is not the default, as `[session]`'s defaulted keys
  are. An explicit `listen_port = 47821` in the file is read but not kept when Bosun rewrites it.
- `RemoteMcpListener` is a hosted service of its own, registered after `StartupOrchestrator`. It is
  independent of rclone and the supervisor. Any failure (unusable development area, port taken,
  server exception) means nothing listens, the reason is logged, and the Degraded health issue
  `remote.listener-failed` is shown. It never throws out of startup. It clears on a successful
  start or when the feature is switched off.
- **Reloads:** when a config reload changes the `[remote_sessions]` table, the running listener is
  stopped and the new table applied (off means stopped). A reload that leaves the table as it was,
  such as a host edit, does nothing. After a failed start the next successful reload tries again,
  so a freed port does not need a Bosun restart. A new table that cannot start leaves the old
  listener stopped rather than running on the old settings.
- Cost measured on 2026-12-04, self-contained single-file win-x64 with compression: `Bosun.exe`
  grew from 63.1 MB to 75.0 MB (about 12 MB) once `Bosun` referenced `Bosun.Remote`.

### Addendum (2026-12-22): the listener's shutdown limit, refusal logging, key fetch and team-domain case (proposed engineering decision, `bs-4xw.24`)

Proposed, not decided by the maintainer. Found in the 2026-12-21 whole-project review; each is a
behaviour the earlier addenda left open.

- **Stop limit.** Stopping the listener, on shutdown or on a reload, is limited to one second
  (`RemoteMcpListener.StopLimit`). The host gives every hosted service one shared 5 s exit budget and
  the listener stops first, so a request that never finishes would otherwise leave the supervisor and
  rclone almost no time. After the limit the server is cut off and disposed. Shutdown marks the
  listener stopped before waiting for anything: a reload queued behind a stop that gave up starts
  nothing, and a start that was already running stops its server again.
- **Refusal logging.** A refused request is still logged at Warning by reason, but at most once per
  reason per minute, carrying the number it stood in for. A token that fails validation now says
  which check failed (signature, issuer, audience, expired, not yet valid). The log never holds the
  token, its claims, an email address or a key.
- **Key fetch.** Fetching the team's signing keys is no longer tied to the request that triggered it.
  One fetch runs at a time, bounded by a 10 s timeout, and concurrent requests wait for that fetch. A
  client that disconnects stops waiting and changes nothing: the cache and the once-a-minute limit on
  fetches behave as if it had stayed. Every failure still refuses the request.
- **Team domain case.** An `access_team_domain` with upper-case letters validated (a DNS name is
  case-insensitive, and the config tests accept it) and then refused every token, because the issuer
  is compared exactly and Access writes it in lower case. The listener now lower-cases the domain
  when it builds the issuer and the key address. The config file is still read as written, and
  validation is unchanged.
- **Host settings.** The listener's web host now fixes its environment name to Production and sets
  the MCP transport to stateless explicitly, instead of reading the first from
  `ASPNETCORE_ENVIRONMENT` / `DOTNET_ENVIRONMENT` and relying on the SDK's default for the second
  (stateless in `ModelContextProtocol.AspNetCore` 2.4.1).
- **Left as is.** `enabled = false` still has no effect while the config file has another error
  (the previous settings keep running, as for the rest of Bosun). A "stop remote access now" action
  that works regardless belongs to `bs-4xw.14`.

---

## ADR-025 — Mounts verify the SSH host key against the user's `known_hosts`

**Status:** Accepted (2026-11-09, maintainer decision, `bs-k9x`). The real-rclone check in
Consequences is still to be run.

**Context.** Found by the 2026-11-09 whole-project review. `RcloneRemoteProvisioner` gave each
`bosun-<key>` sftp remote `host`, `port`, `user`, `key_file` and `ask_password = false`, and no
`known_hosts_file`. Per rclone's documentation (not tested here), without that option the sftp
backend accepts any host key. Anything that answers at a host's address (a spoofed DNS answer, a
reused IP) would get a persistent drive mounted at login, could serve altered files, and would
receive the maintainer's writes. The Terminal profiles connect through `ssh.exe`, which does check
the key, so the two paths to the same host disagreed.

On the maintainer's machine (checked 2026-11-09, no host names recorded): `~\.ssh\known_hosts` has
22 entries, none hashed, using ed25519, ecdsa and rsa keys; `~\.ssh\config` sets
`StrictHostKeyChecking accept-new`, so connecting once through a Terminal profile adds an unknown
host's key and refuses a changed one.

**Decision.**

1. Every sftp remote Bosun provisions sets `known_hosts_file` to the user's
   `%USERPROFILE%\.ssh\known_hosts`, the file `ssh.exe` uses. Bosun writes the expanded absolute path
   (the provisioner is a point of use for path expansion). It is not a `hosts.toml` setting.
2. A host whose key is unknown, or does not match, is not mounted (I1). It gets its own visible
   failure reason, which tells the maintainer what to do: connect once through this host's Terminal
   profile (for an unknown key), or check the server and remove the old line (for a changed key).
   It is never reported as "unreachable".
3. If the `known_hosts` file does not exist, no host mounts, and the reason says so.
4. Bosun never writes to `known_hosts`. Adding a key stays a human act, through `ssh.exe`.

**Consequences.**

- A host that has never been reached through `ssh.exe` stops mounting until the maintainer connects
  to it once. That is the intended cost.
- Existing remotes are re-provisioned on the next start, because their parameters no longer match.
- *To be checked against real rclone, by the maintainer:* that every configured host still mounts,
  and that a wrong key is refused with the new reason. rclone uses Go's SSH library, which may treat
  a host with several key types in `known_hosts` differently from `ssh.exe`. If that check fails, this
  decision is reopened.

---

## ADR-026 — An automatic wake counts as a resume

**Status:** Accepted (2026-12-03, maintainer decision, `bs-4gv`, option A). The hardware check
(OPERATIONS T15) is still to be run.

**Context.** Found by the 2026-11-09 whole-project review. `Win32SystemEventSource` acted on
`Microsoft.Win32.SystemEvents.PowerModeChanged` alone. Windows sends `PBT_APMRESUMEAUTOMATIC` (0x12) on
every resume and follows it with `PBT_APMRESUMESUSPEND` only if a user is present; a wake from
Wake-on-LAN or a wake timer sends only 0x12 (Microsoft Learn, `PBT_APMRESUMEAUTOMATIC` and
`PBT_APMRESUMESUSPEND`). The review's claim that .NET raises `PowerModes.Resume` only for the second
was reasoned, not checked. It is now checked against the `dotnet/runtime` source
(`SystemEvents.OnPowerModeChanged`, identical in `main` at 9ebed97, `release/10.0` at bc2f6ac and
`release/8.0`): `PBT_APMSUSPEND` and `PBT_APMSTANDBY` map to `Suspend`, and `PBT_APMRESUMECRITICAL`,
`PBT_APMRESUMESUSPEND` and `PBT_APMRESUMESTANDBY` map to `Resume`. 0x12 falls to the default case and
raises nothing. So an unattended wake left Bosun in its suspended state, with nothing remounted and
nothing mounting (I8 holds the gate closed), until someone used the keyboard or mouse. That fails safe,
but ADR-024 wants the workstation useful while nobody is at it.

This machine reports S3 sleep and Hibernate and no Modern Standby (`powercfg /a`, 2026-12-03), so
`dotnet/runtime#123773` (Modern Standby) does not apply here.

**Decision.**

1. Keep `SystemEvents.PowerModeChanged` for `Suspend` and for its existing `Resume`. The suspend-unmount
   path (I8, ADR-023) does not change.
2. Add a second registration, behind the existing `ISystemEventRegistrar` seam, used for resume only:
   `PowerRegisterSuspendResumeNotification` (`powrprof.dll`, Windows 8 and later) with
   `DEVICE_NOTIFY_CALLBACK`. A `PBT_APMRESUMEAUTOMATIC` from its callback raises the same `Resume` the
   pipeline already handles. Every other value, including the callback's own `PBT_APMSUSPEND`, is
   ignored.
3. One wake yields exactly one `Resume`. A wake normally produces both 0x12 and a `SystemEvents`
   resume, on different threads, in either order, and the second can come minutes after the first
   (an unattended wake, then someone sits down). So the de-duplication is on state, not time:
   forwarding a resume from one source remembers that a duplicate from the other source may follow;
   that other source's next resume consumes the memory and is dropped. A `Suspend` clears both
   memories. It lives in `Win32SystemEventSource`, where the two sources already meet, so the
   supervisor and the adapter stay as they were.
4. A resume with nothing remembered is always forwarded, including one with no `Suspend` before it
   (Bosun missed the suspend, or a critical-battery suspension sent none), and two resumes from the same
   source with no `Suspend` between them. The resume path is a safe re-derivation (ADR-017), so a rare
   spare pass is cheap; a dropped one would leave drives unchecked.
5. A second `Suspend` while already suspended is forwarded unchanged. `MountSupervisor.SuspendAsync`
   treats it as harmless (pinned by `DoubleSuspendTests`).
6. If the registration fails (a non-zero return, or the entry point missing), Bosun logs a warning and
   runs on `SystemEvents` alone, exactly as before this decision. Startup never fails over it.

**Interop.** This is a third raw-interop file, `SystemEventIntegration/Interop/PowerSuspendResumeRegistration.cs`,
beside `NativeTcpTable.cs`/`NativeProcessInfo.cs` (ADR-001's `ISessionMonitor` interop) and
`Win32ProcessJob.cs` (ADR-020). There is no managed API for it. It is reached only through
`ISystemEventRegistrar.TryRegisterPowerBroadcast`; nothing else may call it. Signatures, from Microsoft
Learn (`powerbase.h`, `powrprof.h`) and the Windows SDK header for the constant's value:

```
DWORD PowerRegisterSuspendResumeNotification(DWORD Flags, HANDLE Recipient, PHPOWERNOTIFY RegistrationHandle);
DWORD PowerUnregisterSuspendResumeNotification(HPOWERNOTIFY RegistrationHandle);
ULONG DeviceNotifyCallbackRoutine(PVOID Context, ULONG Type, PVOID Setting);
typedef struct { PDEVICE_NOTIFY_CALLBACK_ROUTINE Callback; PVOID Context; } DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS;
#define DEVICE_NOTIFY_CALLBACK 2
```

`Flags` must be `DEVICE_NOTIFY_CALLBACK`, and `Recipient` is a pointer to the subscribe-parameters
structure. The callback runs on a system thread, so the delegate is held for the registration's whole
life, the callback returns at once and never lets an exception cross the native boundary, and
unregistering is done outside any lock the callback takes (it can wait for a callback in flight). If
unregistering fails, the delegate and the parameters block are left allocated on purpose.

**Consequences.**

- A wake with nobody at the machine is noticed within the time the supervisor needs to re-probe, not
  when the user next touches the keyboard.
- One extra log line per wake: `System event: automatic power resume (PBT_APMRESUMEAUTOMATIC)`, and
  `System event: power resume ignored (...)` for whichever report came second.
- Not verified on hardware: that 0x12 reaches the callback on this machine with nobody present, and
  that two reports of one wake arrive in the orders the tests assume. OPERATIONS T15 is the check.
- Not done: the callback's `PBT_APMSUSPEND` is not used. Routing suspend through it would change the
  I8 path for no gain here.
