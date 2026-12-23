# Bosun — Architecture

## 1. System context

Bosun does not implement SSH, SFTP, filesystem drivers, or terminal emulation.
It orchestrates four things that already exist:

```
        ┌──────────────────────────────────────────────┐
        │                   Bosun                      │
        │  (WPF tray app, user's interactive session)  │
        └───┬──────────┬─────────────┬─────────────┬───┘
            │          │             │             │
     writes │   HTTP   │      spawns │       reads │
   fragment │  rc API  │             │             │
            ▼          ▼             ▼             ▼
   ┌────────────┐ ┌─────────┐ ┌────────────┐ ┌──────────┐
   │  Windows   │ │ rclone  │ │  wt.exe /  │ │  Win32   │
   │  Terminal  │ │  rcd    │ │  ssh.exe   │ │ process  │
   │            │ │    ↓    │ │            │ │ + TCP    │
   │            │ │  WinFsp │ │            │ │  tables  │
   └────────────┘ └─────────┘ └────────────┘ └──────────┘
```

The reliability of Bosun is bounded by WinFsp and rclone. Bosun's job is to
never put those components in a state that harms the user — principally, to
never leave a mounted drive letter pointing at an unreachable host.

Since ADR-021 there is a fifth, independent concern: Claude Code sessions running
in Windows Terminal tabs. Bosun learns about them from a hook helper
(`bosun-claude-hook.exe`) that it ships inside a Claude Code plugin, and it
reopens them through `wt.exe` after a reboot or a Terminal exit. Nothing in that
path touches a mount, `rclone rcd`, or the supervisor.

**Status: mostly planned (bs-vqh).** Three pieces exist, and nothing calls the last
two yet: the `[claude_sessions]` settings, the `wt.exe` argument builder
(`WtRestoreArgumentBuilder`), and the process snapshot (`IProcessSnapshotSource`).
The hook helper, the plugin writer, the classifier and `ClaudeSessionService`
described here and in §2, §3 and §6 are the design, not code.

```
   Claude Code process ──hooks──► bosun-claude-hook.exe ──writes──► %LOCALAPPDATA%\Bosun\claude-sessions\*.json
                                                                                  │
   wt.exe new-tab ... claude --resume <id>  ◄──── Bosun (ClaudeSessionService) ◄──┘ reads, classifies, deletes
```

ADR-024 adds a sixth: starting and resuming Claude Code sessions from a Claude
conversation on another device. **It is partly built (bs-4xw)** and off unless
`[remote_sessions] enabled = true`; §3 says what exists.

## 2. Process model

**One process.** A WPF application with a main window, a tray icon, and an
in-process .NET Generic Host that starts and stops everything else. The supervisor
is a plain object whose loop `StartupOrchestrator` starts, not a
`BackgroundService`.

The window is optional, not incidental (**ADR-018**): Bosun starts to tray with
no window when launched at login, shows the window when launched by hand, and
hides rather than exits when the window is closed. The one override is first
run: when there is no `hosts.toml` (`ConfigReadinessState.AwaitingFirstRun`) the
window is shown whatever the launch context, once per process (`bs-ww9.1.3`,
ADR-012). `MainWindowController.ShouldShowOnStartup(context, configState)` holds
the rule; `App` passes it the orchestrator's config state and forwards later
readiness changes to `OnConfigStateObserved`, so a state that settles after the
UI is built still shows the window. With zero configured hosts the window shows
an empty-state panel (`HostsEmptyStateViewModel`): "No hosts configured yet", an
Add Host button, and the full path of `hosts.toml`. The panel is hidden when the
config did not load, because the banner explains that case. The tray icon is the
always-on surface and keeps every obligation ADR-012 gave it, because the window
is closed most of the time. The window's **Import...** button (`bs-coy8.3`, ADR-019
amendment) opens `ImportWindow`, a thin window over `ImportHostsController`, which holds
every decision: it reads one source (OpenSSH config, FileZilla, PuTTY, WinSCP, rclone,
Bitvise) only after the user picks it, lists the connections, runs `ssh -G` only for the
one OpenSSH name picked, and deals with a PuTTY key (`KeyLocationPolicy` holds the rule for
where a key may be read from and written). Its result pre-fills the ordinary new-host form;
the controller has no writer, so only that form's Save writes `hosts.toml`. Exactly one instance may run — a second launch
focuses the first and exits (`bs-2wa`), which is what keeps two supervisors from
racing for the same drive letters.

This is forced by a Windows constraint: **drive letters are scoped to a logon
session**. A Windows Service running as `SYSTEM` can mount `P:` successfully and
the user's Explorer will not see it. The supervisor therefore has to run as the
user, in the interactive session.

`rclone rcd` runs as a child process, started by Bosun at launch and stopped at
exit. Bosun talks to it over `http://127.0.0.1:<port>` and never spawns
`rclone mount` directly.

The child is assigned to a Win32 Job Object with `KILL_ON_JOB_CLOSE`, so the OS ends it when Bosun
dies for any reason (ADR-020 §1). Before each launch Bosun checks the rc port: a stale `rcd` of its
own is killed; any other holder is reported by PID and image path and never killed (ADR-020 §2).

```
Bosun.exe                      (single instance, named mutex — bs-2wa)
├── App (WPF, ShutdownMode=OnExplicitShutdown)
├── MainWindow  ── shown on manual launch and on first run, hidden at login; close hides
├── TrayIcon (H.NotifyIcon) ──► show/hide MainWindow, per-host actions, exit
└── IHost
    ├── StartupOrchestrator    : IHostedService    (starts what is listed below it, in order; ADR-012)
    │   ├── IHostConfigStore                       (load hosts.toml, or write the first-run template)
    │   ├── FragmentRewriteCoordinator             (Terminal fragment: now, and on every config change)
    │   ├── session.autostart Terminal tabs        (only when Windows started Bosun at login)
    │   ├── WinFsp detection
    │   ├── RcloneProcessService                   (owns rclone rcd lifetime and its liveness check)
    │   ├── RemoteProvisioningCoordinator          (requested, not awaited; §3)
    │   ├── MountSupervisor                        (the loop, §4)
    │   ├── ISystemEventSource                     (power/network/session hooks, through an adapter)
    │   └── ClaudeSessionService                   (ADR-021; planned)
    ├── RemoteMcpListener      : IHostedService    (ADR-024; listens only when [remote_sessions] is on)
    ├── SupervisorWatchdog     : IHostedService    (restarts Bosun if the supervisor loop dies or stalls)
    └── WatchdogRestartNotice  : IHostedService    (after such a restart, says so)
```

The four `IHostedService`s are registered in `Hosting/BosunHostFactory.cs`.
`RcloneProcessService` implements `IHostedService` too but is not registered as one:
the orchestrator starts it, so that it cannot run before the config is loaded.
`ISessionMonitor` is not a service, and nothing in the running app calls it today (§3).

`bosun-claude-hook.exe` (planned) is a separate, short-lived process started by Claude
Code, never by Bosun. It does not need Bosun to be running: records written while
Bosun is down are evaluated at its next start.

## 3. Component responsibilities

Where the code is. The folders not described further below are supporting parts whose
rules are in the ADR named.

| Folder under `src/Bosun/` | Holds |
|---|---|
| `Hosting/` | Composition root, startup order, remote provisioning, fragment rewrites (ADR-012) |
| `Configuration/` | Config model, parser, validator, `IHostConfigStore`, the single writer (ADR-019) |
| `Supervisor/` | `MountSupervisor` and its state machine (§4) |
| `Rclone/`, `Probe/` | rc client, `rclone rcd` process, remotes; the probes |
| `Terminal/` | Fragment generator and writer |
| `SessionMonitor/` | `ssh.exe` and process enumeration |
| `SystemEventIntegration/` | Power, network and session-lock events |
| `Health/`, `Status/` | The application-wide health model (ADR-020 Decision 4); the per-host rows |
| `Watchdog/`, `Repair/`, `Diagnostics/` | Loop watchdog, repair commands, *Copy diagnostics* (ADR-020) |
| `Import/` | Importers for other tools' saved connections (ADR-019 amendment) |
| `RemoteAccess/` | The listener that serves `src/Bosun.Remote/` (ADR-024) |
| `ClaudeSessions/` | The `wt.exe` argument builder (ADR-021) |
| `UI/`, `Logging/` | Window, tray, host editor, autostart; logging helpers |

### `IHostConfigStore`
Loads and watches `%LOCALAPPDATA%\Bosun\hosts.toml` (ADR-012 Decision 4). Emits a
change event on write. Validates
drive-letter collisions and duplicate host names at load time; refuses to apply
an invalid config rather than partially applying it.

When a reload fails it keeps serving the last good config, raises `ConfigReloadFailed`,
and records the failure until a later reload succeeds. Bosun logs the errors and shows them
as the `config.reload-failed` health issue (bs-kj5); `IHostConfigWriter` refuses to save or
delete while the file on disk has failed its last reload (ADR-019, bs-kj5 amendment).

A file that loads can still hold tables or keys the model does not map (a misspelt key). Those are
accepted, not errors: the store lists them as `UnknownKeys` (path and line), Bosun logs one warning
per load and shows the Degraded `config.unknown-keys` health issue, and `IHostConfigWriter` refuses
to save or delete while there are any, because a save rewrites the file from the model and would drop
them (ADR-019, bs-0vp amendment).

The store keeps the exact text `Current` was built from. A reload that reads the same text is not a
change (this is how Bosun's own write, and every extra event a rename-over raises, is ignored). The
watcher reports renames and deletes as well as writes, because editors, and Bosun itself, save by
renaming a temp file over `hosts.toml` (bs-425x). `IHostConfigWriter` also compares the file on disk
with that text before it writes, and refuses if they differ, whether or not an event arrived. Each
successful save replaces the file with `File.Replace`, which keeps the file it replaces as
`hosts.toml.bak` (one backup, replaced on each successful save); if the backup cannot be kept the save
is refused, and the disk is looked at again before every attempt (ADR-019, bs-425x amendment).

### `IRcloneClient`
Thin typed wrapper over the rclone rc HTTP API. The endpoints in use:

| Endpoint | Purpose |
|---|---|
| `core/version` | Startup health check; the gate before a re-derivation (ADR-017) |
| `rc/noopauth` | Liveness check of a running rcd, every 30 s; 3 failures in a row restart it (ADR-020, `bs-u68d`) |
| `config/create`, `config/get` | Ensure an sftp remote exists per host |
| `mount/mount` | Mount a remote at a drive letter |
| `mount/unmount` | Unmount |
| `mount/listmounts` | Reconcile actual state against intended state |
| `operations/list` | Pre-mount deep probe — lists the mount's own fs string (`bosun-<key>:<remote_path>`), so it verifies SFTP works and that `remote_path` exists, not just TCP |
| `vfs/refresh` | Mounted deep probe — re-reads the root of the mount's own VFS (no `dir`, not recursive), through the mount's own connections (ADR-016, 2026-11-22 amendment) |
| `vfs/list`, `vfs/stats`, `vfs/queue` | Idle-unmount activity and upload safety for on-demand hosts (§4 rule 7). Read-only; never `inUse` |

### `IProbe`
Two levels:

- **Shallow** — TCP connect to `host:port`, 5s timeout. Cheap. This is the
  recurring liveness check.
- **Deep** — proves authentication and the SFTP subsystem work, and does so
  through **the mount's own fs string**, `bosun-<key>:<remote_path>` (one helper,
  `RcloneRemoteNaming.MountFsFor`, builds it for `mount/mount` and both probes),
  never through the remote root. rcd keeps one `Fs`, and so one pool of SSH
  connections, per fs string; a probe that names any other string logs in afresh
  and can succeed while every connection the mount holds is dead. Two forms:
  - **Before a mount** (`IProbe.ProbeDeepAsync`): `operations/list` on that
    string, depth 1. Run once before each transition into `Mounting` (§4 rule
    2). Because it lists the mount's own directory, it also fails when
    `remote_path` does not exist, and the failure reason says so.
  - **On a `Mounted` host** (`IProbe.ProbeMountedAsync`): `vfs/refresh` of that
    VFS's root directory, not recursive, on its own recurring (slower) cadence
    — see §4 rule 3a and ADR-016 — and as the forced probe after a resume or
    network change (ADR-017). `vfs/refresh` reports a directory it could not
    read as an error string inside an HTTP 200 body; `RcloneClient` treats
    that, a missing result for the root, a timeout and any other error as a
    failure. Only the pre-mount probe ever authorises a mount.
  Neither form touches the drive letter.

