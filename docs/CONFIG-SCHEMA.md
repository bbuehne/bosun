# Configuration Schema

Every setting in `hosts.toml`, for anyone who edits that file by hand. You do not have to: the
**Add Host...** and **Edit Host...** forms in Bosun's window write the settings of a
host for you.

**Where the file is.** Bosun reads `%LOCALAPPDATA%\Bosun\hosts.toml`, and writes a starter file there the
first time it runs. It does not read `config/hosts.toml` in a copy of the repository.
[`config/hosts.example.toml`](../config/hosts.example.toml) is a full example to copy from.

**When a change takes effect.** Save the file and Bosun applies it while it runs. Only
`rclone_rc_port` and `rclone_config_path` need a restart of Bosun, because rclone is started with them.
If the new text is wrong, Bosun keeps using the last good configuration and a banner in the window
says what is wrong. If the file is already wrong when Bosun *starts*, there is no last good
configuration: nothing is mounted until you fix the file and restart Bosun.

**Saving from the window rewrites the whole file.** Your comments are lost, and the previous text is
kept next to it as `hosts.toml.bak`.

**On this page:** [Global](#global), [Per host](#per-host),
[Unknown tables and keys](#unknown-tables-and-keys), [Field semantics](#field-semantics) and
[Validation rules](#validation-rules). [Claude Code sessions](#claude-code-sessions) and
[Remote sessions](#remote-sessions) describe features that are not in this release.

Names such as `bs-3ip` are issue numbers and `ADR-011` is an entry in [`DECISIONS.md`](DECISIONS.md).
They say where a rule came from; you do not need them to use the file.

**For contributors:** `config/hosts.example.toml` is committed, so it must contain no real hostnames,
usernames, or key paths. `config/hosts.toml` is gitignored.

## Global

The `[global]` table and every key in it are optional. The values below are the defaults.

```toml
[global]
rclone_rc_port          = 5572        # loopback only
rclone_config_path      = "%APPDATA%\\rclone\\rclone.conf"
probe_timeout_seconds   = 5           # 1-30
failures_before_unmount = 3           # 1-10
backoff_seconds         = [5, 15, 30, 60, 300]   # holds at last value
mounted_probe_interval_seconds = 60   # 1-300; ceiling for probing while Mounted; see ADR-011
mounted_deep_probe_interval_seconds = 300   # 1-900; deep (SFTP-level) probe cadence while Mounted; see ADR-016
suspend_unmount_timeout_seconds = 3   # 1-10; Windows allows ~2 s for PBT_APMSUSPEND; see below
```

No setting here starts Bosun when you sign in. Tick **Start with Windows** in the tray icon's menu;
it is off until you do.

`rclone_config_path` may contain `%VAR%` environment-variable tokens. They are kept
literal in the bound config (so a config rewrite writes back what you wrote) and
expanded at use by `GlobalConfig.ResolveRcloneConfigPath`, the single place that
expansion happens (bs-3ip).

## Per host

```toml
[hosts.prod-web]
display_name  = "Prod Web"
hostname      = "prod-web.example.internal"
port          = 22
user          = "youruser"
identity_file = "~/.ssh/id_ed25519"

  [hosts.prod-web.mount]
  mode                 = "persistent"   # persistent | on-demand | none
  drive                = "P:"
  remote_path          = "/srv/www"
  vfs_cache_mode       = "writes"       # minimum; "full" also permitted
  network_mode         = true           # must be true — see Invariant I7
  idle_unmount_seconds = 0              # 0 = never; on-demand only

  [hosts.prod-web.session]            # the whole table is optional; so is every key in it
  autostart    = false                  # open a WT tab when Bosun starts at Windows login (its own autostart); not on manual starts or restarts
  reconnect    = true                   # wrap in the reconnect loop
  tmux         = true
  tmux_session = "main"
  tab_color    = "#7A1F1F"
  color_scheme = "Campbell"

  [hosts.prod-web.probe]
  interval_seconds = 60                 # 0 = never poll while idle (usual for on-demand)
```

### Required and optional fields

A host with only the "required" rows below is valid. A missing required field is a parse error
that names the field (`hosts.<key>.probe.interval_seconds is required`) and rejects the whole config. So
is a required text field that is blank.

| Table | Field | Required? | Default when absent |
|---|---|---|---|
| `[hosts.<key>]` | `display_name`, `hostname`, `port`, `user`, `identity_file` | **Required** | none |
| `[hosts.<key>.mount]` | table itself, and `mode` | **Required** | none |
| `[hosts.<key>.mount]` | `drive`, `remote_path` | Required when `mode != "none"` (validation) | none |
| `[hosts.<key>.mount]` | `vfs_cache_mode` | Optional | `writes` |
| `[hosts.<key>.mount]` | `network_mode`, `idle_unmount_seconds` | Optional | none bound; absent is not an error (only an explicit `network_mode = false` is rejected, I7) |
| `[hosts.<key>.probe]` | table itself, `interval_seconds` | **Required** | none: probe cadence affects safety (ADR-011), so it is a conscious choice per host |
| `[hosts.<key>.session]` | the whole table | Optional | all session defaults below |
| `[hosts.<key>.session]` | `autostart` | Optional | `false` |
| `[hosts.<key>.session]` | `reconnect` | Optional | `true` |
| `[hosts.<key>.session]` | `tmux` | Optional | `false` |
| `[hosts.<key>.session]` | `tmux_session` | Optional; required (validation) when `tmux = true` | none |
| `[hosts.<key>.session]` | `tab_color` | Optional | absent: Windows Terminal's own default |
| `[hosts.<key>.session]` | `color_scheme` | Optional | absent: Windows Terminal's own default |

Absent colours are not written as empty strings: the generated Terminal profile omits the
`tabColor` / `colorScheme` key. An empty or whitespace-only value in `hosts.toml` is treated
the same as absent. The defaults are applied in the config layer (`ConfigParser`), so nothing
downstream sees a null for the booleans.

When the host editor saves, `HostConfigTomlWriter` writes only the `[session]` values that
differ from these defaults, and leaves the `[session]` table out entirely when nothing
differs. A hand-written minimal host therefore stays minimal after a save; re-reading what was
written gives the same configuration. This also means the defaults are part of the schema: a
future change to one would change the meaning of files saved by an earlier Bosun.

## Claude Code sessions

> **Not in this release.** The setting is read and written back, but nothing acts on it: Bosun does
> not track or restore Claude Code sessions. Leave the table out. This section describes the plan in
> ADR-021.

```toml
[claude_sessions]
enabled = false   # restore Claude Code sessions after a reboot or a Terminal exit; ADR-021
```

Not per host: a Claude Code session is not tied to a configured SSH host.

## Remote sessions

> **Not in this release.** Leave `enabled = false`, or leave the table out. If you turn it on with
> valid settings, Bosun opens the local listener described below, but the listener offers no tools,
> so nothing can be started or resumed through it. Bosun does not set up or run the Cloudflare
> Tunnel. This section is for people working on the feature (ADR-024).

```toml
[remote_sessions]
enabled                 = false                          # start and resume Claude Code sessions remotely; ADR-024
development_area        = "%USERPROFILE%\\Development"  # required when enabled
listen_port             = 47821                          # optional; loopback port cloudflared points at
tunnel_hostname         = "bosun.example.com"            # required when enabled
access_team_domain      = "yourteam.cloudflareaccess.com"  # required when enabled
access_audience         = "<AUD tag>"                    # required when enabled
allowed_email           = "you@example.com"              # one of these two is required when enabled
service_token_client_id = "<CF-Access-Client-Id>"        #   (both may be set)
```

Off when the table is absent. When `enabled = true`, a missing or blank `development_area` is a
config error: there is no default folder, because the tools must not guess one. Whether the folder
exists is **not** a config error (bs-4xw.16). It is checked when a remote tool runs, and a folder that
has been renamed or deleted leaves the remote tools unavailable while the rest of Bosun (mounts,
Terminal profiles, reloads, host saves) keeps running. `%VAR%` tokens are kept literal and
expanded at use, as `rclone_config_path` is. Kept separate from `[claude_sessions]`: restore acts only
on the machine, these tools open a way in from outside. The table is bound, validated and written back
by `HostConfigTomlWriter` (bs-4xw.6). Expansion happens in one place,
`RemoteSessionsConfig.ResolveDevelopmentArea`.

The other keys configure the listener that a remote caller reaches through the Cloudflare Tunnel
(ADR-024, bs-4xw.21). Every one of them is read as written: no trimming, no case change.

| Key | Type | Meaning |
|---|---|---|
| `listen_port` | integer, default `47821` | The TCP port Bosun listens on, on `127.0.0.1` only; `cloudflared` is pointed at it. Valid range `1`-`65535`. |
| `tunnel_hostname` | string | The tunnel's public host name, such as `bosun.example.com`. It is the only `Host` header the listener accepts. A bare DNS name: no scheme, port or path, not an IP address, not `localhost`. |
| `access_team_domain` | string | The Cloudflare Zero Trust team domain, such as `yourteam.cloudflareaccess.com`. A bare DNS name, as above. Bosun trusts tokens signed with the keys that domain publishes. |
| `access_audience` | string | The Access application's AUD tag. A token must carry it. |
| `allowed_email` | string, optional | The one email address a signed-in person may use. A blank value counts as not set. |
| `service_token_client_id` | string, optional | The Client ID of the one service token that may call (the `CF-Access-Client-Id` value). A blank value counts as not set. It is an identifier, not a secret: the token's secret never goes in this file. |

Bosun listens only while `enabled = true` and every setting above is valid. Nothing binds when
`enabled` is `false`, whatever the other keys say.

**Round trip.** The string keys are written back when set, exactly as written, and left out when
absent (a blank string stays a blank string). `listen_port` is written back only when it is not
`47821`, as `[session]`'s defaulted keys are: an explicit `listen_port = 47821` is read, but the
file Bosun writes after a host edit leaves it out, and the meaning is the same. All of them are
written while `enabled = false`, so switching the feature off keeps the setup.

**Reloads.** Bosun starts or stops the listener to match `[remote_sessions]` each time
`hosts.toml` reloads and the table has changed: switching `enabled` off stops it, and an edit to a
running listener's settings restarts it. A host edit that leaves the table alone does nothing to it.

**When the listener cannot start** (the development folder is unusable, the port is taken, or the
server throws), nothing listens, the reason is logged, and Bosun shows the Degraded health issue
`remote.listener-failed`. Mounts, Terminal profiles and everything else keep running. Bosun tries
again the next time `hosts.toml` reloads successfully, and when Bosun restarts. The issue clears
when a start succeeds or the feature is switched off.

## Unknown tables and keys

A table or key that this document does not list is **accepted, warned about, and it blocks
host-editor saves** (bs-0vp). Typical causes are a misspelt key (`drve` for `drive`) and a table
written for a newer Bosun.

- **Accepted.** An unknown table or key is not a config error. The file loads and Bosun runs on it;
  the unknown settings have no effect.
- **Warned.** Every load (at startup and on each reload) that finds any writes one log warning
  listing all of them, and shows the Degraded `config.unknown-keys` health issue until a load finds
  none. Each is named by its dotted path and 1-based line, for example
  `hosts.nas.mount.drve (line 14)`. An unknown table is named once, as the table, not once per key
  inside it. The name you chose for a host (`[hosts.<key>]`) is not a key and is never reported.
- **Blocks saves.** The host editor rewrites the whole file from what Bosun understood, so a save
  would delete the unknown settings. While the loaded file has any, **Save** and **Delete** refuse,
  write nothing and make no backup, and the message names each one. Fix the spelling, or remove the
  setting, in the file; the next reload clears the warning and saves work again.
- Keys are case-sensitive: `Display_Name` is unknown.
- **Settings Bosun used to have are ignored, not reported.** An earlier Bosun wrote the settings
  below into every file it saved, and they never had an effect. In its own table each may have any
  value, or be absent: it is not a config error, not an unknown key, and does not stop a save. Saving a
  host from the window leaves both out. Anywhere else the same name is an unknown key.

  | Retired setting | Now |
  |---|---|
  | `global.start_with_windows` | Use **Start with Windows** in the tray icon's menu |
  | `hosts.<key>.probe.deep_probe` | Bosun always checks that SFTP works before it mounts (Invariant I1), and keeps checking a mounted drive (see `global.mounted_deep_probe_interval_seconds`) |

  An earlier Bosun refuses the whole file when a host has no `deep_probe`. To go back to one after
  saving from this version, add `deep_probe = true` to every `[hosts.<key>.probe]` table first.

Every table and key this document describes is covered by a test that loads a file using all of them
with no unknown keys, writes it back through the host editor's writer, and loads the result again.

## Field semantics

| Field | Notes |
|---|---|
| `mount.mode` | `persistent` mounts automatically once probing succeeds. `on-demand` rests in `Ready` and mounts only on user action. `none` disables mounting entirely; terminal features still apply. |
| `mount.drive` | Required when `mode != "none"`. Must be a free letter with a colon. Collisions between hosts that mount are a validation error, not something to auto-resolve. A `mode = "none"` host claims no letter, so an optional leftover `drive` on it never collides (its format is still checked). |
| `mount.vfs_cache_mode` | `writes` is the floor. Validated as an **allow-list** of `{writes, full}`, compared case-insensitively — anything else, including a typo or a differently-cased spelling of a rejected value (`Off`, `OFF`), is a validation error. Absent is not an error: it is defaulted to `writes` in the config layer (`ConfigParser`), so nothing downstream ever sees a null. |
| `mount.network_mode` | Must be `true`. Present as a field for debugging only. An explicit `false` is a validation error. |
| `mount.idle_unmount_seconds` | `0` = never (on-demand only). Negative is a validation error. Otherwise the drive unmounts this many seconds after the last **activity**, not after mounting: activity is a change in rclone's VFS counters (cache bytes or files, uploads running or queued, directory or file listings), sampled about once per `global.mounted_probe_interval_seconds`. It never unmounts while uploads are running, queued or have failed, or while the VFS cannot be read (the unmount is skipped and logged, and the clock restarts). **Known limit:** re-browsing cached folders and re-reading cached files are invisible to rclone and do not keep the drive up. See `ARCHITECTURE.md` §4 rule 7. |
| `probe.interval_seconds` | Polling cadence **while the host is idle** (`Ready` / `Unreachable`). `0` means never poll while idle — the sensible default for on-demand hosts (ADR-008). It does **not** disable probing while the host is `Mounted`; see `mounted_probe_interval_seconds` and ADR-011. |
| `global.mounted_probe_interval_seconds` | Upper bound on the probe interval for a host in `Mounted`. A mounted host is always probed: at `interval_seconds` when that is greater than zero and smaller than this value, otherwise at this value. Bounds worst-case unmount latency to `mounted_probe_interval_seconds × failures_before_unmount` (default 3 minutes). Range `1`-`300`, default `60` (bs-98hb). A mount that has gone bad stays up for this value times `failures_before_unmount` before it is unmounted (Invariant I2), so an unbounded value defeats I2 by waiting; 300 is five times the default and still bounds the wait at 50 minutes in the worst legal combination (300 × 10). An existing config with a larger value is refused at load from this version on (`mounted-probe-interval-too-large`); without a maximum, a large value would also reach a .NET timer, which rejects delays beyond about 49 days. |
| `global.mounted_deep_probe_interval_seconds` | Independent, slower cadence at which a `Mounted` host is also DEEP-probed (`vfs/refresh` of the mount's own VFS root, over loopback HTTP to `rclone rcd`, so the read goes through the mount's own SSH connections — never by touching the drive letter itself; ADR-016's 2026-11-22 amendment). A shallow (TCP) probe only proves the host's port answers; it cannot detect a mount whose SSH channel died while the host stayed reachable (sleep/resume, a network blip shorter than `failures_before_unmount × mounted_probe_interval_seconds`). Deep-probe failures accumulate on their own counter (`ConsecutiveDeepProbeFailures`, kept structurally separate from the shallow probe's `ConsecutiveMountedFailures` — see ADR-016) and drain after a fixed 2 consecutive failures, deliberately fewer than `failures_before_unmount`: a dead mount confirmed by `vfs/refresh` is stronger evidence than a TCP timeout. A deep-probe success resets its own counter. Worst case from a mount's last good deep probe to the start of its drain is `2 × mounted_deep_probe_interval_seconds + 2 × probe_timeout_seconds`, because the next probe is scheduled only after the previous one returns and a failing probe can take the whole timeout: 610 s with the defaults (300 and 5), not 600. Range `1`-`900`, default `300` (bs-98hb): at 900 that worst case is 1860 s, about 31 minutes. An existing config with a larger value is refused at load from this version on (`mounted-deep-probe-interval-too-large`). |
| `session.autostart` / `session.reconnect` / `session.tmux` | Optional (bs-aoq). Defaults `false` / `true` / `false`; see "Required and optional fields". `autostart = true` opens a Windows Terminal tab for the host, but only when Bosun itself starts at Windows login (the Run-key launch, `--autostart`, ADR-018). A manual start, a watchdog restart, a "Restart Bosun" and a config reload open nothing. All autostart hosts open as tabs of one `wt -w 0` window, after the Terminal fragment is written, and independent of `mount.mode` (a `none` host gets its tab) and of rclone (bs-e28). |
| `session.tab_color` / `session.color_scheme` | Optional (bs-aoq). Absent means Windows Terminal's own default, and the fragment profile omits the key. `tab_color` must be `#` followed by 3 or 6 hexadecimal digits (`#RGB`, `#RRGGBB`; either letter case); anything else (`red`, `#RRGGBBAA`, `rgb(...)`, a missing `#`) is `invalid-tab-color` (bs-98hb). Windows Terminal's settings reader (`ConversionTrait<til::color>` in `src/cascadia/TerminalSettingsModel/JsonUtils.h`) accepts only a string of length 4 or 7 starting with `#` and describes the type as "color (#rrggbb, #rgb)"; any other shape fails to convert, which Terminal treats as an invalid setting (the review that reported this said the profile is dropped; that was not verified here, only the format check in Terminal's source was). The host form's tab colour box is outlined and the message appears in its error summary. |
| `global.failures_before_unmount` | Consecutive failed probes of a mounted host before it is unmounted (Invariant I2). Range `1`-`10`, default `3` (bs-1jg). Below `1` a mounted host is never unmounted; above `10` the time a dead mount stays up (this value × the mounted probe interval, 10 minutes at the default 60 s) is long enough that the unmount no longer protects Explorer. |
| `global.probe_timeout_seconds` | How long one probe waits before counting as a failure. Range `1`-`30`, default `5` (bs-1jg). Probes run one at a time on a serial channel, so a long timeout on one dead host delays the probes of every other host. |
| `identity_file` | Path to the private key, `~` expanded (`ExpandHome`). The existence check is a file-system call, so it is **not made** for a UNC or device path (`\\server\share\...`, `//server/...`, `\\?\...`, `\\.\...`, or any path starting with two separators of either kind, or with `\??\`) or for a path on a drive letter that a host mounts (`Z:\keys\id`, `z:/keys/id`; "mounted" means a host whose `mount.mode` is not `none`, with a well-formed `drive`, as for `drive-collision`). Looking on an unreachable share or a dead mount can block, and a key needed to make a mount cannot live on that mount. Both are rejected instead (`identity-file-network-path`, `identity-file-on-mounted-drive`, bs-1jg). Both rules look at the path **after** `~` expansion, because that is the path the file system would be asked about: a redirected home directory can be a UNC share. Use a local path. It must be absolute after `~` expansion (`C:\Users\you\.ssh\id`, `C:/keys/id`, `~/.ssh/id`): a relative path means a different folder to each of the three programs that read it (Bosun's own working directory for the check, the terminal tab's starting directory `%USERPROFILE%` for ssh, and `rclone rcd`'s working directory for `key_file`), so it is refused (`identity-file-not-absolute`, bs-98hb), as are a path on the current drive with no letter (`\keys\id`, `/keys/id`) and a drive-relative one (`C:id`). An existing config with a relative key path is refused from this version on; write the full path. A `$` in the path is refused too (`invalid-identity-file-characters`): rclone expands environment variables in `key_file` (`os.ExpandEnv`, in `ShellExpand` in rclone's `lib/env/env.go`; its documentation says "Leading `~` will be expanded in the file name as will environment variables such as `${RCLONE_CONFIG_DIR}`"), so a `$` in a key path works for ssh and silently breaks the mount. |
| `global.suspend_unmount_timeout_seconds` | How long the suspend handler waits for the unmount-everything drain before handing control back to Windows, and the deadline for a forced unmount of any host draining at that moment (Invariant I8; ARCHITECTURE.md §3 and §4 rule 5). Range `1`-`10`, default `3` (`bs-ajh`; maximum bs-1jg). Microsoft documents that "the system allows approximately two seconds for an application to handle this notification" ([PBT_APMSUSPEND](https://learn.microsoft.com/en-us/windows/win32/power/pbt-apmsuspend)); `3` leaves one second of headroom over that figure. A larger value only blocks `SystemEvents`' single notification thread for longer than Windows will wait, delaying every other subscriber in the process. Whatever the drain did not finish is recovered on resume by re-derivation (ADR-017). |
| `session.reconnect` | Wraps the ssh invocation in a `cmd.exe` loop (`FragmentProfileGenerator.WrapWithReconnectLoop`, bs-ew1, reshaped by bs-ghrz). Exit code 255 (the connection dropped) reconnects; **any other exit code ends the tab with that code**, 0 (the user typed `exit`) included. **Exit 9009**, `cmd.exe`'s "command not found" (here `ssh.exe` is not on `PATH`), prints `Bosun: ssh.exe was not found ...` and stops at once; it is at least 255, so the loop compares for equality rather than with `if errorlevel 255`, which would retry it forever. **Growing pause:** after each dropped connection the tab prints `Bosun: connection lost -- reconnecting in N s -- Ctrl+C to stop` and waits, 5 s first, doubling each time (5, 10, 20, 40), then tries again, so the network has about 75 s to come back after a drop or a resume. The wait is `ping -n N+1 127.0.0.1`, not `timeout`: `timeout.exe` needs a console for input and returns at once without one (checked: with stdin redirected it exits with "Input redirection is not supported" and no delay), `ping` does not need one, and Ctrl+C ends the wait and the loop (checked in a real console). **Give-up:** `MaxReconnectAttempts` = 5 quick failures in a row end the tab with `Bosun: giving up after 5 failed attempts in a row -- last exit code N`. **Reset:** a connection that lasted 60 s or longer (`ReconnectStableSeconds`) starts the count and the pause again from the beginning, so a tab that survives several separate drops is not ended by their total. The run time is measured with `!TIME!` (seconds since midnight, a day added if the clock wrapped): a run longer than 24 hours reads as shorter and counts as one quick failure, and a clock change during a run skews that one reading; neither does more than that. Ctrl+C reaches the loop only while it is waiting, because while ssh runs it sends Ctrl+C to the remote side. |
| `session.tmux` | Strongly recommended. Reconnect gives a *new shell* otherwise — scrollback and working directory are lost. tmux makes reconnection resume the actual session. |
| `claude_sessions.enabled` | **Not in this release: nothing acts on it.** As planned, `true` makes Bosun generate its Claude Code plugin, watch session records, and restore sessions lost to a reboot, shutdown, logoff, or Terminal exit (ADR-021). Absent, whether the field or the whole `[claude_sessions]` table, means `false`: turning it on leads to a plugin the user installs into their own Claude Code configuration, so it is never on by default. `HostConfigTomlWriter` must round-trip this table (ADR-019). |

## Validation rules

**Principle:** any `[global]` value that feeds a safety decision carries a
documented range, and validation rejects outside it. The rules below stop the
holes found so far; the principle is what stops the next field arriving
unguarded. `failures_before_unmount` had no rule at all until this pass — `0`
validated cleanly and, depending on how the comparison against it was written,
meant either "unmount on the very next probe tick" or, the direction actually
observed in `MountSupervisor`, "never unmount" — a silent Invariant I2
violation reachable from a config file, not a code bug. Every numeric
`[global]` field, and every per-host field that gates a safety decision (mount
floor, unmount trigger), gets the same treatment: a range, in this table, with
a validation rule enforcing it.

Reject the whole config and surface the error if any of the following holds. On a reload, Bosun keeps
the previous config. At startup there is none, so mounting stays off until the file is fixed and Bosun
is restarted.

- a missing or blank required field, a value of the wrong type, or a `mount.mode` other than
  `persistent`, `on-demand` or `none`. These are found while the file is read (`ConfigParser`), before
  the rules below
- duplicate host key (see note below — this cannot reach `ConfigValidator`) or
  duplicate `display_name` (compared **case-insensitively**: `"Prod"` and
  `"prod"` collide, because `wt -p` resolution is undocumented on a tie and
  a differently-cased duplicate is the same hazard as an exact one)
- two hosts claiming the same drive letter. A host with `mode = "none"` claims
  **no** letter (it mounts nothing), so a leftover `drive = "N:"` on a
  shell-only host does not collide with another host that mounts N:. Its
  letter's *format* is still validated (the `drive` pattern rule below), because
  that rule is unconditional. The host editor's drive-letter picker applies the same
  rule
- `mode != "none"` with no `drive` or no `remote_path`
- `drive` not matching `^[D-Z]:$` (A–C reserved)
- `vfs_cache_mode`, when present, not one of `{writes, full}` (**allow-list**,
  compared case-insensitively — not a deny-list of `{off, minimal}`; see the
  field semantics table above)
- `network_mode` explicitly `false` (Invariant I7 requires `--network-mode` on
  every mount; `null`/absent is not rejected — only an explicit `false`)
- `idle_unmount_seconds` negative
- `identity_file` path does not resolve to an existing file (`identity-file-not-found`). The
  check is never made, and these two rules fire instead, for the following (bs-1jg; both look
  at the path after `~` expansion):
  - `identity-file-network-path` — the path starts with two separators of either kind
    (`\\server\share\id`, `//server/share/id`, and the `\\?\` and `\\.\` long-path and device
    prefixes), or with the NT object prefix `\??\` (`\??\UNC\server\share\id`). Looking for a
    file on an unreachable share can block.
  - `identity-file-not-absolute` (bs-98hb) — after `~` expansion the path is not fully qualified:
    a relative path (`id`, `keys\id`, `.\id`), one on the current drive with no letter (`\keys\id`,
    `/keys/id`) or a drive-relative one (`C:id`). The existence check is not called. It is
    checked after the two rules around it, so `Z:id` on a mounted drive is still reported as
    `identity-file-on-mounted-drive`. An empty value is left to `identity-file-not-found`.
    `~/x`, `~\x`, `C:\x` and `C:/x` pass this rule.
  - `identity-file-on-mounted-drive` — the path begins with `<letter>:` for a letter a host
    mounts (compared case-insensitively, either separator, drive-relative `Z:id` included). A
    `mode = "none"` host mounts nothing, and a drive that fails the format rule below cannot be
    mounted, so neither counts. The drive can hang while its host is unreachable, and a key
    needed to make the mount cannot live on the mount.
- a host value that reaches the `ssh` command line outside its allow-list (bs-6fj). These five
  values are placed into `ssh [-t] -i "<identity_file>" -p <port> -- <user>@<hostname> [tmux new -A -s <session>]`,
  which `cmd.exe` runs when `session.reconnect` is on. A value outside the allow-list is
  **rejected at load — never escaped or rewritten**, because a value that needed escaping is not
  one the author meant. Each rule has its own id, and all of them apply to every host, whatever
  its `mount.mode`:
  - `invalid-hostname` — `hostname` is not one of: an RFC 1123 DNS name (ASCII letters, digits
    and `-` in dot-separated labels of 1–63 characters, no label starting or ending with `-`,
    253 characters in total); an IPv4 literal (`192.0.2.10` is
    a legal DNS-grammar string, so it passes by the same rule); or an **unbracketed** IPv6
    literal (`2001:db8::1`). A single-label alias such as `nas` passes. A leading `-` fails,
    because every label must start with a letter or digit. Also rejected: an empty value, a
    trailing dot, `_`, non-ASCII letters, a bracketed IPv6 (`[2001:db8::1]`), an IPv6 zone id
    (`fe80::1%eth0` — it contains `%`), and any of `& | " % ! ) ^ ;`, whitespace or a newline.
    Unbracketed IPv6 is the form to write: ssh takes the host as everything after the last `@`,
    and OpenSSH 9.7 on Windows resolved `ssh -G -- someuser@2001:db8::1` to hostname
    `2001:db8::1` and user `someuser`. Brackets are not needed in `user@host`, and `scp` /
    `ssh://` URI syntax is not what Bosun emits.
  - `invalid-user` — `user` is empty, starts with `-`, or contains anything outside
    `[A-Za-z0-9._-]`. `user@domain` and `DOMAIN\user` forms are therefore rejected.
  - `invalid-port` — `port` outside `1`–`65535`.
  - `invalid-tmux-session` — `session.tmux_session`, **when a value is given** (whatever
    `session.tmux` says), starts with `-` or contains anything outside `[A-Za-z0-9._-]`. An empty
    or absent value is not this rule's business: with `tmux = true` it is
    `tmux-requires-session` (below), and with `tmux = false` it is fine.
  - `invalid-identity-file-characters` — `identity_file` contains a double quote (`"`), `%`, `!`, `$`
    or a control character (newline, tab, NUL, ...), or ends with a backslash (which would turn the
    closing quote into a literal `\"`). The path is placed inside double quotes in a
    `cmd.exe` command line, where these are the characters that break out of the quotes or are
    expanded. Only a leading `~` is ever expanded (`ExpandHome`), so `%VAR%` was never supported.
    `$` is rejected because rclone expands `$name` and `${name}` in `key_file` (see the
    `identity_file` row above) and ssh does not. It is looked for after `~` is expanded, because that
    is the path rclone gets: `~/x` is refused when the user profile folder itself contains `$`.
    This rule is separate from `identity-file-not-found`; a path can trip both.

  `BuildSshInvocation` also writes `--` immediately before `<user>@<hostname>` (after every
  option), so ssh can never read the destination as an option. That is a second layer; the
  rules above are the guard.
- `backoff_seconds` empty or containing non-positive values
- `probe.interval_seconds` negative
- `session.tab_color`, when present, not `#` followed by exactly 3 or 6 hexadecimal digits
  (rule `invalid-tab-color`, bs-98hb): `#abc` and `#2D5F3F` are valid; `red`, `#abcd`,
  `#2D5F3F80`, a missing `#`, or any surrounding whitespace is not. A blank value is the same
  as absent. See the `session.tab_color` row above for what Windows Terminal accepts.
- `global.mounted_probe_interval_seconds` zero or negative — a mounted host must
  always have a probe cadence (ADR-011). Absent is **not** an error: it defaults
  to `60`, consistent with every other `[global]` field.
- `global.mounted_probe_interval_seconds` greater than `300` (rule
  `mounted-probe-interval-too-large`, bs-98hb). `300` is valid. The value times
  `failures_before_unmount` is how long a dead mount stays up (Invariant I2), and a value
  past about 49 days of seconds would not even be accepted by a .NET timer.
- `global.mounted_deep_probe_interval_seconds` zero or negative — a mounted host
  must always have a deep-probe cadence too, not just a shallow one (ADR-016).
  Absent is **not** an error: it defaults to `300`, consistent with every other
  `[global]` field.
- `global.mounted_deep_probe_interval_seconds` greater than `900` (rule
  `mounted-deep-probe-interval-too-large`, bs-98hb). `900` is valid. The deep probe is
  what notices a mount whose SSH channel died while the host stayed reachable, so its
  cadence is the delay before such a mount is drained (ADR-016).
- `global.failures_before_unmount` less than `1` — below `1` a mounted host is
  never unmounted on probe failure (Invariant I2). `1` is the boundary and is
  valid: it means unmount on the very next consecutive failure.
- `global.failures_before_unmount` greater than `10` (rule
  `failures-before-unmount-too-large`, bs-1jg). `10` is valid. The threshold times the
  probe interval is how long a dead mount stays up, so a very large value defeats
  Invariant I2 by waiting too long.
- `global.probe_timeout_seconds` zero or negative
- `global.probe_timeout_seconds` greater than `30` (rule `probe-timeout-too-large`, bs-1jg).
  `30` is valid. Probes share one serial channel, so a long timeout stalls the probes of
  every other host.
- `global.rclone_rc_port` outside `1`–`65535`
- `global.suspend_unmount_timeout_seconds` zero or negative — Invariant I8
  requires everything unmounted within this window before the machine sleeps.
- `global.suspend_unmount_timeout_seconds` greater than `10` (rule
  `suspend-unmount-timeout-too-large`, bs-1jg). `10` is valid. Windows allows about two
  seconds for `PBT_APMSUSPEND`; a longer wait only blocks the `SystemEvents` thread.
- a host key whose derived rclone remote name (`bosun-<key>`) rclone would reject
  (rule `invalid-rclone-remote-name`, bs-3ip). The rule is rclone's own config-name
  grammar, `configNameRe` in
  [`fs/fspath/path.go`](https://github.com/rclone/rclone/blob/master/fs/fspath/path.go):
  `[\w\p{L}\p{N}.+@]+(?:[ -]+[\w\p{L}\p{N}.+@-]+)*` — letters, digits, `_` `-` `.`
  `+` `@` and space, not starting with `-` or space, not ending with space. Because
  of the `bosun-` prefix, every TOML *bare* key (`[A-Za-z0-9_-]`) is always legal;
  the rule bites on quoted keys such as `[hosts."a:b"]`, `[hosts."trailing "]` or
  `[hosts.""]`. Applies to every host regardless of `mount.mode`, since a remote is
  provisioned for each.
- `session.tmux = true` with a null, absent or empty `session.tmux_session` — otherwise
  `FragmentProfileGenerator` silently falls back to a shared default session name
  (`"main"`), which is defence-in-depth, not something authors should rely on.
- `remote_sessions.enabled = true` with a null, absent or blank `remote_sessions.development_area`
  (rule `remote-sessions-development-area-required`, bs-4xw.6). There is no default folder.
  Only the literal value is read: validation does not expand `%VAR%` and does not touch the file
  system, so a development folder that does not exist is **not** a validation error. A missing folder
  switches off only the remote tools; each tool checks the folder when it runs (bs-4xw.16). Nothing
  in `[remote_sessions]` is checked while `enabled` is `false`, so a stale path in a disabled table
  does not stop Bosun starting.
- with `remote_sessions.enabled = true` (bs-4xw.21), each of these is an error; none is checked
  while `enabled` is `false`:
  - `listen_port` outside `1`-`65535` (rule `remote-sessions-listen-port-invalid`)
  - `listen_port` equal to `global.rclone_rc_port` (rule `remote-sessions-listen-port-clashes-rclone`,
    bs-4xw.22): rclone's control server starts first and holds that port, so the listener could
    only fail at runtime. Not reported when `listen_port` is already out of range: that has its
    own rule, and the clash would only repeat it
  - `tunnel_hostname` missing or blank (`remote-sessions-tunnel-hostname-required`), or not a bare
    public DNS host name (`remote-sessions-tunnel-hostname-invalid`)
  - `access_team_domain` missing or blank (`remote-sessions-access-team-domain-required`), or not a
    bare public DNS host name (`remote-sessions-access-team-domain-invalid`)
  - `access_audience` missing or blank (`remote-sessions-access-audience-required`)
  - neither `allowed_email` nor `service_token_client_id` set (`remote-sessions-identity-required`);
    either one alone is enough
  - `allowed_email` or `service_token_client_id` with leading or trailing whitespace
    (`remote-sessions-allowed-email-invalid`, `remote-sessions-service-token-client-id-invalid`)
  - any other problem the listener's own options check finds (`remote-sessions-options-invalid`).
    The validator runs that check on the options the config would build, so a config that
    validates always yields options the listener accepts.
  Whether the port is free is not checked here: it is a runtime failure, reported as the
  `remote.listener-failed` health issue.

**Note on "duplicate host key":** this cannot actually reach `ConfigValidator`.
Tomlyn rejects a TOML document that redefines a table (`[hosts.jump]` appearing
twice) at **parse** time, before binding — see
`ConfigSchemaConformanceTests.Toml_DuplicateHostKey_IsRejectedRatherThanLastOneWinning`.
It is listed here for completeness of the invariant ("no two hosts share an
identity"), not because `ConfigValidator` contains, or should ever grow, code
looking for it — that condition cannot occur by the time a `BosunConfig`
exists to validate.