TCP success does not imply SFTP success. Never mount on a shallow probe alone —
and, symmetrically, a shallow probe continuing to succeed on a `Mounted` host
does not imply the mount is still alive: the TCP-level host can stay reachable
after the SSH channel underneath the mount has died (a sleep/resume cycle, a
network blip too short to trip the shallow-failure threshold but long enough to
kill the channel). That is what the deep probe on `Mounted` hosts exists to
catch, and it is why it is a *second*, independent probe rather than a
replacement for the shallow one.

Probe scheduling depends on state, not only on configuration: an idle host may
be left unpolled, a **mounted** host never is — for either probe. See §4 rule 3
/ rule 3a and ADR-011 / ADR-016.

### `IMountSupervisor`
Owns the state machine in §4. The only component permitted to call
`mount/mount` and `mount/unmount`.

### Provisioning the rclone remotes (`bs-dh6n`)
`RemoteProvisioningCoordinator` (in `StartupOrchestrator`'s wiring) is the only caller of
`IRcloneRemoteProvisioner`. Startup, an rclone recovery, a config change, a resume and its own
retry timer all go through it, always from the store's current config. A pass sends its calls and
returns; it does not wait for them, so no call, and no host, delays another. A request for
everything stops the waits of the passes already under way (the calls themselves are not
cancelled: rcd may still apply them); a request for what is missing (resume, retry) only touches
hosts not known to match. Each call settles itself. A host is confirmed only when no other call
for it that writes something different was open at any moment between this call's start and its
return (recorded as calls start); otherwise it is read back by a call that ran alone once the last
one has returned. A call whose outcome is unknown (a timeout, a cancellation, a connection that
broke after the request went out), from whatever rcd it was sent to, keeps the host unconfirmed for
30 seconds after it returned. The one exception is a connection that broke because the rcd it went to
is gone: the call was sent while rcd was healthy, and rcd has since stopped being so or been replaced. What it learns goes into the `RemoteLedger` that `MountSupervisor`
reads (§4 rule 1a): a host is mounted when its own remote is confirmed, and startup and an rclone
recovery do not wait for the slowest host before that can happen. Failures are retried per host on
`global.backoff_seconds`, on the injected clock; any other request restarts that ladder. It never
holds the supervisor's channel. (ADR-012's amendments of 2026-12-21.)

### `IFragmentWriter`
Serialises the host list to Windows Terminal's fragment schema at
`%LOCALAPPDATA%\Microsoft\Windows Terminal\Fragments\Bosun\bosun.json`.

The path was verified against Microsoft Learn and is recorded in full — with the
all-users alternative, the UUIDv5 profile-GUID derivation, and Terminal's silent
fragment-failure behaviour — in ADR-006's amendment. Note the `Microsoft\`
segment. The Store-vs-unpackaged distinction an earlier version of this section
warned about does not apply to Bosun; ADR-006 explains why.

Each host becomes a profile whose `commandline` is one of these, wrapped in a
reconnect loop (a `cmd.exe` command line, not a script file) if
`session.reconnect = true`:

```
ssh -i "<identity_file>" -p <port> -- <user>@<hostname>                              # tmux = false
ssh -t -i "<identity_file>" -p <port> -- <user>@<hostname> tmux new -A -s <session>   # tmux = true
```

The four connection fields come straight from the host's `hosts.toml` entry — the
same four the Add Host dialog collects. No `~/.ssh/config` alias is required.

This reverses ADR-013's original Decision 1, which emitted the bare config key as
an `ssh_config` alias; see **ADR-013 Amendment 1** for why that failed in practice
and why `ProxyJump` still works without it. The config key remains Bosun's
identity — it is still the profile GUID's hash input — but it is no longer a
network name.

Bosun emits an explicit profile `guid`, derived from the config key rather than
letting Terminal derive one from `display_name` — otherwise renaming a host
silently orphans the user's per-profile customisation. Also ADR-013.

`FragmentRewriteCoordinator` keeps the file current: one loop writes one config at a time, reading
the store's current config at each write, so the file ends as the newest config whatever order
changes arrived in. A write that fails is retried on `global.backoff_seconds` and reported
(`Fault`, shown through `StartupReadiness`) until one succeeds (`bs-dh6n`).

### `ISessionMonitor`
Enumerates `ssh.exe` processes, resolves their command lines via CIM, and
correlates them to configured hosts. Cross-references `GetExtendedTcpTable` for
socket state. Keep the P/Invoke behind the interface and fake it in tests.

**Nothing uses it today.** The window's session count was its only consumer and was removed
(`bs-jifz`), because reading it could stall the window and tray. The component is kept, and
registered, for whatever shows sessions next.

Raw interop in `src/Bosun` is in six files, each behind an interface or a small class of
its own: `SessionMonitor/Interop/NativeProcessInfo.cs` and `NativeTcpTable.cs`,
`SystemEventIntegration/Interop/PowerSuspendResumeRegistration.cs` (ADR-026),
`Rclone/Process/Interop/Win32ProcessJob.cs` (ADR-020), `UI/Autostart/RegistryAutostartStore.cs`
and `UI/Win32MonitorEnumerator.cs`.

### Claude Code session restore (ADR-021)

Mostly planned (bs-vqh). Of the five parts below only the `wt.exe` argument builder is
built. The process snapshot that `ClaudeSessionService` will use is built too
(`IProcessSnapshotSource`), with no caller yet. Each part is behind its own seam:

| Part | Responsibility | Tested with |
|---|---|---|
| `bosun-claude-hook.exe` (`src/Bosun.ClaudeHook/`) | Hook payload on stdin, plus its own parent chain, environment and token, becomes one record file (ADR-021 Decision 4). Never writes stdout; exits 0 on every path within an internal deadline. Its P/Invoke lives in one file of its own. | A pure mapping function from (payload, environment, process facts) to record; no real files |
| `IClaudePluginWriter` | Generates the `bosun` directory marketplace and the `bosun-claude-sessions` plugin (`plugin.json`, `hooks/hooks.json` in exec form with `${CLAUDE_PLUGIN_ROOT}` and a `timeout` per hook, the helper under a versioned file name) in `%LOCALAPPDATA%\Bosun\claude-plugin\`. Rewrites only when the content changed, atomically, like `IFragmentWriter`. | A temp directory |
| `ClaudeSessionClassifier` | Pure function: records, a live-process snapshot (PID, creation time, image), the current logon session, whether the session is ending, and the clock in; one outcome per record out, per ADR-021 Decision 5. | Exhaustive table tests, written independently by `test-author` |
| `wt.exe` argument builder | Pure function from dispatched records to one `wt.exe` argument list (ADR-021 Decision 6). | Quoting tests: paths with spaces, a `;` in a path (Terminal treats a bare `;` as a subcommand separator), each tab root's keep-open form, a tab root that is Claude Code itself, a missing profile ID |
| `ClaudeSessionService` | Started and stopped by `StartupOrchestrator`. Timer; process snapshot through `ISessionMonitor`'s interop layer; the startup restore step; detection of a newly launched `WindowsTerminal.exe` for pending restores; dispatch, confirmation and timeout; record deletion; the restore toast; the window's session list and "not reporting" state (Decision 9). Every tick is wrapped so a fault reports into the health model (ADR-020 §4) instead of escaping. Restore goes through `IExternalLauncher`. | Fakes for the snapshot, the clock, the records store and the launcher |

### Remote sessions (ADR-024)

Partly built (bs-4xw). Off unless `[remote_sessions] enabled = true`.

| Built | Not built |
|---|---|
| `src/Bosun.Remote/`: the tool framework (`ToolRegistry`, `RemoteToolCatalog`), `DevelopmentAreaGuard` (which paths a tool may act on), and the MCP server with its Cloudflare Access token check (`RemoteMcpServer`, `AccessTokenVerifier`) | Any tool: `RemoteToolCatalog` creates an empty list |
| `RemoteAccess/RemoteMcpListener`: starts that server on loopback only, and reports a failure into the health model | The pseudo console that will run Claude Code, and everything in ADR-024 that depends on it |
| The `[remote_sessions]` settings | Any setup of the Cloudflare Tunnel or the connector |

Nothing in it touches a mount or the supervisor.

### `ISystemEventSource`
Wraps three .NET event sources:

| Event | Reaction |
|---|---|
| `PowerModeChanged` → `Suspend` | Unmount all, enter `Suspended`; **no mount happens while suspended** (§4 rule 5) |
| `PowerModeChanged` → `Resume` | **Re-derive** (below) |
| `PBT_APMRESUMEAUTOMATIC` (0x12, raw broadcast) → `Resume` | The same `Resume`, for a wake with nobody at the machine (ADR-026) |
| `NetworkAddressChanged` | **Re-derive** (below) |
| `SessionSwitch` → `SessionLock` | No action (v1); reserved |

**An automatic wake is a resume too** (ADR-026, `bs-4gv`). `SystemEvents` raises `Resume` for
`PBT_APMRESUMESUSPEND`, which Windows sends only once a user is present; a wake from Wake-on-LAN
or a wake timer sends only `PBT_APMRESUMEAUTOMATIC` and `SystemEvents` raises nothing for it.
`Win32SystemEventSource` therefore also registers for the raw broadcasts
(`PowerRegisterSuspendResumeNotification`, behind `ISystemEventRegistrar`) and turns 0x12, and
only 0x12, into the same `Resume`. Suspend is still `SystemEvents`' alone. One wake yields exactly
one `Resume` however the two reports interleave: the source remembers which report it forwarded,
and drops the other source's duplicate of it; a `Suspend` clears that memory. A resume with
nothing remembered is always forwarded, including one with no `Suspend` before it, because a
spare re-derivation is cheap and a dropped one leaves drives unchecked. If the registration
fails, Bosun logs it and runs on `SystemEvents` alone.

**Re-derive**, per ADR-017: after any power or network transition the supervisor
does not trust its own mounted state. It reconciles against `mount/listmounts`
first, then force-probes every host still `Mounted` with **both** the shallow and
the deep probe, then re-probes everything else immediately, bypassing backoff.

Resume and network change take the *same* path. An earlier version of this table
gave resume the weaker treatment; that asymmetry was backwards — a network change
means the path to the host may have altered, a resume means everything may have,
including `rclone rcd` and WinFsp themselves — and it is what let `bs-brv` look
correct in review.

**The network-change event is debounced, and the debounce is bounded**
(`Win32SystemEventSource`; `bs-u4a` item 2). Windows raises
`NetworkAddressChanged` several times for one physical transition (adapter down,
DHCP, adapter up), so the source coalesces a burst into one event. Two fixed
numbers govern it; neither is configurable:

| Number | Value | Meaning |
|---|---|---|
| Quiet period | 750 ms | The event fires once no further raw event has arrived for this long (trailing edge: each raw event restarts the window). |
| Maximum deferral | 5 s | The event fires **at the latest** 5 s after the *first* raw event of a burst, however many more arrive. |

So "re-probe all immediately" in the table above means 750 ms after the network
settles, or 5 s after it started changing if it never settles. Without the cap a
link flapping faster than the quiet period would defer the event indefinitely —
and a network interruption is one of the two failure modes the project exists
for. A burst begins with the first raw event after the previous public event;
firing ends it, so the next raw event starts a new burst with a fresh 5 s.

Re-derivation is gated on `rclone rcd` answering `core/version`. If it does not,
nothing is reconciled or drained; the supervisor waits for the ordinary cadence
rather than acting on state it cannot verify.

The suspend handler must complete quickly. Windows does not wait indefinitely:
Microsoft's `PBT_APMSUSPEND` reference says "The system allows approximately two
seconds for an application to handle this notification. If an application is
still performing operations after its time allotment has expired, the system may
interrupt the application"
(<https://learn.microsoft.com/en-us/windows/win32/power/pbt-apmsuspend>).
`global.suspend_unmount_timeout_seconds` therefore defaults to **3** (`bs-ajh`):
the documented two seconds plus one second of headroom. A longer default would
only hold `SystemEvents`' single notification thread past the point Windows
stops waiting. Issue unmounts with that short timeout and accept that a forced
unmount may be needed on resume — that is what re-derivation is for, and it is
now implemented rather than aspirational.

**A suspend does not wait for routine checks** (ADR-023, `bs-4in`). The supervisor's
channel runs one action at a time, so a suspend queued behind a hung probe or
`vfs/stats` call would miss that budget. `SuspendAsync` therefore does three things
on the *caller's* thread, which in production is this same `SystemEvents` thread,
before it queues itself, and in this order: it records its arrival time, it counts
itself as pending (which closes the mount gate of rule 5 at once), and it cancels the
recurring tick that is running (and the post-mount VFS baseline sample, if one is in
flight). It does only that — it increments a counter and
cancels a token (`CancelAsync`, so no callback runs on this thread) — and it never
throws or blocks. Only the five recurring timer callbacks can be cancelled this way
(idle probe, mounted shallow probe with its VFS sample, mounted deep probe, idle-unmount
fire, reconciliation tick); a drain, a `mount/mount` already sent, a command and the
probe of an enable run to completion (a command that works through several hosts stops
before it starts the next one, §4 rule 5), and the race against the budget above remains
the backstop for them. A cancelled tick's result is thrown away, never counted as a failure
(§4 rule 5).

**When the supervisor faults during suspend** (`bs-3al`; `bs-u4a` item 5). The
suspend handler runs on `Microsoft.Win32.SystemEvents`' single notification
thread, which has no `catch` above it: an exception that escaped the handler
would terminate the process, and a dead process never runs resume-side
re-derivation. So the handler never throws. `SuspendAsync` can fault — the
supervisor's channel re-surfaces any exception raised while it drains as a
faulted task — and the adapter handles that without rethrowing:

- Fault *inside* the budget: logged at error level with the exception, and the
  handler returns to Windows at once. It does not retry and does not compensate.
- Budget elapsed first: logged as a warning, and the handler returns. The
  in-flight call is left running; if it faults later, that is logged at error
  level too rather than left as an unobserved task exception.
- The same holds for resume and network change, which are fire-and-forget: a
  faulted call is logged and nothing more.

Whatever the faulted suspend did not unmount is recovered on resume by
re-derivation (ADR-017), which is why that path is not optional. A fault is
visible in the log only; the suspend handler does not report it into the health
model. If the container cannot construct the supervisor at all (`bs-4js`), no
system-event subscription is made: `StartupOrchestrator` creates the adapter only
once the supervisor object exists, and the inert stand-in used otherwise mounts
nothing, so there is nothing to unmount. (A supervisor that was constructed but
whose initial `StartAsync` failed *is* subscribed, and a suspend then sweeps whatever
that supervisor holds.)

The adapter is subscribed *before* the supervisor's `StartAsync` is awaited, not after it (`bs-k4yc`, ADR-012's
amendment of 2026-12-21). `StartAsync` probes the hosts one after another and holds the supervisor's channel for the
whole time, so anything subscribed afterwards missed a suspend that arrived during it. The orchestrator builds the
adapter, queues the start, and only then starts the source, so an event is always queued behind the start. A suspend that
arrives during it closes the I8 gate at once and nothing mounts from then on; what is already up is drained as soon as the
start releases the channel, which can be later than the suspend budget if the start is inside a probe or mount call that
cannot be cancelled. The amendment gives the exact window. Config reloads and rclone's status changes follow the same rule.

### Tray notifications

The tray raises a balloon (through `TrayIconController.ShowBalloon`, the one place a balloon
is shown) for two things:

- **A mounted drive lost without anyone asking for it** (`UnexpectedUnmountDetector`).
  Decided by the typed `DrainCause` on the `Mounted -> Draining` transition, never by the
  trigger text. Only `DrainCause.Automatic` toasts: a shallow-probe or deep-probe failure
  threshold, a forced deep-probe failure after a power or network transition, or
  reconciliation drift. Silent, but still logged and shown in the window: `UserUnmount`,
  `Suspend`, `IdleTimeout` (the on-demand idle timer), `Repair` (the user's "Unmount all and
  re-probe"), `ConfigChanged` and `ConfigRemoved` (a host edit or removal),
  `MountFailure` (an attempt that never reached `Mounted`), and `RemoteNotReady` (an
  attempt abandoned because the rclone remote was not confirmed, §4 rule 1a).
  Decided 2026-11-01 (bs-p97).
  Also silent: drives dropped by the reconciliation after a user "Restart rclone" (bs-z9e).
  `RepairCommands` calls `IMountSupervisor.NoteUserRequestedRcloneRestart` just before the
  restart and `NoteRcloneRestartFinished` when it returns, however it ends. While the mark is
  held, those drains are recorded as `Repair`. It ends at the first completed post-restart
  reconciliation, whenever that comes (a real restart reports healthy before it returns), or,
  failing that, 2 minutes after the restart finished. It has no time limit while the restart is
  still running (bs-zhj1: a slow restart must not outlast it). Bosun's own automatic
  restarts (bs-7nc, bs-92d) set and close the same mark. A crash restart never sets it, so it
  still toasts.
- **Bosun entering a Faulted state** (`DegradedStateNotifier`, bs-ww9.1.1; ADR-012's channel
  table). One balloon, titled "Bosun" with the issue's title as text, when a Faulted issue
  code newly appears on `IAppHealth`. Degraded issues never toast. A code that stays Faulted
  does not toast again; it can only after it has cleared (or dropped to Degraded) and come
  back. While `AppHealth.IsStarting` is true nothing is raised, and a fault seen then is
  toasted once when that ends (confirmed by the maintainer 2026-11-02). The always-on surface remains the tray icon (ADR-012
  Decision 3); the toast is the one-shot.

## 4. The mount state machine

One instance per configured host. This is the core of the application; get it
right before building any UI.

```
                     ┌──────────┐
       ┌────────────►│ Disabled │◄───── mode set to "none", or host removed
       │             └────┬─────┘       (from Ready or Unreachable)
       │                  │ enable
       │                  ▼
       │             ┌──────────┐  probe fail   ┌─────────────┐
       │             │ Probing  ├──────────────►│ Unreachable │
       │             └────┬─────┘               └───┬─────▲───┘
       │                  │ probe ok                │     │
       │                  ▼            probe ok     │     │ probe fail
       │             ┌──────────┐◄──────────────────┘     │
       │             │  Ready   ├─────────────────────────┘
       │             └────┬─────┘
       │                  │ mount requested
       │                  │ (persistent: automatic, on-demand: user action)
       │                  ▼
       │             ┌──────────┐  deep probe or mount fails
       │             │ Mounting ├───────────────┐
       │             └────┬─────┘               │
       │                  │ mount ok            │
       │                  ▼                     │
       │             ┌──────────┐               │
       │             │ Mounted  │               │
       │             └────┬─────┘               │
       │                  │ N probe failures    │
       │                  │ / idle timeout      │
       │                  │ / suspend           │
       │                  │ / user unmount      │
       │                  ▼                     │
       │             ┌──────────┐               │
       └─────────────┤ Draining │◄──────────────┘
  unmount confirmed  └──────────┘
```

This is the whole table (`MountSupervisor.AllowedTransitions`). Any other change throws.

| From | To |
|---|---|
| `Disabled` | `Probing` |
| `Probing` | `Ready`, `Unreachable` |
| `Ready` | `Mounting`, `Unreachable`, `Disabled` |
| `Unreachable` | `Ready`, `Disabled` |
| `Mounting` | `Mounted`, `Draining` |
| `Mounted` | `Draining` |
| `Draining` | `Disabled` |

A drain always ends in `Disabled`. A host that should keep being supervised is then enabled
again, which takes it through `Probing`. There is one exception to the table: at startup, a
mount that survived from an earlier run is adopted, `Disabled → Mounted`, because the drive is
already up (Reconciliation, §6).

### Transition rules

1. `Mounting` is reachable **only** from `Ready`. There is no path from
   `Unreachable` or `Probing` directly to `Mounting`. (Invariant I1.)

   Entering `Mounting` also requires that **no other host is `Draining` at the same drive
   letter** (`bs-7nc`). A drain retries its unmount by letter alone and checks
   `mount/listmounts` by letter alone, so a new mount at that letter could be unmounted by
   the other host's next retry, or be taken for the old mount. A host that is refused
   stays `Ready` (a guard, not a transition); a persistent one is retried when that drain
   completes, and an on-demand mount request is refused with the reason. The configuration
   validator already forbids two hosts sharing a letter; this closes the window while an
   edit moves one host's letter to another's and the first drain has not finished.
1a. **Entering `Mounting` also requires that the host's rclone remote is known to match
   the definition the supervisor holds for the host** (`bs-dh6n`, ADR-012's amendment of
   2026-12-21). The remote `bosun-<key>` carries the hostname, port, user and identity
   file; if its rewrite failed after an edit, the probe would reach the new machine while
   the mount served the old one. A `RemoteLedger`, written by the provisioning path and read
   fresh by the supervisor (not delivered as a command, which could arrive after the
   decision it was meant for), says which definition each remote is confirmed for. The
   check is in `TryBeginMountAsync`, so it covers every route: the persistent auto-mount,
   the retry, resume, a network change, a tier change, the remount record and an on-demand
   click (which fails loudly with the reason). It is made before the deep probe and again
   right before `mount/mount`; a mount abandoned at the second check takes
   `Mounting -> Draining` (`DrainCause.RemoteNotReady`), counts no failure and spends no
   backoff, and an ADR-022 remount record held by the attempt is put back with its
   original deadline. A refusal before `Mounting` leaves the host in `Ready` (a guard, not a
   transition); the ledger confirming the host brings a persistent one back without user
   action, and a remount record is kept while the remote is the obstacle. A host that is
   already mounted and whose definition has not changed is not drained because
   re-provisioning failed; one whose connection details changed is drained, then mounted
   again once the new definition is confirmed. Both checks, the one before the deep probe and the one right before `mount/mount`,
   refuse an unconfirmed host whatever rclone reports (its status can lag a process that
   already answers); the first is also what makes an abandoned attempt rest in `Ready` instead
   of beginning again. A host is confirmed only when no earlier write for its remote could still land
   (the provisioning section in §3).

2. Entering `Mounting` triggers a deep probe (`operations/list` on the mount's
   own fs string, §3 `IProbe`). Deep probe failure routes to `Draining`, not to
   `Mounted`.

2a. **A confirmed `mount/mount` is not yet `Mounted`: the drive must read back as
    a network drive (Invariant I7, `bs-dtk`).** Once `mount/mount` returns, the
    supervisor reads the drive's type through `IDriveTypeReader` (production:
    `new DriveInfo(letter).DriveType`; pure BCL, no P/Invoke). Only
    `DriveType.Network` proceeds to `Mounted` (the verified baseline for a
    correct `--network-mode` mount is `Network` with `DriveFormat` `FUSE-rclone`).
    Anything else (`Fixed`, `Removable`, `NoRootDirectory`, `Unknown`, ...) or a
    read that throws is treated as a **failed mount**: `Mounting -> Draining`,
    the existing mount-failure edge (no new transition), then `mount/unmount`
    through the supervisor. A drive presented as a fixed disk makes Explorer
    behave pathologically, so the supervisor does not keep it. The reason is
    recorded in `LastMountFailureReason` and counted in `ConsecutiveMountFailures`,
    which is the route ADR-012 Decision 3 already uses for a host that answers TCP
    but cannot be mounted: the window row reads "mount failed N times; last error:
    ...", and a persistent host puts the tray icon in the error state. The retry
    is paced on the mount-retry ladder (see Backoff), not immediate.

    **Host-key refusals (ADR-025, `bs-k9x`) take the same edge.** Every sftp
    remote carries `known_hosts_file`, so rclone refuses a key that is unknown, that
    does not match, or whose `known_hosts` file is missing. Such a refusal arrives as
    a deep-probe failure entering `Mounting` (or, rarely, a `mount/mount` failure) and
    is handled exactly like any other: `Mounting -> Draining`, counted, retried on the
    mount-retry ladder, never `Mounted`. `HostKeyFailure.Classify` recognises it in the
    error text; `LastMountFailureReason` then holds the user-facing sentence and
    `LastMountFailureHostKey` says which case, so the window row shows that sentence
    instead of "mount failed N times; last error: ...", and never "unreachable" (the
    host answered). No new state and no new route into `Mounting`.

    The check **fails closed**: a read that throws, or `NoRootDirectory` straight
    after a successful `mount/mount`, cannot be shown to satisfy I7, so it drains
    like any other mismatch, with a distinct reason ("could not verify ...",
    "does not exist"). Only the type is read, never `DriveFormat`, `IsReady` or
    the size, because those touch the volume (see rule 3a). It applies to the
    mount this supervisor just made; a mount adopted at startup
    (Reconciliation) is not re-checked.
3. While `Mounted`, a host is **always** shallow-probed, whatever
   `probe.interval_seconds` says. The effective mounted interval is:

   ```
   interval_seconds > 0  →  min(interval_seconds, global.mounted_probe_interval_seconds)
   interval_seconds == 0 →  global.mounted_probe_interval_seconds
   ```

   `failures_before_unmount` consecutive failures (default 3) → `Draining`.

   `probe.interval_seconds = 0` means "do not poll this host while it is idle"
   (ADR-008). It must never mean "do not poll it while it is mounted": a mounted
   host that is not probed can never accumulate failures, never reaches
   `Draining`, and leaves a drive letter pointing at a dead host — the exact
   failure this project exists to prevent (Invariant I2). The upper clamp exists
   for the same reason: a host configured with a long idle interval must not
   inherit an unbounded unmount latency once mounted. See ADR-011.

3a. While `Mounted`, a host is **also** deep-probed (`vfs/refresh` on the mount's
    own VFS, through the mount's own connections; §3 `IProbe`), on its
    own cadence: `global.mounted_deep_probe_interval_seconds` (default 300),
    independent of and slower than the shallow cadence in rule 3. Shallow
    success alone is not evidence the mount is alive (§3) — only the deep probe
    proves the SSH channel underneath the mount still works. Deep-probe
    failures accumulate on their **own counter**, `ConsecutiveDeepProbeFailures`
    — never the shallow probe's `ConsecutiveMountedFailures` — and drain after
    a fixed **2** consecutive deep-probe failures, a threshold deliberately
    smaller than the configurable `failures_before_unmount` (default 3): a
    dead-mount signal from `vfs/refresh` is stronger evidence than a TCP
    timeout, so it should not need as many consecutive confirmations. A
    deep-probe success resets `ConsecutiveDeepProbeFailures` to zero,
    independently of whatever the shallow counter reads. The two counters are
    kept structurally separate — not merely started at zero independently —
    because the two probes fire on independent timers that can land on the
    same tick (the shipped defaults, 60s shallow / 300s deep, coincide exactly
    every 5th shallow tick for the life of every mount): sharing one counter
    between them makes the outcome of that coincidence depend on which of the
    two timer continuations happens to be processed first, an order-dependent
    race rather than a deterministic policy. Never implemented by enumerating
    the drive letter (`DriveInfo`, `Directory.GetFiles`, etc.) — that is
    precisely the call that can hang (the one exception is rule 2a's single
    `DriveInfo.DriveType` read, taken once right after `mount/mount` succeeded
    against a host that has just passed its deep probe, never on the recurring
    probe path), and the supervisor's channel is globally
    serialised (see `MountSupervisor`'s class remarks), so one hung enumeration
    would stall every host, not just this one. See ADR-016.
4. `Draining` calls `mount/unmount`. If unmount does not confirm within the
   timeout, escalate to a forced unmount, then verify against `mount/listmounts`.
   Never leave the state machine believing a drive is gone when it is not.

   **A drain that stays stuck gets one rclone restart** (`bs-7nc`; the maintainer's
   decision of 2026-12-04, recorded in ADR-020's amendment). The forced unmount is the
   last thing the supervisor itself can do, and an `rclone rcd` stuck holding its mount
   lock passes both of Bosun's liveness checks (`rc/noopauth` is answered without that
   lock, and the watchdog sees a busy loop, not a stalled one). So a drain that has
   escalated and is still listed by `mount/listmounts` **2 minutes** later (counted from
   the escalation, and not across a sleep) makes the supervisor ask for **one** restart
   of rcd through the same path as *Repair > Restart rclone*, and raise the
   `mount.drain-stuck` health issue naming the drive. The request is fired off the
   supervisor channel and never awaited there (the restart ends in
   `OnRcloneRestartedAsync`, which waits for the channel). One restart serves every
   drain under way; a drain still unconfirmed afterwards is not restarted again (it
   keeps its 5-second retries and the issue); and no second automatic restart is
   requested within 10 minutes of the last. None is requested while a suspend is
   pending or in force (rule 5, Invariant I8). **No state or transition is added:** the
   host stays `Draining`, and leaves it for `Disabled` **only** when `mount/listmounts`
   confirms the drive gone, which after a restart is the next retry. The issue clears
   at that point.

   **The same restart for rcd's mount calls stuck with no drain under way**
   (`bs-92d`; the maintainer's decision of 2026-12-06, ADR-020's second amendment).
   The mount lock (`bs-6lu`, below) can be held while no host is draining, so the
   rule above never fires and mounted drives look fine. Then the reconciliation's
   `mount/listmounts` times out on every tick. After **3 consecutive** such
   timeouts the supervisor raises the Degraded `rclone.mount-calls-stuck` health
   issue and asks for **one** restart through the same path. A failure that is not a
   timeout resets the count; only a `mount/listmounts` that answers ends the episode
   and clears the issue. It shares the 10-minute limit with the stuck-drain
   restart (one record of the last automatic restart), restarts once per episode,
   and does nothing while a suspend is pending or in force (rule 5, Invariant I8).
   A timeout is not counted while any host is `Draining`: a stuck drain is the
   rule above's case, with its own 2-minute wait and restart, and the count
   starts again once no host is draining. No state or transition is added.
5. On suspend, every host in `Mounted` or `Mounting` goes to `Draining`, then
   `Disabled`.

   **Unmount all, then verify** (`bs-5o4`; the maintainer's decision of
   2026-11-02, recorded in ADR-023's amendment). The suspend moves *every* such
   host to `Draining` first, with no rc call. It then sends every
   `mount/unmount` together — all requests are started before any is awaited,
   each with its own 30 s call timeout — and only afterwards verifies: one
   `mount/listmounts` covers all hosts, and a host the table no longer lists
   completes its drain (rule 4: the unmount call's own result is never proof). A
   host still listed whose budget has run out is escalated, again all together,
   with one more `mount/listmounts`; one not yet due, or still unconfirmed,
   retries on its own per-host timer as after any single drain step. Each host
   keeps its own `Draining` state, escalation flag and deadline; there is no new
   state or transition. A failed request on one host does not stop the others: every first request
   is already on the wire. A *hung* request does delay the rest of the sweep,
   though: verification, completion and any forced unmount for every host wait
   until every request has returned (each at most its 30 s call timeout; see the
   rcd lock below, which can make them all wait together), so a forced
   unmount can come later than arrival plus the budget. This is accepted
   (2026-11-02, found by independent testing of `bs-5o4`): the first request,
   which is what I8 needs, leaves at arrival for every host; Windows allows about
   2 s, so a second identical request at 3 s or at 30 s lands after the machine
   has slept either way, and resume reconciles (ADR-017). Hosts already
   `Draining` whose deadline the budget shortens are in that same batch (see
   below, `bs-mua.1`), so they wait the same way. The reason: the drain used to be one host's whole step
   (`mount/unmount`, `mount/listmounts`, forced `mount/unmount`,
   `mount/listmounts` — up to about 80 s against a stuck `rclone rcd`) before the
   next host's unmount was even requested, so with a stuck rcd the later hosts
   were not unmounted before the machine slept (Invariant I8). Now the request
   to the last host leaves *Bosun* at the same instant as the first host's. This
   applies to the suspend sweep only (which includes the already-`Draining`
   hosts re-driven by it, below); every other drain (probe failure, idle
   timeout, user unmount, repair, config change) is still one host's step at a
   time.

   **`rclone rcd` runs mount calls one at a time** (`bs-6lu`, found 2026-11-06,
   checked against `cmd/mountlib/rc.go` at rclone v1.75.0). rcd holds one
   package-level mutex, `mountMu`, for the whole of `mount/mount` (including
   connecting to the SFTP host), `mount/unmount` (including the WinFsp unmount
   and an up-to-10 s poll for the drive letter to vanish), `mount/listmounts`,
   `mount/types` and `mount/unmountall`. `core/version`, `operations/list` and
   `vfs/*` do not take it. So the sweep sends every host's unmount at arrival,
   but rcd *executes* them one after another: the request phase takes the **sum**
   of the unmounts, not the slowest one, and one hung unmount holds every other
   host's unmount inside rcd, so their drives stay mounted until it ends. The
   `mount/unmount` and `mount/listmounts` handlers ignore their context, so a call
   Bosun gives up on at its 30 s timeout keeps running in rcd and keeps the lock:
   the forced unmounts and the verification `mount/listmounts` queue behind it
   too. What `bs-5o4` still removes is Bosun's own per-host round trips (no
   request waits behind another's whole drain step on Bosun's side), and it
   still gets every request onto the wire inside the 2 s Windows allows. It
   cannot make rcd parallel. **Accepted residual** (`bs-6lu`, decided 2026-11-06,
   maintainer): with a healthy rcd each unmount is quick (the per-unmount latency
   on the maintainer's machine is unmeasured; manual test T1 will show it); with a
   stuck one, drives past the stuck host can stay mounted through the sleep, and
   resume reconciles (ADR-017). Bosun cannot parallelise around rcd's lock; a
   separate rcd per host would, and was considered and rejected for now. The test
   fake models the lock (`HoldableRclone`).

   A host that is **already `Draining`** for an ordinary reason when suspend
   arrives (a probe-failure threshold, an idle timeout, a user unmount, a repair)
   keeps its drain cause — a user unmount still parks it — but its forced-unmount
   escalation deadline becomes the **suspend budget**
   (`global.suspend_unmount_timeout_seconds`, counted from the moment suspend
   arrives — the instant `SuspendAsync` is *called*, not when the channel gets
   round to it; `bs-7d7`) instead of the ordinary 10 s `DrainConfirmTimeout`, which could fall
   after the machine has gone to sleep. The supervisor re-issues the unmount at
   once, in the sweep's batch (below). If that request returns before the new
   deadline, the next check is aimed at the deadline; if it returns after it (a
   stuck rcd), the host escalates as soon as it returns, which can be well past
   arrival plus the budget (`bs-mua.2`). The change only ever
   **shortens** a deadline: a drain whose ordinary deadline is already sooner than
   suspend arrival plus the budget keeps it (and is not re-issued: its own timer
   is already aimed at that deadline), and a second suspend never moves a
   deadline later. "Already sooner" means sooner than the deadline in force,
   including one an earlier suspend shortened, so a second suspend re-issues
   nothing to a host the first suspend swept or shortened and still unconfirmed:
   that host's deadline (first arrival plus the budget) is always the earlier one
   (`bs-mua.2`). A host left out of the batch this way is not verified by the
   batch's `mount/listmounts` either, which lists only the batch's drives: if its
   drive has gone, its own retry timer completes the drain (`bs-mua.2`).
   A host already escalated is left alone (it is already on the
   forced path). That check is needed, not redundant: escalation is decided when
   a drain step's unmount returns, so a step stuck in rcd when suspend arrives
   can escalate after arrival plus the budget, and without the check the batch
   would send that host an ordinary unmount on top of its forced one
   (`bs-mua.2`). `bs-u4a` item 4.

   **The re-issue is part of the sweep's batch** (`bs-mua.1`, the maintainer's
   decision of 2026-11-07; before it, these hosts were re-driven *after* the
   sweep, one host's whole step at a time). The suspend sweeps the `Mounted` and
   `Mounting` hosts, counts the budget for the already-`Draining` hosts, and then
   sends ONE batch: first the swept hosts' unmounts, then the re-issue for each
   already-`Draining` host whose deadline the budget shortened (a swept host has
   never had an unmount sent, so it goes first). Every request is started before
   any is awaited, so with a stuck rcd a later already-`Draining` host's request
   no longer waits behind an earlier host's whole step (up to about 80 s) on
   Bosun's side. They then share the sweep's verification (one `mount/listmounts`
   for all) and its forced-unmount phase (all together, one more
   `mount/listmounts`), and a host still unconfirmed retries on its own timer,
   exactly as a swept host does. Nothing about such a host changes except when
   its request leaves: its drain cause (a user unmount still parks it, a removed
   host is still evicted, an idle timeout stays an idle timeout), its single
   `Draining` entry in the transition log, its once-only escalation flag and its
   deadline are untouched. **This is not a speed-up inside rcd** (`bs-6lu`,
   above): rcd runs these calls one at a time under its one lock, so the batch
   removes Bosun-side serialisation only; the sweep still takes the sum of the
   unmounts there. **A request already in flight:** every rc call a drain makes
   is awaited on the supervisor's channel, which runs one action at a time, so a
   host's own unmount (a step stuck on a slow rcd, say) has returned before the
   suspend action starts: the suspend waits behind it (ADR-023 decision 4:
   drains are not preempted), and the batch then sends the host exactly one
   re-issue. Two unmounts for one drive are never in flight from Bosun together,
   and no host appears in the batch twice.

   On resume, the supervisor **does not assume suspend succeeded** — it is
   best-effort by design, bounded by a budget that can elapse. It reconciles
   against `mount/listmounts` first; any host still `Mounted` is force-probed
   shallow *and* deep, and drains on a single deep failure once `rclone rcd` has
   answered `core/version`. The forced shallow probe is handled exactly like a
   scheduled one: a failure adds one to the host's consecutive failures and drains
   it (as an automatic unmount) only when that reaches `failures_before_unmount`
   (`bs-c1i`). Everything else previously enabled is re-probed
   immediately: a `Disabled` host through `Probing`, a `Ready` or `Unreachable`
   host in place (rule 10).
   A network address change takes the identical path. See ADR-017.

   **No mount happens while the supervisor is suspended — or while a suspend is
   pending** (Invariant I8, `bs-bv0`; ADR-023, `bs-4in`). The suspend handler runs
   once; a mount created after it, in the seconds before the machine sleeps,
   survives the sleep. "Suspended" for this purpose means the flag the suspend
   action sets **or** a suspend that has been called but not yet begun: the
   channel is serial, so work queued ahead of the suspend would otherwise still
   mount while the suspend waits its turn. The pending half is a counter that
   `SuspendAsync` increments on the caller's thread, before it queues itself,
   and the suspend action decrements as its first statement. The combined gate is
   checked at the one place a host enters `Mounting` — the entry guard of
   `TryBeginMountAsync`, the only caller of `mount/mount` — which covers every
   route in at once: the persistent auto-mount on arriving at `Ready` (by the idle
   probe, a network change, "retry now" or a config change), an explicit mount
   request for a `Ready` host, the mounting-became-available sweep, and any route
   added later. The mount-retry timer (a failed mount's paced re-enable) is also
   skipped while suspended, so it does not probe in those seconds either: the host
   stays `Disabled`, and resume re-enables it. A host held back this way simply
   stays `Ready` (no new transition, no `Mounting`, no rc call). The same gate
   covers the edges around the mount (ADR-023): a user's mount request and
   "Unmount all & re-probe" are refused with "the system is suspended"; a drain that
   completes while a suspend is pending is not re-enabled, and while a suspend is
   **pending** `EnableHostAsync` returns before `Probing` (the host stays
   `Disabled`; resume enables it). That last guard is "pending" only, not
   "suspended or pending" (`bs-5ga` item 2, decided 2026-11-07): it exists so a
   suspend never waits behind a probe, and once the suspend has run there is
   nothing left to wait for. So a host a config change adds or enables while the
   system is suspended goes to `Probing` and may reach `Ready`, but never
   `Mounting` (the combined gate above refuses it); resume mounts it by its tier. An idle
   probe *tick* that fires while the system is suspended does nothing and re-arms
   itself; the forced probes of resume, a network change and "retry now" are
   commands and still probe.

   **A mount already under way when the suspend arrives** (ADR-023, D1). The deep
   probe of rule 2 is not cancelled, so a suspend can arrive while it runs. If the
   probe passes and a suspend is pending, `mount/mount` is not sent: the mount is
   abandoned on the existing `Mounting → Draining` edge with the suspend drain cause.
   It is not a mount failure (nothing counted, no paced retry), an on-demand host
   keeps or gets the ADR-022 record (rule 9a), and a persistent host mounts on
   resume by its tier. A deep-probe *failure* still routes as in rule 2. A
   `mount/mount` already sent is never cancelled; the mount completes and the
   suspend drains it as above. The post-mount VFS baseline sample (rule 7), and the
   one startup adoption takes of an adopted mount (§6, `bs-5ga.4`), is skipped
   if a suspend is already pending, and is cancelled if one arrives while its
   `vfs/list` or `vfs/stats` call is in flight (ADR-023 amendment, `bs-5ga.3`): the
   host stays `Mounted` with no baseline taken, and the suspend drains it. A cancelled
   sample is not a failed poll and changes nothing (rule 7).

   **A suspend preempts the routine checks that are running** (ADR-023, `bs-4in`).
   Five recurring timer callbacks are cancellable by a suspend: the idle probe, the
   mounted shallow probe (and its VFS sample), the mounted deep probe, the idle-unmount
   fire, and the reconciliation tick. Whether a tick was preempted is decided by its
   cancellation token alone, never by what the probe returned or threw. A preempted
   tick discards its result — a `Success` too — and changes no counter, state, VFS
   bookkeeping or flag: it is not a failed probe, so it cannot drain a host as
   `Automatic`. It re-arms its own timer and logs one Information line. A tick that
   starts while a suspend is pending skips its I/O the same way. The one other thing a
   suspend cancels is the post-mount VFS baseline sample, which is the tail of a mount
   command rather than a tick (see above). Drains (including `ReconcileAsync`'s drains and
   orphan unmounts), `mount/mount` once sent, commands, and the probe an enable is
   already running are not preempted: the call they have in flight finishes.

   **A start that runs after a suspend has run** (`bs-j2tc`, ADR-012's amendment 3 of 2026-12-22). The
   supervisor's start adopts surviving mounts (§6). If the system is already suspended at that point, the
   suspend drained an empty host set, so the start takes down what it adopted with the sweep a suspend makes
   (every `Mounted` host to `Draining` as `Suspend`, one batch of unmounts), enables no host, and leaves the
   hosts `Disabled` for the resume to enable. Not reachable through the startup orchestrator; no new state or
   transition.

   **A suspend while the start is probing** (`bs-v3ka`, same amendment, item 2). The start runs as a tick, so a suspend
   cancels the probe it is in: a shallow probe is discarded and the host is left `Disabled` (it enters `Probing` only
   after its probe has been answered, so there is no `Probing -> Disabled` edge); a pre-mount deep probe abandons the
   mount as a `Suspend` drain, not a failure. The suspend then unmounts what an earlier host of the start mounted without
   waiting out the slow host's probe. Calls that are not probes (the adoption's `mount/listmounts`, a `mount/mount` already
   sent) are still waited for.

   **A command that works through several hosts stops between them** (ADR-023
   amendment, `bs-5ga.1`). Resume, a network change, "Unmount all & re-probe", the
   deferred-remount sweep and the sweep that follows a remote being confirmed (rule 1a)
   check for a pending suspend before they start the next unit of work, and stop if one is pending: before `core/version`, before
   `mount/listmounts`, before each `Mounted` host's forced shallow probe and between
   that host's shallow and deep probes, before each host of the per-host loops, and
   before each drain of the repair. The suspend therefore waits behind one call in
   flight (`core/version` 5 s, a forced probe 5 s by default, `mount/listmounts` 10 s,
   which can wait longer inside `rclone rcd`'s mount lock), not one per remaining host.
   A forced probe whose failure drains the host is a longer unit, since the drain is
   not preempted. A host skipped this way is left exactly as it was — no state change,
   no failure counted, no backoff reset, no timer disposed — and is picked up by the
   suspend (a `Mounted` host is drained) and by the resume after it, which visits
   every enabled host. A single-host command (`retry now`) is unaffected. Not covered:
   config reload; the drains inside `ReconcileAsync` are drains and are not preempted.
   *(Added 2026-11-07, `bs-5ga.2`, maintainer decision A.)* A repair that stops this
   way does not return as if it had finished: `RepairAllAsync` throws
   `RepairStoppedException` and the click shows "stopped: the computer is going to
   sleep", as a refused repair shows its reason. "Refused" (nothing started: the
   system is suspended, or a suspend was already pending when the repair was
   dequeued) and "stopped" (partway) stay distinct. Nothing else changes: the hosts
   it did not reach are drained by the suspend as `Suspend`, so an on-demand one gets
   its ADR-022 record and returns at wake (rule 9a), which a completed repair would
   not have done.
   *(Added 2026-11-07, `bs-5ga.5`, maintainer decision A.)* The same report when the
   suspend arrives in the repair's last step, with nothing left to skip: if the repair
   reaches its end with a suspend pending and a host it drained still waiting for its
   re-enable (that re-enable, and the drain's completion, refuse while a suspend is
   pending, so the host rests `Disabled` until resume), it throws
   `RepairStoppedException` as above. A repair that drained nothing and had already
   re-probed every host before the suspend arrived did all its work and returns
   normally. A suspend that arrives after the call has returned, before the queued
   re-enable runs, is not covered.

   At resume the flag is cleared and the held-back hosts are picked up through the
   re-probe above, not around it. A persistent, non-parked host found `Ready` is
   force-probed again like any other `Ready` host (ADR-017: a state that survived
   a transition is not trusted), and only if that probe leaves it `Ready` does it
   enter `Mounting`, with the deep probe of rule 2 first (rule 1 and Invariant I1
   hold). A host whose probe fails goes `Unreachable` instead and mounts when it
   next becomes `Ready`. A parked host (rule 9) and an on-demand host (rule 6) are
   not mounted by resume; a `Disabled` or `Unreachable` host reaches `Ready`
   through `Probing` or the backoff ladder as before and the ordinary persistent
   auto-mount applies. (Re-mounting an on-demand host that suspend dropped is rule 9a.)
6. On-demand hosts rest in `Ready`, not `Mounted`. They do not auto-mount. The one
   exception is ADR-022: an on-demand host the user mounted before a suspend is
   mounted again after resume if its first post-resume probe reaches `Ready` (rule 9a
   covers what happens when mounting is unavailable at that moment).
7. On-demand hosts with `idle_unmount_seconds > 0` transition
   `Mounted → Draining` after that period without filesystem activity (bs-obf).

   **What counts as activity.** Only what rclone itself reports, through its rc API
   (`vfs/list`, `vfs/stats`, `vfs/queue`, over loopback HTTP to `rclone rcd` — never by
   touching the drive letter, rule 3a). While a host is `Mounted`, the supervisor samples
   `vfs/stats` on the mounted shallow-probe cadence (rule 3; no extra timer per host) and
   restarts the idle clock whenever any of these changed since the previous sample:
   `diskCache.bytesUsed`, `diskCache.files`, `diskCache.uploadsInProgress`,
   `diskCache.uploadsQueued`, `metadataCache.dirs`, `metadataCache.files`. The first
   sample after a mount (taken at the mount itself) is the baseline; it is thrown away
   on every unmount, so a remount never compares against the previous mount. A baseline
   sample that a suspend cancels takes no baseline and is not a failed poll (rule 5). `vfs/stats`'s
   `inUse` is never read: it is a reference count on the VFS object, not a count of open
   files. Only on-demand hosts with `idle_unmount_seconds > 0` are polled at all.

   **Which VFS.** rclone keys a VFS by the `fs` string of the mount. The supervisor
   looks for the exact `fs` it passed to `mount/mount` (`bosun-<key>:<remote_path>`) among the
   names `vfs/list` returns. No exact match is not guessed at: no activity is recorded and
   the idle unmount does not happen, with a log line saying why.

   **Safety when the clock fires.** The supervisor reads `vfs/stats` and `vfs/queue` once more
   and unmounts only if the VFS can be read, `uploadsInProgress` and `uploadsQueued` are
   zero, the upload queue is empty, `erroredFiles` is zero, and nothing changed since the last
   sample. Otherwise it skips the unmount, logs the reason and restarts the clock for a full
   period. Failing to read the VFS (rcd not answering, no matching VFS name, `diskCache`
   absent because the cache mode is off) counts as a reason: the rule fails closed, because
   unmounting a drive that has pending writes loses them. A clock that fires with no earlier
   sample to compare against (an idle period shorter than the probe interval, and a baseline
   that could not be taken) takes one and waits one more period. Every such poll runs in the
   supervisor's serialised channel under one probe timeout (`global.probe_timeout_seconds`), so
   a hung rcd cannot stall it longer than a hung probe can.

   **Failed uploads.** `diskCache.erroredFiles > 0` keeps the drive up (above) and is shown on
   that host's status row as "N files failed to upload". It is host-specific, so it is on
   the row, not in the app-wide banner. It does turn the tray icon amber (maintainer
   decision 2026-11-02, bs-t12): the row contributes `Degraded` to the roll-up, and the tray
   tooltip names the host through the same worst-row cause as any other contributor. It never
   outranks an `Error` row, and there is no toast.

   **Known limit.** Re-browsing content rclone has cached, and re-reading files it has
   cached, do not touch any counter above and are invisible to rclone rc. They do **not**
   keep the drive up: a user who only re-reads cached files is idle by this definition.
   Cache expiry (`--dir-cache-time`, `--vfs-cache-max-age`) also moves these counters, so it
   can restart the clock — in the safe direction, keeping the drive up a little longer.
   The activity is seen at the granularity of the probe interval: the clock restarts up to one
   mounted-probe interval after the activity itself.

   **A reload while the drive is mounted** (`bs-4hc`; this is what the code does, recorded
   so that it is a decision and not an accident). A config reload re-evaluates the idle clock
   only for a host whose own entry changed. A change to `[global]` or to another host leaves it
   alone, and none of the changes below drains the mount.

   - *`idle_unmount_seconds` changed* (N to M, both above zero). The clock restarts at the
     reload and runs M seconds from then. It counts from the reload, not from the last
     activity or from the deadline the old value had set. The activity baseline is kept. The
     same restart happens when the host's `probe.interval_seconds` or `probe.deep_probe`
     changes, because that reload re-arms the mounted-probe timer and the idle clock
     together. Setting it to `0` disarms the clock for that mount.
   - *`idle_unmount_seconds` changed from `0` to N.* A drive mounted while the value was `0`
     was never sampled (only on-demand hosts with `idle_unmount_seconds > 0` are), so at the
     reload it has **no baseline**. The reload also re-arms the mounted-probe timer, and the
     first passing mounted probe after it takes the baseline, one mounted-probe interval later
     at most. If N is longer than that interval the baseline exists when the clock fires, and
     an idle drive unmounts at reload + N. If N is no longer than the interval, the clock can
     fire first, find nothing to compare with, record a baseline and wait one more period (the
     last case of "Safety when the clock fires"): the drive unmounts at reload + 2N.
   - *`persistent` to `on-demand`.* The mount is kept, not drained, and the idle clock is armed
     for the new tier at once, from the reload, when the new entry has `idle_unmount_seconds > 0`.
     A drive the user thought of as always-on can therefore unmount itself N seconds after the
     reload. A persistent mount was never sampled, so at the reload it has no baseline, and
     the first passing mounted probe takes one. Unlike the `0` to N case, this reload does
     **not** re-arm the mounted-probe timer (`bs-2t1`, decided 2026-11-06): the mount keeps
     the probe cadence it already had, so the first probe after the reload comes anywhere from
     just after it to one mounted-probe interval later. If that probe comes before the clock
     fires, an idle drive unmounts at reload + N. If the clock fires first, it finds nothing to
     compare with, records a baseline and waits one more period, and the drive unmounts at
     reload + 2N. When N is longer than the interval, a probe always comes first, so it is
     always reload + N; when N is no longer than the interval, which of the two happens
     depends on where the probe cycle was at the reload. Either way the drive is never
     unmounted without a baseline. (The reverse, `on-demand` to `persistent`, disarms the
     clock.)
   - *An adopted mount.* A mount Bosun finds already running at startup is sampled and
     idle-unmounted like one it made itself. Adoption only accepts a mount whose `fs` equals
     `bosun-<key>:<remote_path>` for the current config, and the poll builds that same string
     from the current config, so the two agree. A mount serving any other `fs` is not adopted;
     it is unmounted at startup (§6). What remains is the lookup in "Which VFS": if `vfs/list`
     does not return that exact name, the poll fails and the drive is never idle-unmounted.
     That fails closed, on purpose.

8. **`RequestMountAsync` on an `Unreachable` host triggers an immediate probe**
   and proceeds to mount if it passes. It is never a silent no-op — a tray menu
   item that does nothing, forever, with no error is not a defensible behaviour.
   This does not weaken rule 1: the click causes a *probe*, and `Mounting` is
   still reached only from `Ready` after a passing deep probe. See ADR-014.
9. **A user-requested unmount parks the host.** It stays unmounted until an
   explicit user remount, a mode change to `persistent` or out of `none` (below), or an application restart — including for `persistent`
   hosts, which would otherwise auto-mount again on their very next arrival at
   `Ready` and make the tray's Unmount item look like it did nothing. A parked
   host **keeps probing**, so the tray can show live reachability; it simply does
   not auto-mount. Rule 6 governs a tier's *resting* state, not the override of an
   explicit command. See ADR-015.

   A **config reload does not un-park** (ADR-015's amendment). It used to, back
   when a reload meant deliberately editing `hosts.toml` by hand. Since ADR-019
   the window saves that file on every host edit, so un-parking on reload would
   mean a drive the user explicitly unmounted returns when they change some other
   host's tab colour. Only an explicit action clears what an explicit action set.

   **One mode edit is such an action** (ADR-015's `bs-uzy` amendment): changing a
   host's mode from `on-demand` to `persistent` means "use this drive again", so it
   clears the park and the host then behaves as an unparked persistent host. It
   mounts now if `Ready`, or when it next reaches `Ready` if `Unreachable`; each
   mount goes through the probe and `Ready -> Mounting` as always (rule 1). A change
   to `on-demand` or to `none` does **not** clear a park, and no other edit does
   either. A change **out of** `none` (to any mode) does clear it: the host begins
   supervising from `Disabled` exactly as at startup, when nothing is parked
   (`bs-uzy.1`). If the edit to `persistent` lands while the user's own unmount is
   still `Draining`, the drain's completion does not park the host, so the ordinary
   persistent paths mount it (`bs-uzy.1`). One consequence: no path was found that
   leaves a host `Mounted` while parked.

   The **repair** "Unmount all & re-probe" (`RepairAllAsync`, ADR-020's `bs-aoz`
   amendment) neither parks nor un-parks. It drains every mounted host with its own
   drain cause; a persistent host then re-enters through `Probing -> Ready` and
   remounts after a fresh probe, an on-demand host rests in `Ready`, and a host the
   user parked earlier stays parked.

9a. **An on-demand drive the user had mounted comes back after a sleep**
    (ADR-022, `bs-hrg`). The reverse of rule 9: a suspend must not undo a user's
    mount any more than a drain may undo a user's unmount.

    - **Recorded at suspend.** The suspend handler notes, in memory, each
      `on-demand` host that is `Mounted` or `Mounting`, then drains it under rule 5
      as before. A host already `Draining` or `Disabled` when suspend arrives is not
      noted (it was not up), and a drain for any other cause (probe failures, the
      idle timeout, a repair, a config change, a failed mount, a deep probe after a
      network change) never sets the record. A `persistent` host is not noted; it
      comes back by its own tier rule (rule 6).
    - **Resolved by the first post-resume probe.** The record belongs to the host's
      first probe after the suspend drain: the `Disabled → Probing` that resume
      runs, or, if the unmount had not yet confirmed at resume, the ordinary
      re-enable that follows the drain. If that probe reaches `Ready` and nothing
      local is in the way, the host enters `Mounting` exactly as a user click would
      (rule 1; the deep probe of rule 2 comes first). If it does not reach `Ready`,
      the host is `Unreachable`, stays unmounted and is not polled (rule 8's click
      still works), and the record is dropped; nothing mounts it later, on whatever
      network the machine has moved to.
    - **Kept while something local is in the way** (ADR-022's amendment of
      2026-11-01). If the probe reaches `Ready` but mounting is unavailable
      (`MountingAvailability`: `rclone rcd` restarting, WinFsp missing), or `rclone
      rcd` failed ADR-017's `core/version` gate at the resume re-derivation, or the host's
      rclone remote is not confirmed (rule 1a), or the system is suspended again (rule 5), the remount
      is not attempted and the record
      is **kept**. These are facts about this machine, not about the host, and say
      nothing about whether the user still wants the drive. The host rests in
      `Ready`. When the gate clears, the supervisor probes the host **once more**,
      in place (rule 10: a `Ready` or `Unreachable` host does not go through
      `Probing`): if that probe leaves it `Ready`, it enters `Mounting` as above, and
      if not the record is dropped. The gate clears when `SetMountingAvailabilityAsync`
      reports available, when `OnRcloneRestartedAsync`, a network change or a reconciliation
      tick finds `core/version` answering, or when the remote is confirmed; and
      a resume after a second
      sleep resolves it with its own re-probe. A closed gate never causes a probe, and
      nothing mounts while suspended (rule 5).
    - **A waiting record expires ten minutes after the resume** (ADR-022's second
      amendment of 2026-11-01, `bs-ane`). If the record is still waiting when
      `RemountRecordWaitLimit` (10 minutes, a constant, not config) has passed since the
      resume, it is dropped with an Info log line and the host is not remounted
      automatically; it rests as an on-demand host normally does, and a click mounts it
      as usual. A second suspend and resume restarts the ten minutes from the latest
      resume (time spent asleep does not count). The deadline is stored with the record
      and checked where the record would be resolved (the sweep, before its gates; the
      resume and first-probe resolution; suspend) and on the 30-second reconciliation
      tick, which drops an expired record so it does not linger or keep polling
      `core/version`. There is no timer.
    - **A remount attempt spends the record.** It is cleared as the host enters
      `Mounting`, so a remount whose own deep probe or `mount/mount` fails while
      mounting is available is not retried, and a user click that mounts the host
      first supersedes the record.
    - **The idle timer starts fresh.** The remount is a new mount (rule 7), so
      `idle_unmount_seconds` counts from it, not from the time already idle before
      the sleep.
    - **Cleared by** the remount attempt, a failed first probe, a user unmount
      (including a click while the suspend drain is still running, and a click while
      the record waits), the host's mode changing, the host being removed from the
      config, its wait limit passing, or Bosun restarting. It is never persisted. A network change
      never sets a record, but it re-probes the host and so can resolve one that is waiting.

    No new transition: the path is `Disabled → Probing → Ready → Mounting`, which
    rules 1, 2 and 10 already describe.

10. **`Probing` is one-shot** (`bs-but`). A host enters `Probing` only from
    `Disabled`, for the initial check that follows an "enable": at startup, on
    resume for a host the suspend left `Disabled`, after a drain's automatic or
    paced re-enable (including the repair and mount-retry paths above), when an edit, a
    network change or a repair cuts a mount-retry pause short (Backoff, below), and when a
    host is added to the config or changed from `mode = "none"`. The probe's
    outcome leaves `Probing` for `Ready` or `Unreachable`, and it is not entered
    again from either. (ADR-023: an enable that finds a suspend pending returns
    before `Probing` and leaves the host `Disabled`; one already in `Probing` runs
    to its outcome — there is no `Probing → Disabled` edge, and a suspend does not
    add one.)

    **Recurring probes run in place and log no transition.** The idle probe on a
    `Ready` or `Unreachable` host (the backoff ladder, an immediate re-probe on
    resume or network change, "retry now") and the shallow and deep probes on a
    `Mounted` host all happen without leaving the state they run in. Only a probe
    whose *result* changes the state produces a transition — `Ready → Unreachable`
    and `Unreachable → Ready` on the idle probe, `Mounted → Draining` on the
    failure threshold — so a state change in the transition log means something
    happened. If every recurring probe re-entered `Probing`, the log (the primary
    triage artifact in `docs/OPERATIONS.md`) would record a transition per probe
    per host and bury the ones that matter. Anywhere else in this document that
    says a host is "probed" without naming a state change means this in-place probe.

### Backoff

An `Unreachable` host's next probe, which runs in place (rule 10), is paced by the
configured backoff ladder, default
`[5, 15, 30, 60, 300]` seconds, holding at the last value. Backoff is **reset to
zero** by a network address change, a power resume, or an explicit user "retry
now". This is what makes recovery after a resume or a network interruption feel
immediate rather than sluggish.

**The ladder runs for `persistent` hosts only.** An **on-demand** host in
`Unreachable` is not polled at all; it stays dark until the user acts, and rule 8
is what makes that safe. This is what makes ADR-008's and ADR-011's promise —
"on-demand hosts generate no traffic until the user mounts one" — literally true
rather than approximately true. Persistent hosts must keep polling: that is the
mechanism by which a drive returns on its own, which `docs/OPERATIONS.md` T1 (the
wake where the network is not up yet) and T2 (the link coming back) both exercise.
See ADR-014.

**Resume and network change do NOT inherit the tier split.** They reset backoff and
force an immediate probe for **every enabled host**, on-demand included. Only the
*recurring* ladder is tier-split.

The distinction is scale, not principle. ADR-014's stated cost is that polling
hosts the user is not using "makes the UI slow and the auth logs noisy" — an
argument about *continuous* traffic, every rung, forever. A resume or a network
change is a rare, bounded event producing exactly one probe per host. That cost is not the
cost ADR-014 was avoiding.

And suppressing it would defeat the thing the reset exists for. `docs/OPERATIONS.md`
T1 (overnight sleep) and T2 (network interruption) are the acceptance tests that
matter, and an on-demand host still displaying a stale `Unreachable` after the
machine has woken, or its network has come back, is precisely the sluggishness this
section says the reset eliminates. ADR-008 says on-demand rows "render as unknown until acted on";
a host that is *known-stale* is a worse answer than one that is unknown.

`mode = "none"` hosts remain untouched: they are not enabled, and are never probed.

#### A failed mount attempt is paced too, on its own ladder

Everything above paces the re-probe of an `Unreachable` host — one that cannot be *reached*.
A host can be perfectly reachable and still be impossible to **mount**: an expired
key, a disabled SFTP subsystem, a drive letter already claimed by something else.
That is a different failure and it needs its own rule (`bs-k4k`).

**Every failed mount attempt paces the re-enable that follows it**, through a
backoff ladder kept separate from the probe ladder (`MountRetryBackoff`). The
failing attempt increments it before the drain begins, so the first retry already
sits on rung one — **a failed mount is never retried immediately**. It uses the
same configured `backoff_seconds` values.

*Why this is not optional.* Without it the cycle
`Ready → Mounting → Draining → Disabled → Probing → Ready` closes on a persistent
host **with no clock advance anywhere in it**, and it is stack-recursive rather
than channel-driven. In production that pegs a core, floods the target's auth log
and `rclone` as fast as the network allows, and terminates in a
`StackOverflowException` — which .NET permits no `catch` to intercept, so the
process dies. Bosun dying is itself an Invariant I2 hazard: §6 handles
crash-with-mounts-up via adopt-or-clear, but only if the user restarts it.

*Why pace from the first failure rather than allowing N free retries.* The
conditions that cause it do not clear in seconds. An expired key stays expired; a
drive letter in use stays in use — and §6 already requires that case to "refuse the
mount, surface the conflict in the tray, do not silently pick another letter."
Free retries are nearer to *retry forever* than to *refuse*. The first rung is 5s
by default, quick enough that a genuinely transient failure recovers unnoticed.

*A successful mount resets the ladder*, exactly as a successful probe resets the
probe ladder.

*So do the events that may have cured the failure* (`bs-nhvs`, ADR-012's amendment 3). A host
waiting out a mount-retry pause is `Disabled` and enabled. A **mount-affecting config edit**
and a **network change** end the pause at once and start the ladder again; a **resume**
starts the ladder again as it enables the host (it never waited). An edit that arrives while
the failed mount is still draining does the same when the drain ends. Each retry is an
ordinary enable: probe, then deep probe, then mount (I1), and none is made while the system
is suspended or a suspend is pending (I8). Setting the host to `mode = "none"` cancels the
pause, and an enable that was already queued does nothing for a host that is no longer
enabled or no longer the one the supervisor holds under its key.

**Pacing is only half the requirement.** A reachable host that cannot be mounted is
a condition the user must be able to *see*; retrying it quietly forever is the
failure ADR-012 Decision 3 exists to prevent, and it is worse here than the
missing-WinFsp case, because the host looks healthy and only one drive is affected.

`HostMountSnapshot` therefore carries `ConsecutiveMountFailures` and
`LastMountFailureReason` (`bs-ww9.4`), captured at the failure sites and reset on a
successful mount, and `Bosun.Status` derives the user-facing sentence from them —
*"`P:` is not mounted — mount failed 4 times; last error: …"*. Rendering it is E9's
job.

### Reconciliation

Every 30 seconds, compare intended state against `mount/listmounts`. Drift
is expected — rclone can lose a mount, or a mount can survive a Bosun crash.
Reconcile toward intended state; log every correction. That includes a mount at a host's
letter that serves another host's remote (`bs-nhvs`, ADR-017): a `Mounted` host whose
letter is listed with a different `fs` than its own is drained like one whose mount is
missing, and remounts its own remote behind a fresh probe. The comparison allows for rclone's
canonical form (`RcloneRemoteNaming.IsSameMountFs`), so a healthy drive is never taken for a
foreign one. A mount at a letter no configured host claims is unmounted
(`bs-7nc`). While the system is
suspended the tick skips and makes no rc call, as the idle probe does (ADR-023
D5 and its `bs-bx06` amendment); the first tick after resume runs as usual.

When the comparison itself cannot be made, because `mount/listmounts` times out,
the tick is skipped and the failure is logged as a repeating fault. Three
consecutive timeouts mean rcd's mount lock is probably held by a hung call, and
raise the `rclone.mount-calls-stuck` health issue and one automatic rclone restart
(§4 rule 4, `bs-92d`), unless a host is draining, which is the stuck-drain case. A different failure (connection refused, an HTTP error) is
rcd being down or broken, which `RcloneProcessService` health already reports; it
resets the count but does not clear an issue that is showing. Only a successful
`mount/listmounts` clears it.

## 5. Threading

The supervisor loop is single-threaded and `async`. Per-host state transitions
are serialised through one channel so that a slow unmount cannot interleave with
a probe result for the same host. UI reads a snapshot; the UI never mutates
state directly, it posts commands to the same channel.

There is one exception, and it is deliberately tiny: the **prologue of
`SuspendAsync`** (ADR-023). It runs on the caller's thread — `SystemEvents`'
notification thread in production — before the suspend is queued, because a suspend
that waited for the channel could miss its three-second budget. The prologue only
increments a counter (`pendingSuspends`, which closes the mount gate of §4 rule 5) and
calls `CancelAsync` on the cancellation source of the recurring tick that is
running, and of a post-mount VFS baseline sample if one is in flight. It reads
and writes no host state, arms and disposes no timer, and never
throws or blocks. `CancelAsync`, not `Cancel`: the registered callbacks (which
release a hung probe or rc call) run on the thread pool, not on that thread. Every
state change a cancelled tick would have made is made by nobody; the tick sees its
token cancelled on the channel and discards its result there.

Config changes are applied with `ApplyLatestConfigAsync`: the command reads the store's
current config when the channel runs it, so an older change cannot be applied after a newer
one. Provisioning runs outside the channel (§3) and shares only the `RemoteLedger` with it:
a thread-safe object whose `Changed` event queues one sweep on the channel. Nothing in it waits
on the channel, so it cannot delay a suspend.

## 6. Failure modes to design against

| Failure | Required behaviour |
|---|---|
| Host unreachable while mounted | The drain begins within `failures_before_unmount × (interval + probe_timeout_seconds)`, where `interval` is the effective mounted interval of §4 rule 3: the next probe is scheduled only after the previous one returns. 195 s with the defaults 3, 60 and 5. Explorer must not hang. |
| Host stays TCP-reachable but the mount's SSH channel dies (sleep/resume, a network blip too brief to trip the shallow threshold) | Detected by the recurring deep probe, not the shallow one — the drain begins within `2 × mounted_deep_probe_interval_seconds + 2 × probe_timeout_seconds` (two consecutive failures, the fixed deep-probe failure threshold, each failing probe taking up to the timeout); 610 s with the defaults 300 and 5. See ADR-016 and its 2026-11-02 amendment. |
| `rclone rcd` dies | Detect via health check, restart it, reconcile mounts from scratch. An unexpected error in the supervision itself is logged, published as a fault (`SupervisionFailed`) and retried after the same delay; it never ends the supervision (ADR-020, `bs-qdry`). |
| `rclone rcd` alive (answers `core/version`, `rc/noopauth`) but its mount calls hang, with no drain under way | Detected by 3 consecutive reconciliation `mount/listmounts` timeouts (not counted while any host is draining; that is the row below's case): the Degraded `rclone.mount-calls-stuck` health issue (banner leads with Restart rclone) and one automatic rclone restart, at most one per 10 minutes shared with the stuck-drain restart, never while suspended. Mounted drives keep working meanwhile (`vfs/*` takes no lock). See §4 rule 4 and ADR-020's `bs-92d` amendment. |
| `rclone rcd` orphaned by a dead Bosun, still holding the rc port | Prevented by the Job Object; if one survives anyway (the few ms before assignment), the next launch kills it when its command line is exactly Bosun's own and it runs as the current user. Otherwise the port holder is reported by PID and image path. The fault text names the real cause (HTTP 401, exit code, port holder), never a generic "did not respond". See ADR-020 §1-2. |
| A host's rclone remote cannot be rewritten after an edit (or after rcd restarted) | The host is not mounted or remounted until the remote is confirmed for the definition the supervisor holds (§4 rule 1a); no deep probe is made either, whatever rclone reports. A remote's file (`rclone.conf`) outlives rcd, so a restarted rcd is not assumed to hold the current definition. The reason is on the host's row; other hosts are unaffected. Provisioning is retried on `global.backoff_seconds` and promptly after an rclone recovery, a resume or a config change, and the host mounts when it succeeds. A host that is already mounted with an unchanged definition is left alone. |
| WinFsp not installed | Detect at startup, show an actionable message, disable all mount features, leave terminal features working. |
| Drive letter already in use | Refuse the mount, surface the conflict in the tray, do not silently pick another letter. rclone is what refuses (`mountpoint path already exists: P:`); the supervisor recognises that text (`DriveLetterInUseFailure`, `bs-7nc`) and the window reads "P: is already in use by something else on this PC. Free the letter or choose another drive for this host." It is an ordinary mount failure on the mount-retry ladder, so it retries and mounts once the letter is free. Bosun does not check the letter itself first: asking Windows about a disconnected `net use` letter can block. The wording is read from rclone's source, not observed. |
| `mount/mount` succeeds but the drive is not `DriveType.Network` (rclone accepted `network_mode` and stopped honouring it; the drive is presented as a fixed disk) | Treat as a failed mount: drain and unmount, record the reason on the host, show it in the window and tray as a mount failure. Never keep a fixed-disk presentation of an SFTP mount. See §4 rule 2a (`bs-dtk`). |
| Machine sleeps with mounts up | Unmount on suspend. If we missed it, force-unmount and reconcile on resume. |
| Config file invalid | Keep running on the last valid config; surface the parse error. Never apply a partial config. A hand edit that fails to *reload* is logged with every error and shown as the Degraded `config.reload-failed` health issue until a later reload succeeds; until then the host editor refuses to save or delete (nothing is written, no `.bak`) so it cannot overwrite the edit from the older model (bs-kj5). Any read error (a locked file, access denied after a permissions change) is retried briefly and then reported the same way, and nothing in a reload may escape its timer thread and end the process (bs-qgz4). On the *first* load there is no last valid config: Bosun still builds its tray icon and window (on an empty stand-in config), shows `hosts.toml is invalid` with the errors, and mounts nothing. |
| The mount supervisor cannot be built or started (e.g. the container cannot construct a dependency) | Fail soft, visibly (bs-4js). Bosun keeps running. The failure is published as state (`StartupReadiness.SupervisorFaultMessage`), which the health model turns into a Faulted `startup.supervisor-failed` issue titled `The mount supervisor failed to start: <the exception's message>`; the tray icon goes red and the window banner and header show it. "Not started yet" is not a failure: only an attempted-and-failed start sets the message. No host is probed or mounted, and nothing retries — restart Bosun after fixing the cause. |
| A service the UI is built from cannot be resolved (the supervisor, the config store) | The UI is still built (bs-4js). The tray icon and window exist, using inert stand-ins (`UnavailableMountSupervisor`, `EmptyHostConfigStore`) that show no host rows and make every command a no-op, so nothing mounts or throws. The cause is reported by the health model, not by the stand-in. The host editor is left out when the config it needs is missing. *Copy diagnostics* is not (bs-1kt): it reads the supervisor and the rc client only inside the sections that need them, so without them the bundle's hosts and rclone sections say `unavailable: <reason>` and everything else is still collected. The faults that most need reporting are the ones that make the container throw, so the channel that reports them must not depend on the container. |
| An unhandled exception reaches the WPF dispatcher | Before the logger exists, it is terminal and is reported through the catastrophic channel (ADR-012). After the logger exists, Bosun survives it (bs-twz): it is logged as Critical, `e.Handled` is set, and a Faulted `ui.unhandled-exception` issue titled `A UI error occurred; see the log` is reported with the exception's type and message, so the tray icon goes red and the banner shows it. Supervision keeps running. The issue stays until Bosun is restarted — a later recovery of rclone or the supervisor says nothing about whether the window or tray is sound, and the banner offers *Restart Bosun* first. Runaway guard: more than 5 such exceptions within 60 s (a timer throwing on every tick) are no longer handled and the process exits, with the reason logged. `DispatcherExceptionPolicy` holds this logic; `App` only calls it, and an exception inside the handler itself ends the process rather than recursing. |
| Bosun crashes with mounts up | On next start, enumerate existing mounts via `mount/listmounts` and adopt or clear them before doing anything else. |
| *Planned (ADR-021).* Claude session tracking is on but a live, Terminal-hosted Claude Code process has no record (plugin not installed or removed, hooks not firing) | Say so causally in the window (ADR-021 Decision 9). Never restore anything on a guess. |
| *Planned (ADR-021).* The hook helper fails (bad payload, records directory unwritable) or hangs | Exit 0 anyway, inside its own deadline and the hook `timeout`; Claude Code is never disturbed. The session is simply not tracked, and the "not reporting" state covers it. |
| *Planned (ADR-021).* A restore does not resume (`wt.exe` fails, the folder is gone, `claude` not found) | The dispatched record is never confirmed. Report it by title in the window and the toast, keep it in `dispatched\`, retry at the next trigger. After three unconfirmed attempts, stop retrying and list it as "Could not resume" with a Dismiss action. |
| *Planned (ADR-021).* A record's transcript is gone | Delete the record; do not open a tab that can only print "No conversation found". |
| *Planned (ADR-021).* Windows is logging off or shutting down | Stop classifying at `SessionEnding`, so records survive to be restored at the next logon. |
| *Planned (ADR-021).* Bosun restarts (watchdog, crash, manual) while sessions are running | No duplicates: a live process's record and a live session ID are never restored, and a dispatched record waits out its confirmation timeout. |

## 7. Explicitly out of scope for v1

- Password and MFA authentication (see ADR-007)
- SSH connection multiplexing / ControlMaster
- Explorer shell namespace extension (drive letters only)
- Non-SFTP rclone backends
- Any plugin or extension mechanism (ADR-021's Claude Code plugin is something
  Bosun generates for Claude Code, not an extension point in Bosun)
- Cross-machine config sync
- Restoring Claude Code sessions hosted outside Windows Terminal, sessions running
  on a remote machine inside an SSH tab, non-interactive `claude -p` runs, or
  sessions in an elevated Terminal window (ADR-021 Decision 1)
- Reconstructing which Terminal window each restored tab was in (ADR-021)

### Possible later

Ideas the maintainer has asked to keep on record. None is scheduled or promised.

- Importing connections from Termius. No export feature was found in the Termius
  documentation read; reading its encrypted local data would depend on an
  undocumented format and expose saved passwords and private keys (bs-pimx)
