# Operations & Runbook

This page has two parts.

**If you use Bosun**, read the first part:

- [Prerequisites](#prerequisites): what must be on the PC, and where Bosun looks for rclone
- [Configuration](#configuration): where the settings are, and adding your first host
- [Importing hosts](#importing-hosts) from PuTTY, WinSCP, FileZilla and others
- [rclone remotes](#rclone-remotes): checking a host's connection by hand
- [Failure triage](#failure-triage): **what to do when something goes wrong**
- [Logs](#logs), and what *Copy diagnostics* collects
- [Updating and uninstalling](#updating-and-uninstalling)

**If you work on Bosun**, the second part starts at [Running the tests](#running-the-tests). It also has
[Releasing](#releasing), the long [Manual test protocol](#manual-test-protocol), and the plan for
[Claude Code session restore](#claude-code-session-restore-not-in-this-release), which is not in this release.

Names such as `bs-947m` are issue numbers and `ADR-012` is an entry in [`DECISIONS.md`](DECISIONS.md). They
say where something came from; you do not need them to follow a step.

## Prerequisites

To use Bosun, follow [*Requirements*](../README.md#requirements) and [*Install*](../README.md#install) in the
README. In short: Windows Terminal and the OpenSSH client, WinFsp and rclone for the drives, and an SSH key for
each host. A drive needs a key with no passphrase.

To work on Bosun, run `scripts/dev-setup.ps1`. It installs WinFsp, rclone, and uv, checks for Windows
Terminal and the .NET SDK, and prints the Graphify and Beads setup commands.

### RCLONE_* environment variables

rclone treats any `RCLONE_<FLAG>` environment variable as that flag, and the
background rclone inherits Bosun's environment. So a variable such as
`RCLONE_VFS_CACHE_MODE` or `RCLONE_CONFIG`, set for your user account, changes
how every drive mounts, and Bosun's config check does not see it. Bosun leaves
them in place but, when rclone starts, logs a warning that names them (never
their values): `rclone will inherit N RCLONE_* environment variable(s) that
Bosun does not set or check ...`. If you see it and did not mean those
variables for Bosun, remove them in *System Properties > Environment
Variables*, then sign out and back in. Bosun's own `RCLONE_RC_USER` and
`RCLONE_RC_PASS` are not listed (bs-947m).

### Where Bosun looks for rclone

Bosun looks for `rclone.exe` on `PATH` first. If `PATH` does not have it, Bosun
tries these places, in this order, and logs which one it used
(`Using rclone from <source>: <path>`):

1. `%LOCALAPPDATA%\rclone\rclone.exe`
2. `%ProgramFiles%\rclone\rclone.exe`
3. winget: `%LOCALAPPDATA%\Microsoft\WinGet\Links\rclone.exe`, then
   `%LOCALAPPDATA%\Microsoft\WinGet\Packages\Rclone.Rclone_*\rclone-*\rclone.exe`,
   then the same package path under `%ProgramFiles%\WinGet\Packages` (machine-wide
   installs). The `*` parts are a source/hash and a version that winget chooses.
4. scoop: `%SCOOP%\shims\rclone.exe`, or `%USERPROFILE%\scoop\shims\rclone.exe`
5. Chocolatey: `%ChocolateyInstall%\bin\rclone.exe`, or
   `%ProgramData%\chocolatey\bin\rclone.exe`

The reason for the fallbacks: a program only reads `PATH` when it starts. If rclone
was installed (and added to `PATH`) after Bosun, or after the Explorer session that
launched Bosun, started, Bosun cannot see the change even though `rclone.exe` is in
a standard place. The search is repeated on every start attempt, so **Restart
rclone** in the Repair menu, or restarting Bosun, finds an rclone installed in
one of the places above without a sign-out. An rclone installed somewhere else is
found only through `PATH`, and a restarted Bosun inherits `PATH` from the program
that launched it (usually Explorer), so after changing `PATH` sign out and back in.

If rclone is in none of these places and not on `PATH`, put it on `PATH` or in
one of the folders above. There is no `rclone_path` setting yet.

## Configuration

Your configuration and your logs are both under `%LOCALAPPDATA%\Bosun` (ADR-012
Decision 4):

```
%LOCALAPPDATA%\Bosun\hosts.toml   -- your configuration
%LOCALAPPDATA%\Bosun\logs\        -- rolling daily logs, capped at 200 MB (see Logs)
```

On first run, if `hosts.toml` does not exist yet, Bosun creates the directory and
writes a template with a `[global]` block and one example host, commented out —
it configures zero hosts deliberately (a template that tried to mount
`nas.example.internal` on first launch would be worse than no config at all). To
bring a host up, press **Add Host...** or **Import...** in the window, or add a
`[hosts.<key>]` section to the file and save it. Bosun applies the change while it
runs; you do not need to restart it. An empty window is the
expected first-run path, not an error. Because there is nothing else to see,
Bosun shows its main window on first run however it was started (at Windows
login, after a restart by the watchdog, or by hand), once per run. The
window reads **No hosts configured yet**, shows the full path of `hosts.toml`
(select it to copy), and has an **Add Host...** button. The same panel appears
whenever the loaded config holds no hosts. If `hosts.toml` exists but is invalid,
the panel does not appear; the banner explains the problem instead.

If `hosts.toml` is wrong when Bosun **starts** (it does not parse, or fails validation), Bosun keeps
running but mounts nothing and does not write the Terminal profiles. The banner reads **hosts.toml is
invalid** and lists the errors. Fix the file and restart Bosun.

If you save a mistake while Bosun is **running**, it keeps the last good configuration. The banner
reads **hosts.toml has errors and was not reloaded**. Fix the file and save it; no restart is needed.

Saving a host in the window rewrites the whole file, so your comments are lost. The previous text is kept
as `hosts.toml.bak` in the same folder.

The repository has a fuller example, [`config/hosts.example.toml`](../config/hosts.example.toml), with
three kinds of host. Bosun does not copy it for you. [`CONFIG-SCHEMA.md`](CONFIG-SCHEMA.md) describes every
setting.

**Starting Bosun when you sign in.** Tick **Start with Windows** in the tray icon's menu. No
setting in `hosts.toml` does this.

## Importing hosts

The window's **Import...** button fills in the new-host form from a connection another
tool saved. Choose where to import from; nothing is read until you do:

| Source | Read from |
|---|---|
| OpenSSH config | `%USERPROFILE%\.ssh\config` (and the files it `Include`s) |
| FileZilla | `%APPDATA%\FileZilla\sitemanager.xml` (or **Choose file...**) |
| PuTTY | the registry key `HKEY_CURRENT_USER\Software\SimonTatham\PuTTY\Sessions` |
| WinSCP | the registry key `HKEY_CURRENT_USER\Software\Martin Prikryl\WinSCP 2\Sessions`, otherwise `%APPDATA%\WinSCP.ini` (or **Choose file...**) |
| rclone | the sftp remotes in Bosun's configured rclone configuration file (`rclone_config_path`), or **Choose file...** |
| Bitvise | a profile file (`.bscp` or `.tlp`) you choose |

A source that is not there says so and names the place Bosun looked. Pick one connection;
connections Bosun cannot use are listed with the reason and cannot be picked. A connection
whose host, user and port are already configured is marked, and can still be imported. Then
Bosun asks for the host's short name and opens the ordinary new-host form with what it found.
**Nothing is saved until you press Save**, and cancelling at any step changes nothing.

- **Passwords and passphrases are never read.** Only host, port, user, key file and starting folder are.
- **OpenSSH config:** the list shows names only. After you press Import, Bosun asks `ssh -G` about that one name,
  because ssh evaluates `Match exec` lines in the config by running their commands. When the config sets no
  `User`, ssh reports your Windows account name; Bosun fills it in and says it may be a guess.
- **A PuTTY `.ppk` key** cannot be read by ssh or rclone. Bosun offers to write a new copy in OpenSSH format,
  at a place you choose in a save dialog (it suggests one beside the `.ppk`, or, when that place is not allowed or is
  your `.ssh` folder, `%LOCALAPPDATA%\Bosun\keys`). The copy has **no passphrase**, only your Windows account can read
  it, and the `.ppk` is not changed. It cannot be saved on a network path or drive, or on a drive letter one of your
  hosts mounts. If you decline or cancel, the key file field stays empty and the form says why. If you then cancel
  the form, Bosun tells you where the new key file is; it is yours to keep or delete.
- **A passphrase-protected `.ppk`** is not converted, and a protected key cannot mount a drive today (Bosun gives
  rclone no way to unlock it). The key file field stays empty. To use that key anyway, make an unprotected OpenSSH copy yourself:
  in PuTTYgen load the key (it asks for the passphrase), empty both passphrase boxes, then *Conversions* >
  *Export OpenSSH key*, and choose that file in the form. That is a copy of your key without its protection; keep
  it somewhere only you can read. (These steps have not been tried end to end.)

## rclone remotes

Bosun creates its own sftp remotes from `hosts.toml` via `config/create`, so you
do not normally hand-edit `rclone.conf`. The remote for the host `[hosts.example-nas]` is called
`bosun-example-nas`. To check that rclone can reach it, list its top folder:

```powershell
rclone lsd bosun-example-nas:
```

If that fails, Bosun's mounts for that host will fail too. Fix it at the rclone
layer first.

## Failure triage

When something goes wrong:

1. Open Bosun's window (left-click the tray icon). Read the banner at the top, if there is one, and the text in
   the host's row.
2. Use the button the banner offers, or **Repair** in the tray menu.
3. If that does not help, find the symptom below.
4. To report a problem, use **Copy diagnostics** first, before you restart anything. See
   [`CONTRIBUTING.md`](../CONTRIBUTING.md) for what to send, and read the files before you share them: they
   hold your host names and user names.

A few rows mention an invariant (I2, I7) or an ADR. Those are for people working on Bosun.

| Symptom | First check |
|---|---|
| Explorer hangs on a drive | Choose **Repair** > **Restart rclone** in the tray menu. If Bosun does not respond either, end `rclone.exe` in Task Manager; the drive should then disappear (neither has been tried on a real hang yet). This is a bug: Bosun should have unmounted the drive when the host went away (ADR-005). Please report it with **Copy diagnostics**. |
| Banner says **hosts.toml is invalid** | The file was wrong when Bosun started, so nothing is mounted. The banner lists each error. Fix `%LOCALAPPDATA%\Bosun\hosts.toml`, then restart Bosun. |
| Banner says **hosts.toml has errors and was not reloaded** | Your last edit has a mistake, so Bosun still uses the settings from before it. The banner lists each error. Fix the file and save it; the banner clears by itself. |
| Banner says **WinFsp is not installed** | Drives are off; Terminal profiles still work. Install it (`winget install WinFsp.WinFsp`), then restart Bosun. |
| Banner says **Another program is using rclone's control port**, or **Another rclone is answering on Bosun's control port** | Something else holds port 5572 (`rclone_rc_port`), often an rclone you started yourself. Close that program and press **Restart rclone**, or set another `rclone_rc_port` in `hosts.toml` and restart Bosun. |
| Banner says "rclone was not found" | The message lists every place Bosun looked (PATH first, then the install locations in *Where Bosun looks for rclone*). If rclone is installed somewhere not on that list, add it to `PATH` and sign out and back in. If it was only just installed to a listed place, press **Restart rclone** in the banner (or restart Bosun). Mounting is off until rclone is found; terminal profiles and SSH sessions keep working. The log shows `Using rclone from <source>: <path>` once it is found. |
| Drive never appears | Read the host's row: it says why. An on-demand host mounts only when you choose **Mount**. A drive you unmounted yourself stays unmounted until you choose **Mount** or restart Bosun. If the row shows an SFTP or key error, try `rclone lsd bosun-<key>:` in PowerShell (see *rclone remotes*): it fails the same way with more detail. A key that has a passphrase cannot mount a drive. |
| Host row says **P: is not mounted -- P: is already in use by something else on this PC. Free the letter or choose another drive for this host.** (the sentence stands alone, with no "mount failed N times; last error:" before it, as for a host-key refusal) | rclone refused to mount at that letter because Windows already has something there: a USB disk, a `subst` drive, a `net use` mapping. `mountpoint path already exists: P:` is the line rclone logged, and it is in Bosun's log too (`mount/mount failed for ...`). Free the letter (disconnect the other drive, `net use P: /delete`, `subst P: /d`) or give the host another `drive` in `hosts.toml`. Bosun keeps retrying on the mount-retry ladder and mounts once the letter is free. The wording is read from rclone's source and not yet observed; if a taken letter shows rclone's own text instead, the wording differs (report it). |
| Host row says **Host key not verified: connect once through this host's Terminal profile, then Bosun will mount it.** | Bosun checks each host's SSH key against `%USERPROFILE%\.ssh\known_hosts`, the file `ssh.exe` uses (ADR-025), and this host's key is not in it. The host answered; Bosun declined to trust it, so nothing is mounted. Open the host's Terminal profile and connect once. With `StrictHostKeyChecking accept-new` in `~\.ssh\config`, `ssh.exe` records the key; otherwise answer its prompt. Bosun never writes to `known_hosts`. The next scheduled attempt then mounts the host (attempts are paced on the mount-retry ladder, so allow up to the slowest `backoff_seconds` step). |
| Host row says **Host key does not match known_hosts. Check the server; …** | `known_hosts` has a different key for this host than the one the server presented. Either the server's key really changed (a reinstall, a new server at the same name), or something else is answering at its address. Do not just delete the line. Confirm with whoever runs the server, then remove the old line from `known_hosts` and connect once through the Terminal profile. |
| Host row says **No known_hosts file at %USERPROFILE%\.ssh\known_hosts, so no host can be verified.** | The file does not exist, so no host can mount. Connect to each host once through its Terminal profile; `ssh.exe` creates the file when it records the first key. |
| Drive appears then vanishes | Expected on probe failure — check whether the host is genuinely reachable. If the host row says `mount failed ...; last error: P: is presented as a Fixed drive instead of a network drive`, the drive appeared and Bosun unmounted it on purpose: rclone mounted it but did not honour `--network-mode` (Invariant I7), which would make Explorer misbehave. Check the rclone version and its `mount/mount` handling of `network_mode`; Bosun retries on the mount-retry ladder, so the drive may flash up again until the cause is fixed. Other reasons seen here: `does not exist (drive type NoRootDirectory)` (rclone reported success but no drive letter is there) and `could not verify that P: is a network drive` (the drive type could not be read; the message carries the exception). |
| Terminal profiles missing | Terminal reports **nothing** when a fragment fails to parse — no toast, no UI surface, no default log entry; it skips that fragment and loads the rest. Profiles appearing in the dropdown is the only confirmation available. Check `%LOCALAPPDATA%\Microsoft\Windows Terminal\Fragments\Bosun\bosun.json` exists and is valid JSON, then restart Terminal. Bosun's own log records each write. (The Store-vs-unpackaged path distinction is a red herring — see ADR-006's amendment.) |
| Profile opens but the connection fails | Bosun connects with the host's own `hostname`, `port`, `user` and `identity_file` (ADR-013 Amendment 1), so check those first. Reproduce exactly what the profile runs: `ssh -i "<identity_file>" -p <port> -- <user>@<hostname>`. `Could not resolve hostname` means the `hostname` field is wrong, not that an `ssh_config` alias is missing — none is needed. If a Terminal profile still runs the old `ssh <host-key>` form, its fragment predates the amendment; restart Bosun to rewrite it. |
| `ssh: no key found` / `failed to parse private key file` | `identity_file` points at a **public** key (`.pub`) or a PuTTY `.ppk`. rclone and ssh both need the OpenSSH-format private half. For a `.ppk` without a passphrase, use **Import...** > PuTTY (or any source that names that key): Bosun offers to write an OpenSSH copy (see *Importing hosts*). For a passphrase-protected `.ppk`, Bosun does not convert it; follow the PuTTYgen steps under *Importing hosts*. Export a Bitvise key via *Client key manager* → *Export* → OpenSSH format. |
| Profile lost its colours or font after a rename | Terminal derives profile identity from the GUID, and Bosun derives that GUID from the host's **config key**, not `display_name` (ADR-013). Renaming `display_name` should be safe; renaming the TOML key is what creates a new profile. |
| Terminal profiles duplicated | Something wrote to `settings.json`. Invariant I5 violation. |
| Files fail to save from an editor | `vfs_cache_mode` below `writes`. Validation should have caught this. |
| Banner says **hosts.toml has settings Bosun does not recognise** (`config.unknown-keys`), or the host editor says `Nothing was saved. '…' has settings Bosun does not recognise: …` | `hosts.toml` loaded and Bosun is running on it, but it holds tables or keys Bosun does not know, listed with their line numbers (for example `hosts.nas.mount.drve (line 14)`). The usual cause is a misspelt key, so the setting is doing nothing. It can also be a table written for a newer Bosun. The host editor refuses to save or delete while any are present, because a save rewrites the whole file and would delete them. Open the file, correct the spelling or remove the lines, and save it: Bosun reloads, the banner clears, and the host editor works again. The same list is in the log as one `does not recognise` warning per load. There are no repair buttons, because nothing but editing the file fixes it. See `docs/CONFIG-SCHEMA.md`, "Unknown tables and keys". |
| The health banner is showing, or a drive is stuck | Use the repair buttons in the banner, or **Repair** in the tray menu (ADR-020). *Restart rclone* replaces `rclone rcd` and reconciles every host. *Unmount all & re-probe* drops every mounted drive and brings persistent hosts back after a fresh check (it does not park hosts or un-park ones you unmounted). *Restart Bosun* starts a fresh Bosun and shows its window; it does not count against the watchdog's restart limit. Each asks first if a drive would disconnect. Use **Copy diagnostics** before restarting if you want to keep the evidence. |
| Banner reads **A drive could not be unmounted** (or **Some drives could not be unmounted**), issue `mount.drain-stuck` | rclone has not confirmed a drive unmounted, even after the forced unmount, for 2 minutes (ADR-020, `bs-7nc`). The drive letter may still show in Explorer, and Explorer may hang on it. The log has `Unmount for <key> at <drive> did not confirm within 10s; escalating to forced unmount`, then `Drain of <key> at <drive> has been unconfirmed for ... requesting ONE automatic rclone restart`. Bosun asks rclone to restart itself once for this (the banner says how that ended); the restart drops every mount, and persistent hosts remount after a fresh probe. The banner clears when the drive is confirmed gone, normally within seconds of rclone coming back. If the text says Bosun will not restart rclone again by itself, or the drive is still there after a restart, press **Restart rclone** in the banner; if that fails too, **Copy diagnostics**, then **Restart Bosun**. Bosun requests at most one automatic restart per drain and one per 10 minutes. |
| Banner reads **rclone is not answering mount requests**, issue `rclone.mount-calls-stuck` | rclone has not answered Bosun's last 3 checks of its mounts (each runs every 30 seconds and waits 10) and no drive is being unmounted at the time (ADR-020, `bs-92d`). Drives that are already mounted may keep working; Bosun cannot mount, unmount or check them until rclone answers. The log has repeating `Reconciliation: mount/listmounts failed ... rc timeout` warnings, then `rclone has not answered mount/listmounts for 3 reconciliation ticks in a row; requesting ONE automatic rclone restart`. Bosun asks rclone to restart itself once for this (the banner says how that ended); the restart drops every mount, and persistent hosts remount after a fresh probe. The banner clears at the first check rclone answers. If the text says Bosun will not restart rclone again by itself, or it stays after a restart, press **Restart rclone** in the banner; if that fails too, **Copy diagnostics**, then **Restart Bosun**. Bosun requests at most one automatic restart per episode and one per 10 minutes, counting restarts for a stuck drive. If the text says it restarted rclone less than ten minutes ago, it will try again once that has passed, or you can press **Restart rclone** now. |
| Red tray icon and a banner reading **The mount supervisor failed to start: …** | Nothing is being probed or mounted this session, and nothing will retry. The text after the colon is the real exception message (the tooltip may cut it short; the banner shows it whole). Typical cause: a startup dependency the program could not build, which is a Bosun bug rather than something wrong with your hosts. Find the full exception in the log (search for `Failed to start the mount supervisor`), then **Restart Bosun**. Terminal profiles still work. The window will list no hosts. **Copy diagnostics** still works: `hosts.json` reads `unavailable: <reason>`, and `startup.json` and `summary.txt` carry the supervisor's failure message. |
| "Bosun restarted itself" notice | The watchdog found the mount supervisor stalled and restarted Bosun (the window stays hidden for that). The notice gives the time and reason; **Dismiss** removes it, or it goes after 24 hours. The log has the details. |

## Logs

`%LOCALAPPDATA%\Bosun\logs\` — rolling daily. Every state transition is logged
with the host, from-state, to-state, and trigger. When filing a bug, this is the
part that matters.

**Level.** The log is at Information. For a more detailed trace, set the
`BOSUN_LOG_LEVEL` environment variable to `Debug` (or `Verbose`) and restart
Bosun:

```
setx BOSUN_LOG_LEVEL Debug       -- then quit and start Bosun again
setx BOSUN_LOG_LEVEL ""          -- back to Information
```

It is read once at startup, from the environment Bosun is launched in, so a Bosun
started at login needs you to sign out and in again after `setx`. A value that is
not a level name is ignored, and the log says so in its first lines. Debug is meant
for a session spent chasing a problem, not for leaving on. The level is an
environment variable and not a `hosts.toml` key because the logger starts before
the configuration is read, and a failure to read it is exactly when you want Debug.
`Microsoft.*` and `System.*` log only warnings and errors at every level.

**Size.** Each day gets its own file, `bosun-yyyyMMdd.log`. A file that reaches
20 MB rolls to `bosun-yyyyMMdd_001.log`, then `_002`, and so on, and Bosun keeps
the newest 10 files. The log directory therefore never holds more than 200 MB. On
an ordinary day that means about ten days of history.

**A fault that keeps happening is logged once.** When something fails on a timer
(rclone not answering, `mount/listmounts` failing, an unmount that cannot get
through), the log shows the first failure in full, then nothing, then a short line
about every ten minutes:

```
rclone rcd start: still failing: rclone rcd started but did not become healthy ... HTTP 401 ... (41 attempts since 09:14)
```

A change in the kind of failure (HTTP 401 becoming connection refused) is logged at
once, and so is recovery (`... working again after 150 failed attempts since 09:14`).
So a long outage reads as a few lines, not thousands. Stack traces appear only for
exceptions Bosun did not expect; a 401, a refused connection or an rc timeout is
described in words.

**What a bundle holds.** *Copy diagnostics* includes every `*.log` file modified in
the last three days, rolled `_001` files included. It also holds `summary.txt` (open
this first), the health issues, `startup.json` (config state and errors, WinFsp, rclone
and the supervisor's own start failure), `hosts.json`, the rclone processes and the rc
port's owner, `drives.json`, `rclone-mounts.json` (rclone's own list of mounts from
`mount/listmounts`, to compare with `drives.json`; only asked when rclone answers),
`events.json`, `version.txt`, the config with secrets masked, and
`bootstrap-failures.log` (the last 64 KiB of `%TEMP%\Bosun\bootstrap-failures.log`, only if
it exists). A section that cannot be collected says why and the rest are still written.
If any could not be, the dialog after the bundle opens says "Diagnostics bundle written with N
collection problems" and lists the first few; `summary.txt` lists them all. A section that is
`unavailable` because the supervisor or rclone is down is the state being diagnosed, not a
collection problem.

**Before you share a bundle.** It is not anonymous. `summary.txt` has a **PRIVACY** section that lists, in
plain words, which personal details are still in the zip (host names and addresses, user names, key file
paths, mounted folders, drive letters, remote-session identifiers, your Windows user name in paths, log and
event text) and what Bosun removed (passwords, tokens, private keys, Bearer and Cloudflare Access values,
URL user names and passwords). Read it, and open the files it names if you are unsure. Bosun keeps the 5
newest bundles in `%LOCALAPPDATA%\Bosun\diagnostics\` and deletes older ones each time it writes a new
one; it deletes only files named like `bosun-diagnostics-<yyyyMMdd-HHmmss>.zip`. Copy a bundle somewhere
else to keep it.

## Updating and uninstalling

To update, and to remove Bosun, follow [*Update*](../README.md#update) and
[*Uninstall*](../README.md#uninstall) in the README. Three things those steps leave behind:

- `%TEMP%\Bosun`, which holds a small log if Bosun ever failed before its normal log was open. You can
  delete it.
- WinFsp and rclone. Bosun does not remove them. If nothing else on your PC uses them, uninstall them in
  *Settings > Apps*, or with `winget uninstall`.
- Lines in `%USERPROFILE%\.ssh\known_hosts`. `ssh.exe` added those when you accepted a host key, and
  ssh still uses them. Leave them.

Removing a host in Bosun does not remove its `bosun-<key>` section from rclone's configuration file.
Delete the section by hand if you want it gone.

---

**The user's guide ends here.** The rest of this page is for people who build, test and release Bosun.

## Running the tests

```powershell
dotnet test                                                       # the default suite
dotnet test --settings tests/Bosun.Tests/integration.runsettings  # integration tests only
```

The default suite is **safe by construction**: `tests/Bosun.Tests/bosun.runsettings` excludes the
`Integration` category, and the test project applies it via `RunSettingsFilePath`, so a bare
`dotnet test` cannot reach a live `rclone rcd`, WinFsp, a drive letter, a real SFTP host, or the
real Windows Terminal fragment path. Everything in it uses fakes and injected time. CI inherits
the same default.

Integration tests touch real components and can mount real drives — run them deliberately, on a
machine where a wedged Explorer would be an inconvenience rather than a disaster.

Mark such a test with `[Trait(TestCategories.Category, TestCategories.Integration)]`.

> A command-line `--filter` is **ANDed** with the default rather than replacing it, so
> `--filter "Category=Integration"` yields `(Category!=Integration)&(Category=Integration)` and
> silently matches nothing — it looks like a clean run. Use `--settings` as shown above.

## Updating your own copy from a checkout

`scripts/update-local.ps1` (PowerShell 7.6 or later, not as administrator) builds the checkout and
replaces `publish\Bosun.exe`. It builds and checks your `hosts.toml` with the new build's own rules
while the current Bosun keeps running, then waits for you to choose Exit from the tray, installs,
starts Bosun, and checks that each persistent drive comes back. It never stops Bosun itself and never
changes `hosts.toml`. The old build is kept as `publish\Bosun.exe.previous`, and a copy of your settings as
`hosts.toml.previous` beside `hosts.toml`, because an older build can refuse a file a newer one saved. `-CheckOnly` stops after
the checks.

## Releasing

A release is a `v*` tag on a commit that is already on `main`. Pushing the tag runs
`.github/workflows/release.yml`, which, in order:

1. refuses the run unless it is on a tag and the tagged commit is an ancestor of `origin/main`;
2. restores, builds, and runs the **full** test suite (a failure stops the release
   before anything is uploaded);
3. publishes `Bosun.exe` (the publish shape lives in `src/Bosun/Bosun.csproj`);
4. attaches `Bosun.exe` and `Bosun.exe.sha256` to the GitHub release. Check a download with
   `sha256sum --check Bosun.exe.sha256`, or compare `(Get-FileHash Bosun.exe).Hash` with the file.

The exe's version is the tag without its `v`; the workflow refuses a tag that is not `v1.2.3` or
`v1.2.3-suffix`. Any other build says `0.0.0-local` plus the commit.

To re-run a release for an existing tag, use *Run workflow* and pick the **tag**, not a branch.

## Manual test protocol

These cannot be automated and must be run by hand before any release. They are
written for the hardware the project is actually used on: a Windows **desktop**
(no lid, no dock, never moves between networks) with the hosts on the same LAN.
The two failure modes that matter in practice are an **overnight sleep** (T1) and a
**network interruption** (T2). They are the tests behind `CLAUDE.md` §7 items 4 and 5.

Two rules for using this section:

- **"Done" means performed, not passed.** Record that a test was performed, and
  separately whether it passed. A test that could not be performed validly (the
  machine never slept, the kill did not take) is `VOID`, not `PASS`. Use the results
  table at the end of the tests and leave a cell empty until the run has happened.
- **Everything here was derived from the code and the ADRs, not from a run.** The
  "Expected" lines say what the design predicts. Nothing in this section has been
  observed on the real machine yet. When what you see differs from an Expected
  line, that difference is the finding; do not bend the line to match.

### Before you start

1. **Which Bosun.** Run the Bosun you use day to day, as yourself, started the way
   you normally start it. Do not run any of this from a worktree under
   `.claude\worktrees\`: a Bosun started there drives the same real rclone port, the
   same drive letters and the same Terminal fragment file. The exception is T9 part E,
   T12 and T13, which need a Debug build of Bosun built from your main checkout (never
   from a worktree) with a fault switched on: see *Shared steps > Debug build with an
   injected fault*.
2. **Which host.** Any LAN host that Bosun can already mount over SFTP with a key.
   Check first that `rclone lsd bosun-<key>:` works (see *rclone remotes*). The
   tests below call it "the test host". Keep its address and key out of anything
   you commit (Invariant I9); the commands below read them from variables.
3. **Which settings.** T1 to T4, T7, T8, T10 and T11 need the test host configured
   `mode = "persistent"`. T5 and T9 need it (or a second host) configured
   `mode = "on-demand"`. T16 leaves your hosts as they are and adds one throwaway
   on-demand host for its Part C. To change a setting: quit Bosun from the tray (**Exit**),
   edit `%LOCALAPPDATA%\Bosun\hosts.toml`, start Bosun. Put every value back when
   the test is done.
4. **Write down your effective numbers.** The expected timings below are
   formulas in these values. Read them from `hosts.toml` (defaults in brackets) and
   write them in the results notes:

   | Symbol | Meaning | Default |
   |---|---|---|
   | `I` | Mounted shallow-probe interval: `min(probe.interval_seconds, global.mounted_probe_interval_seconds)`; just `mounted_probe_interval_seconds` when `probe.interval_seconds = 0` | 60 s |
   | `N` | `global.failures_before_unmount` | 3 |
   | `U` | shallow worst case, `I × N` | 180 s |
   | `D` | `global.mounted_deep_probe_interval_seconds` | 300 s |
   | `2D` | two deep-probe intervals (ADR-016: two consecutive failures); the worst case is `2D + 2P` | 600 s |
   | `P` | `global.probe_timeout_seconds` | 5 s |
   | `B` | `global.suspend_unmount_timeout_seconds`, the suspend budget | 3 s |
   | rc port | `global.rclone_rc_port` | 5572 |

5. **Open a PowerShell window and paste this block.** It sets the variables the
   steps use and defines two helpers. The helpers are read-only except that `Test-BosunDrive`
   starts a background job.

   ```powershell
   $H       = '<address of the test host>'
   $Key     = '<the host key: the name in [hosts.<key>]>'
   $Drive   = 'P:'                                  # the host's mount.drive
   $Scratch = "$Drive\bosun-protocol-scratch"       # every test writes only here
   $Log     = "$env:LOCALAPPDATA\Bosun\logs"

   # Log: print log entries whose MESSAGE matches a regex, each with its timestamp.
   # (Each entry is two lines: a header with time, level and source, then the message.)
   function Get-BosunLog {
       param([Parameter(Mandatory)][string]$Pattern, [string]$Dir = $Log)
       Get-ChildItem -Path $Dir -Filter 'bosun-*.log' | Sort-Object Name | ForEach-Object {
           $header = ''
           foreach ($line in Get-Content -LiteralPath $_.FullName) {
               if ($line -match '^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3} ') { $header = $line }
               elseif ($line -match $Pattern) { '{0} | {1}' -f $header, $line }
           }
       }
   }

   # Drive check: ask whether a path answers within a time limit, without hanging this window.
   function Test-BosunDrive {
       param([Parameter(Mandatory)][string]$Path, [int]$TimeoutSeconds = 10)
       $job = Start-Job -ArgumentList $Path -ScriptBlock {
           param($p)
           Get-ChildItem -LiteralPath $p -ErrorAction Stop | Select-Object -First 5 | Out-Null
           'ok'
       }
       if (Wait-Job $job -Timeout $TimeoutSeconds) {
           $result = Receive-Job $job -ErrorAction SilentlyContinue
           Remove-Job $job -Force
           if ($result -eq 'ok') { 'ANSWERED' } else { 'ERROR (the path returned an error, e.g. the drive letter is absent)' }
       } else {
           "NO ANSWER within $TimeoutSeconds s (the job is left running; close this PowerShell window)"
       }
   }
   ```

6. **Make the scratch folder, once**, after the host is `Mounted`:
   `New-Item -ItemType Directory $Scratch`. It is created under the mount's
   `remote_path` on the host, so use a host where one empty folder there is
   acceptable. **Every test writes only inside `$Scratch`.** Cleanup at the very end:
   delete the files you created (`Get-ChildItem $Scratch` lists them), then
   `Remove-Item $Scratch` without `-Recurse`, so it refuses if anything unexpected
   is in it.
7. **Know the risk.** T1, T2, T3 and T7 exist to catch a wedged drive letter, and a
   wedged drive letter can hang File Explorer for the whole session. Save your
   work and close Explorer windows you care about first. If Explorer does hang,
   two recoveries, neither verified on this machine: end `rclone.exe` in Task
   Manager (WinFsp should drop the drive letter and Bosun should start rcd again),
   or use **Repair > Restart rclone** from the tray.
8. **Check sleep works.** `powercfg /a` should list `Standby (S3)` as available. If
   the machine uses modern standby (`Standby (S0 Low Power Idle)`) the suspend
   events may arrive differently; the Bosun log lines in T1 and T8 are the
   evidence of what actually happened, and a run with no
   `System event: power suspend` line is `VOID`.

### Shared steps

The tests refer to these by name.

**Log. Read the log.** Entries are two lines each, so a plain `Select-String` on the
message loses the timestamp. Use the helper: `Get-BosunLog 'transitioned'` lists
every state change with its time; `Get-BosunLog 'suspend|resume|network address'`
lists the system events. A day's log is `%LOCALAPPDATA%\Bosun\logs\bosun-yyyyMMdd.log`,
so an overnight test spans two files; the helper reads them all in order. To see
warnings and errors with their messages:

```powershell
Select-String -Path "$Log\bosun-*.log" -Pattern '\[(WRN|ERR|CRT|FTL)\]' -Context 0,1
```

**Drive check. Does the drive answer?** `Test-BosunDrive $Scratch`. It returns `ANSWERED`,
`ERROR` (the letter is absent) or `NO ANSWER`. Do not use `Get-PSDrive`, `Get-Volume`,
`dir P:` or `.IsReady` / `.TotalSize` on a mount you suspect is dead: they read the
volume and can hang this window. Listing drive types is safe, because it does not
read the volume (it is what Bosun itself does):

```powershell
[IO.DriveInfo]::GetDrives() | ForEach-Object { '{0} {1}' -f $_.Name, $_.DriveType }
```

A healthy Bosun mount reads `Network` (`P:\ Network`). `Fixed` is a bug (Invariant I7).

**Mounts. What does rclone think is mounted?** Three ways, in order of preference:

1. The Bosun window: the host row reads `P: is mounted`, and *Copy diagnostics*
   (the Bundle shared step) writes `rclone-mounts.json` and a `RCLONE MOUNTS` section in
   `summary.txt`, which lists rclone's own mounts next to the logical drives.
2. The rc port. The default is **5572** on `127.0.0.1`; confirm who holds it with
   `Get-NetTCPConnection -LocalPort 5572 -State Listen | Select LocalAddress,LocalPort,OwningProcess`
   (substitute your `rclone_rc_port`).
3. A hand-typed call: `rclone rc --url :5572 --user bosun --pass <password> mount/listmounts`.
   **You cannot normally do this.** Bosun generates a random rc password on each
   launch, passes it to rcd in the `RCLONE_RC_PASS` environment variable, and never
   writes it down; without it the call fails with HTTP 401. If you really need it,
   Sysinternals Process Explorer shows the environment of `rclone.exe`
   (Properties > Environment). That is reading Bosun's secret, and it changes at
   every Bosun start, so prefer ways 1 and 2. The reply, when it works, is
   `{"mountPoints":[{"Fs":"bosun-<key>:<remote_path>","MountPoint":"P:","MountedOn":"..."}]}`.

**Window. The Bosun window and tray.** The window row for a host reads, for example,
`P: is mounted`, `P: unmounting...`, `P: is not mounted -- host unreachable after 3
consecutive failed probes`, or `P: is not mounted -- on-demand; mount it from the
tray when you need it`. The tray icon is green when healthy, amber when degraded,
red when something is faulted. A mounted drive with files that failed to upload
(`Q: is mounted, but 2 files failed to upload`) is degraded: the icon is amber and
its tooltip names the host. After a mounted drive is lost without anyone asking for
it (the host failed its shallow or deep probe, or reconciliation found the mount gone
and you did not cause that), the tray shows a notification that starts
`<display name> was unmounted` and ends with the reason (the transition's trigger text).
Unmounts you or the configuration asked for -- your own unmount, a sleep, an idle
timeout, a host edit or removal in the editor, **Repair > Unmount all & re-probe**, or a
mount attempt that failed before the drive appeared -- raise no notification; they are
still in the log and the window. Separately, when Bosun itself enters a faulted state (the
tray icon turns red: rclone not found, WinFsp missing, supervision stopped, ...), one
notification titled `Bosun` names the problem in the same words as the window banner. It
appears once per fault, not once per retry, and not during the first moments after Bosun
starts while rclone is still coming up.

**Fault build. Debug build with an injected fault** *(bs-uzk)*. T9 part E, T12 and T13 need
something to go wrong that cannot be provoked safely on a real install, so a **Debug**
build of Bosun can be told to inject one fault, through the `BOSUN_FAULT` environment
variable. A Release build (the one you normally run, and the one that ships) does not
contain the variable's name and does not look at it: setting `BOSUN_FAULT` for it does
nothing. The values, which may be combined with commas (`supervisor-start,ui-exception`):

| `BOSUN_FAULT` | What Bosun does | Test |
|---|---|---|
| `supervisor-start` | The mount supervisor cannot be built, so it never starts. Everything else starts normally. | T12 |
| `ui-exception` | About 5 s after the UI is up, one exception is thrown on the UI thread. Once per process start. | T13 |
| `rcd-unavailable-at-resume` | After each system resume, `core/version` and `mount/mount` fail as if rcd were not answering, for `BOSUN_FAULT_SECONDS` seconds (default **120**). rcd itself keeps running and `mount/unmount` and `mount/listmounts` still work. | T9 part E |

An unrecognised value, or a `BOSUN_FAULT_SECONDS` that is not a number between 0 and 86400,
is ignored and logged as a warning. The Debug build is otherwise the same program: **it uses
your real `hosts.toml`, your real logs, the real rc port, your real drive letters and the
real Terminal fragment.** Persistent hosts mount and the fragment is rewritten exactly as
for the Release build, which is why the first step is to quit that one.

*Steps F1 to F4. The tests name them and give the value of `$Fault` to use.*

1. **Quit every running Bosun.** Tray > **Exit** on the one you normally run, then
   `Get-Process Bosun, rclone -ErrorAction SilentlyContinue`.
   **Expected:** no output. Bosun allows one instance per user; a second launch only brings the
   running one to the front and exits, so with a Release Bosun still running the Debug build
   never starts and no fault is in effect (the log then has no `FAULT INJECTION` line: `VOID`).
   Never run this from a worktree under `.claude\worktrees\`; use your main checkout.
2. **Build the Debug exe**, from the repo root of your main checkout:

   ```powershell
   $Repo     = '<path of your main checkout of the repo>'
   $DebugExe = "$Repo\src\Bosun\bin\Debug\net10.0-windows\win-x64\Bosun.exe"
   Set-Location $Repo
   dotnet build -c Debug
   Test-Path $DebugExe
   ```

   **Expected:** `Build succeeded.` with `0 Warning(s)` and `0 Error(s)`, then `True`. Rebuild
   after every `git pull`. The build does not touch the Release exe you normally run.
3. **Set the variable in this PowerShell session and start the exe from it.** Use the window where
   you pasted the helper block (*Before you start*, step 5), so `Get-BosunLog` exists. A process reads
   its environment when it starts, so the variable must be set in the session that launches it:

   ```powershell
   $Fault = 'supervisor-start'        # the value the test names
   $env:BOSUN_FAULT = $Fault
   # $env:BOSUN_FAULT_SECONDS = '900' # only T9 part E, and only if the test says so
   Start-Process -FilePath $DebugExe
   ```

   **Expected:** the tray icon appears, and within a few seconds
   `Get-BosunLog 'FAULT INJECTION'` prints a `[WRN]`-level line for each fault you named, starting
   `FAULT INJECTION ACTIVE (BOSUN_FAULT=<value>)` and ending `not a real fault`. If it prints nothing,
   this is not the Debug exe with the variable set; stop, the result is `VOID`.
4. **Put things back.** Tray > **Exit** on the Debug Bosun, then
   `Remove-Item Env:BOSUN_FAULT, Env:BOSUN_FAULT_SECONDS -ErrorAction SilentlyContinue` (or close
   the window) and start your normal Bosun. **Expected:** it starts as usual, green or amber, and
   no new `FAULT INJECTION` line appears in the log after your normal Bosun's start.

Every injected failure is logged as a warning that says it is injected. When you read a log
afterwards, a line containing `FAULT INJECTION` or `BOSUN_FAULT=` marks everything that follows as
part of the test, not a defect to report.

**Bundle. Copy diagnostics.** Tray menu > *Copy diagnostics*, or the button in the window.
Explorer opens on `%LOCALAPPDATA%\Bosun\diagnostics\bosun-diagnostics-<yyyyMMdd-HHmmss>.zip`.
Open `summary.txt` first. `hosts.json` holds the supervisor's in-memory transition
history (see *Reading the transition log*). See T14 for what the bundle should contain.

**Timing.** Write down wall-clock times to the second at every action. Log lines
carry millisecond timestamps with your local offset; compare against your own notes.
`Get-Date -Format 'HH:mm:ss.fff'` gives the current time in the same shape.

### Suggested order

Quick tests first, the overnight one last, so a mistake in the setup does not cost a
night: T11, T16, T17, TA, T14, T4, T5, T9, T8, T15, T10, T3, T2, T7, T6, then T1. T12, T13 and T9 part E
need the Debug build with an injected fault (*Shared steps > Debug build with an injected
fault*), so do them together in one sitting, after the tests above that use your normal
Bosun. The whole set takes a few hours of attended time plus the overnight sleep.

### T1 — Overnight sleep, host still reachable  *(CLAUDE.md §7 item 4)*

The desktop sleeps for hours with a mount up. The host stays on the LAN, so its TCP
port 22 keeps answering after wake: the shallow probe cannot tell a healthy mount
from one whose SSH channel died in the night. Bosun's defences are the unmount on
suspend (Invariant I8) and, if that was missed, the forced shallow-and-deep probe on
resume (ADR-017) and the recurring deep probe (ADR-016).

1. In the evening, with the test host `Mounted`: run the drive check (expect `ANSWERED`), then
   write a marker: `Set-Content "$Scratch\t1-before.txt" (Get-Date -Format o)`.
   Leave the test host powered on and on the network. Do not unplug anything.
   **Expected:** the window row reads `P: is mounted`; the drive check prints `ANSWERED`.
2. Start > Power > Sleep. Note the time. Leave it until morning.
3. In the morning, wake the machine from the keyboard and note the time. **Do not
   open the drive.** Within a few seconds press Win+E and open *This PC*, then open
   a local folder (for example Documents) and go back.
   **Expected:** Explorer opens and responds at every click, no "Not responding" in a
   title bar, no freeze longer than a couple of seconds. The drive letter may be
   present or absent at this moment; either is acceptable here.
4. Confirm the machine really slept:
   `Get-WinEvent -FilterHashtable @{LogName='System'; ProviderName='Microsoft-Windows-Kernel-Power'; Id=42,107; StartTime=(Get-Date).AddDays(-1)} | Select TimeCreated,Id,Message`
   (42 is "entering sleep", 107 is "resumed from sleep"; modern standby logs
   different events). Then `Get-BosunLog 'System event: power|system (suspend|resume) event'`.
   **Expected:** a `System event: power suspend` line before the sleep, a
   `System event: power resume` line after the wake, and the Kernel-Power times
   agree with yours. No suspend line means the machine did not sleep as far as
   Bosun can tell: mark the run `VOID`.
5. Read the suspend side: `Get-BosunLog "$Key|suspend"`, around the time you slept.
   **Expected (route A, the clean one):**
   - `Trigger: system suspend event -- issuing SuspendAsync (Invariant I8 budget: 3s)`
   - `Host <key> transitioned Mounted -> Draining (trigger: system suspend)`
   - `Unmount confirmed for <key> at P: (reason: system suspend)`
   - `Host <key> transitioned Draining -> Disabled (trigger: drain completed: system suspend)`
   - `Trigger: system suspend event -- drain confirmed within the 3s budget`

   If instead you see `the 3s suspend budget (Invariant I8) elapsed before the
   drain confirmed`, the suspend unmount was best-effort and may not have finished
   (route B). That is allowed by the design but is a recorded observation: note it,
   and expect the resume side to carry the recovery (next step).
6. Read the resume side: `Get-BosunLog "$Key|resume|network address|Forced deep probe"`.
   **Expected, route A:**
   - `Trigger: system resume event -- issuing ResumeAsync`
   - `transitioned Disabled -> Probing (trigger: resume: previously enabled)`
   - `transitioned Probing -> Ready (trigger: initial probe succeeded (resume: previously enabled))`
   - `transitioned Ready -> Mounting (trigger: persistent tier: auto-mount on becoming Ready)`
   - `transitioned Mounting -> Mounted (trigger: mount/mount succeeded)`

   It is also acceptable if the network was not up yet at the instant of wake: the
   first probe then fails (`Probing -> Unreachable (trigger: initial probe failed:
   ... (resume: previously enabled))`) and a later `network address changed` event
   or the backoff ladder brings the host to `Ready` and then `Mounted`.

   **Expected, route B (the mount survived the sleep without being unmounted):**
   instead of the `Disabled -> Probing` chain, either nothing (the forced shallow
   and deep probes on resume found the mount healthy, which is a pass), or
   `Forced deep probe failed for mounted host <key> immediately after resume` followed by
   `transitioned Mounted -> Draining (trigger: deep probe failed immediately after resume: SSH channel confirmed dead post-transition ...)`,
   then the same `Disabled -> Probing -> Ready -> Mounting -> Mounted` chain.
7. About a minute after the wake: run the drive check, read the marker back
   (`Get-Content "$Scratch\t1-before.txt"`), write a second one
   (`Set-Content "$Scratch\t1-after.txt" (Get-Date -Format o)`).
   **Expected:** the drive letter is either absent (still remounting) or the drive check prints
   `ANSWERED`. The drive check printing `NO ANSWER` while the letter is present is a failure.
   Ten minutes after the wake: window row `P: is mounted`, the drive check `ANSWERED`, marker intact.
8. Look for anything unexpected from the whole night with the warnings-and-errors
   command in the Log shared step.
   **Expected:** no `[ERR]` or `[CRT]` entries between the suspend and ten minutes
   after the wake; every `[WRN]` is explained by the chain above.

**PASS** when all of: Explorer stayed responsive (step 3); the suspend and resume
events are in the log (step 4); a minute after wake the drive was absent or
`ANSWERED` (step 7); ten minutes after wake the host was `Mounted`, the drive check `ANSWERED` and
the marker intact (step 7); no unexplained error (step 8).
**FAIL** on any of: Explorer hung; the letter present with `NO ANSWER` a minute after
wake; not `Mounted` ten minutes after wake while the test host was reachable; Bosun
no longer running. Copy the matching log lines into the results notes either way.

### T2 — Network interruption shorter than the unmount threshold  *(CLAUDE.md §7 item 5)*

The link is lost for less than `U = I × N` (180 s by default), then restored. The
interruption is too short to trip the shallow-failure threshold and long enough to
possibly kill the SSH channel under the mount. Use **30 s**. Run both variants.

**Variant A: the desktop's own link goes down.**

1. Test host `Mounted`; the drive check prints `ANSWERED`. Marker: `Set-Content "$Scratch\t2a-before.txt" (Get-Date -Format o)`.
2. Pull the desktop's network cable (or turn the adapter off in Settings > Network
   & internet). Note the time. Do not touch the drive.
3. Ten to fifteen seconds in, press Win+E, open *This PC*, then a local folder.
   **Expected:** Explorer responds throughout.
4. At 30 s, restore the link. Note the time.
5. Read what Bosun saw: `Get-BosunLog "$Key|network address|Forced deep probe"`.
   Two routes, depending on whether Windows raised an address-change event for
   your link loss. Record which one happened.

   **Route A1: Bosun saw the link go down** (what the design expects when your own link drops; not yet seen on this machine).
   **Expected:** shortly after the link drops (the event is debounced for 0.75 s,
   at most 5 s):
   - `System event: network address changed (settled after debounce, or capped)`
   - `Trigger: network address change event -- issuing NetworkChangedAsync`
   - `Forced deep probe failed for mounted host <key> immediately after network change (...)`
   - `transitioned Mounted -> Draining (trigger: deep probe failed immediately after network change: SSH channel confirmed dead post-transition ...)`
   - `Unmount confirmed for <key> ...`, then `Draining -> Disabled`

   The drive letter is gone within roughly 15 s of the link loss (debounce, a
   shallow probe and a deep probe, each bounded by `P`, then the unmount),
   with the tray notification `<display name> was unmounted ...`. **This is the
   design working, not a failure:** ADR-017 treats a failed deep probe right after a
   network change as conclusive, so the drive is taken down even though 30 s is
   below `U`. After the link returns, expect another `network address changed` line,
   then `Unreachable -> Ready (trigger: probe succeeded (network change: bypass backoff))`
   (or `Probing -> Ready`), `Ready -> Mounting (trigger: persistent tier: auto-mount on becoming Ready)`,
   `Mounting -> Mounted`.

   **Route A2: no network-change line at all** (Windows did not raise one).
   **Expected:** at most `Mounted probe failed for <key> (...): 1/3 consecutive failures`
   (or 2/3, never 3/3 if the interruption was under `U`), and no drain from the
   shallow probe. The mount then either kept working (pass) or has a dead channel
   under it, which only the deep probe can find: T7's rule applies, so its
   `Mounted -> Draining` line must come within `2D + 2P` of the link returning (610 s
   with defaults; ADR-016's 2026-11-02 amendment). Do not browse the drive while you wait.
6. Five minutes after the link returned (route A2 with a drain: five minutes after its
   `Mounted -> Draining` line): window row, then the drive check, then the marker.
   **Expected:** the row reads `P: is mounted`, the drive check prints `ANSWERED`,
   `t2a-before.txt` reads back intact.

**Variant B: the interruption is somewhere the desktop cannot see.** Pull the cable
between your switch and the test host (or the host's own cable), for 30 s, so the
desktop's link never drops.

7. Repeat steps 1, 3 and 4 with that cable (marker `t2b-before.txt`).
   **Expected:** no `network address changed` line (the desktop saw nothing). The
   shallow probe sees at most a failure or two: `Mounted probe failed for <key>
   (...): 1/3 consecutive failures`, then silence once the host answers again.
8. After the cable is back, wait up to `2D + 2P` (610 s with defaults), watching only
   the window row and the log. Then the drive check and the marker.
   **Expected, either of:** the mount kept working, so no further warnings and the drive check
   prints `ANSWERED`; **or** the channel died, so warnings
   `Deep probe failed for mounted host <key> (...): 1/2 consecutive deep-probe
   failures`, then `2/2`, then `Mounted -> Draining (trigger: 2 consecutive
   deep-probe failures while mounted ...)` within `2D + 2P` of the cable coming back,
   then a remount.

**PASS** when, for both variants: Explorer stayed responsive wherever you tested it;
no present-but-unanswering drive outlasted `2D + 2P` after the link returned; and five
minutes after the link returned (if a drain was needed, five minutes after its
`Mounted -> Draining` line) the host was `Mounted`, the drive check `ANSWERED` and the marker intact.
**FAIL** otherwise. Which of A1
or A2 happened, and whether B's mount survived, go in the notes: they are findings
about your network, not pass or fail.

### T3 — Host dies while mounted

1. Test host `Mounted`; the drive check prints `ANSWERED`. Power the host off, or pull the host's
   own network cable. (If the host is a NAS with its own web interface, a clean
   shutdown is fine. Do not unplug the desktop's cable: that is T2.) Note the time `t0`.
2. At about `t0 + 20 s` open *This PC* and a local folder, then run `dir C:\` in
   another window.
   **Expected:** responsive. This is the claim under test: while the host is gone and
   the drive is still listed, only things that touch the drive may wait.
3. Watch `Get-BosunLog "$Key"` (rerun it as you wait).
   **Expected:** on each mounted-probe interval, one more
   `Mounted probe failed for <key> (<outcome>): 1/3 consecutive failures`, then `2/3`,
   then `3/3`; then
   `transitioned Mounted -> Draining (trigger: 3 consecutive mounted-probe failures (threshold 3))`,
   `Unmount confirmed for <key> ...`, `Draining -> Disabled (trigger: drain completed: 3 consecutive ...)`,
   then `Disabled -> Probing (trigger: auto re-enable after drain)` and
   `Probing -> Unreachable (trigger: initial probe failed: ... (auto re-enable after drain))`.
   The tray shows the `<display name> was unmounted ...` notification. The window
   row reads `P: is not mounted -- host unreachable after N consecutive failed probes`.
   The drive letter is gone from the drive-type listing (see the Drive check shared step).
4. Note when the `Mounted -> Draining` line was logged and when the letter
   disappeared.
   **Expected:** `Draining` within `I × N + P` of `t0` (180 s + 5 s by default); the
   letter gone within about 15 s after that.
5. Power the host back on. Wait.
   **Expected:** a persistent host keeps polling on the backoff ladder
   (5, 15, 30, 60, then 300 s), so the drive is back within about 5 minutes of the
   host answering: `Unreachable -> Ready (trigger: probe succeeded (...))`,
   `Ready -> Mounting`, `Mounting -> Mounted`. Marker check:
   `Set-Content "$Scratch\t3-after.txt" (Get-Date -Format o)`.

**PASS** when step 2 stayed responsive, step 4's bound held, and step 5 brought the
drive back unaided within 5 minutes. **FAIL** if Explorer hung, the drive outlived
the bound, or no notification fired.

### T4 — Drag and drop

1. Make a throwaway file: `$f="$env:TEMP\bosun-t4.bin"; $b=New-Object byte[] 5MB; (New-Object Random).NextBytes($b); [IO.File]::WriteAllBytes($f,$b); (Get-FileHash $f).Hash`.
   Note the hash.
2. In Explorer, open `%TEMP%` and the scratch folder on the mounted drive side by
   side. Drag `bosun-t4.bin` into the scratch folder.
   **Expected:** the copy completes with no error dialog; the file appears at 5,242,880 bytes.
3. Make a local folder `%TEMP%\bosun-t4-back`. Drag the file from the scratch folder
   into it.
   **Expected:** completes; then
   `Get-FileHash "$Scratch\bosun-t4.bin", "$env:TEMP\bosun-t4-back\bosun-t4.bin"` shows the
   same hash as step 1 for both.
4. Editing in place (Invariant I6): in Notepad create `$Scratch\t4-note.txt`, type a
   line, save, close, reopen.
   **Expected:** saves without an error; the line is still there.
5. `Get-BosunLog 'transitioned'` for the period of the test.
   **Expected:** no new transition for the host: ordinary file work does not
   unmount anything.
6. Clean up: delete `bosun-t4.bin` and `t4-note.txt` from `$Scratch`, and the two
   local temp items.

**PASS** when both hashes match, the note saves, and step 5 shows no transition.
**FAIL** otherwise.

### T5 — Idle unmount

Needs an on-demand host: set `mode = "on-demand"` and `idle_unmount_seconds = 120`
for the test host (or a second host), restart Bosun. Then `T = 120` below.

1. Tray > the host > **Mount**. Note the time.
   **Expected:** `transitioned Ready -> Mounting (trigger: user/persistent mount request)`,
   `Mounting -> Mounted (trigger: mount/mount succeeded)`; the tray item for the host
   now offers **Unmount** and **Open in Explorer**.
2. Leave the drive completely alone, with no Explorer window on it, for `T` seconds.
   **Expected:** about `T` after the mount (bs-obf: counted from the last activity rclone
   reported, and rclone may itself list the drive root just after the mount, which the
   next sample reads as activity, so allow up to one mounted-probe interval more, 60 s by
   default),
   `transitioned Mounted -> Draining (trigger: idle timeout (120s without activity))`,
   then `Unmount confirmed ...`, `Draining -> Disabled (trigger: drain completed: idle timeout ...)`,
   `Disabled -> Probing (trigger: auto re-enable after drain)`, `Probing -> Ready`.
   The tray shows **no** notification: an idle unmount is what the configuration asked
   for (bs-p97), so only the log and the window record it. The window row
   reads `P: is not mounted -- on-demand; mount it from the tray when you need it`.
3. Check the letter is gone (drive-type listing in the drive check) and that **Mount** is offered again.

**PASS (T5)** when the unmount happens between `T - 15 s` and `T + 75 s` after the mount
(the extra 60 s is the sampling interval described above) and the host ends in `Ready`, not
`Unreachable` and not parked. **FAIL** otherwise.

**T5b: activity postpones it (bs-obf).**
`docs/ARCHITECTURE.md` §4 rule 7: the idle unmount comes after the period *without
activity*, where activity is a change in rclone's VFS counters (cache bytes or files,
uploads running or queued, listings), sampled about once a minute. Using the drive must
keep it mounted. To check:

4. Mount again. At about 80 s, write a file: `Set-Content "$Scratch\t5b.txt" (Get-Date -Format o)`.
   Wait to 130 s after the mount.
   **Expected:** still `Mounted` at 130 s (the original 120 s deadline passed without
   an unmount), and the unmount comes roughly 120 s after the write is *sampled*, i.e.
   between about 200 s and 265 s after the mount (`Mounted -> Draining (trigger: idle
   timeout ...)`). If the host unmounts at about 120 s after the mount, the activity
   was not seen: record it and attach the log lines that start `Could not sample VFS
   activity` or `Not idle-unmounting`, which name the reason (most likely, no `vfs/list`
   name equal to `bosun-<key>:<remote_path>`). Do not edit the Expected line.

**T5c: the known limit (documented, not a defect).** Mount again, open a folder and a file
that were read before so that rclone serves them from its cache, and keep re-reading them
for longer than `T`. **Expected:** the host unmounts about `T` after the last change rclone
reported, even though you were still reading, because cached reads are invisible to rclone
rc (`docs/ARCHITECTURE.md` §4 rule 7). Record it; this is not a FAIL.

### T6 — Crash recovery

`ADR-020` binds the `rclone.exe` that Bosun starts to Bosun's life with a Job
Object, so killing Bosun should take its rclone, and the drive letters, down with it.
The adopt-or-clear path (`startup: adopted existing mount`) is for an rcd that
survived, which the Job Object is meant to prevent.

1. Persistent host `Mounted`. Note the PIDs: `Get-Process Bosun,rclone | Select Id,ProcessName`.
2. Task Manager > Details > select `Bosun.exe` > **End task**. Note the time.
   **Expected:** within a few seconds `Get-Process rclone` finds nothing; the letter is
   gone from the drive-type listing in the drive check; Explorer stays responsive. An `rclone.exe`
   still running after 15 s is a failure of ADR-020 Decision 1: note its PID and stop.
3. Start Bosun again.
   **Expected:** `Using rclone from ...`, `rclone rcd is healthy on loopback port 5572`
   (your port), then the host goes through its normal chain to `Mounted`.
   `Get-BosunLog 'transitioned.*Mounting'` shows exactly one `Ready -> Mounting` for
   the host since the restart: no duplicate mount attempts. No
   `startup: adopted existing mount` line appears, because nothing survived.
4. The drive check prints `ANSWERED`; the window row reads `P: is mounted`.

**PASS** when no `rclone.exe` outlived Bosun, there are no orphaned drive letters, and
the restart mounted the host exactly once. **FAIL** otherwise. (If an adoption line
*does* appear, record it: it means rcd survived, which is itself worth reporting.)

### T7 — Dead mount on a live host: the deep probe catches it  *(ADR-016; bs-510; bs-8cm)*

The TCP port stays reachable, so the shallow probe keeps passing, while the SSH
channel underneath the mount is dead. The recurring deep probe is the only thing that
can see this. Its worst case is `2D + 2P` (610 s with defaults): two consecutive deep
failures, one per `D`, each failing probe taking up to `P`.

**This is also the acceptance check for `bs-8cm`.** Since merge `a296ab9` the recurring
deep probe is `vfs/refresh` on the mount's own fs string, so it reads through the
mount's own SFTP connections. Before that it listed `bosun-<key>:`, a different fs string
with its own connections, and could pass on a fresh login while the mount's connection
was dead. Only **Method A0** in step 3 separates the two: it silences the connections the
mount holds now and leaves new logins working. Methods A, B and C still test detection,
but a probe that opens its own login would fail under A too, and B and C let rclone
reconnect, so none of them shows which connections the probe used. For `bs-8cm`, run A0
and record the result in its own row of the results table.

Two things about rclone that decide what A0 can show. Both come from rclone's
documentation and source, not from a run here. rclone's SFTP backend closes connections
that have been idle for `idle_timeout`, which defaults to 1 minute, and Bosun does not
change it. And when an operation fails on one connection, rclone retries it on another.
So the mount holds a connection only while it is in use, and a blocked connection may
simply be replaced. Step 5 says how to read each outcome.

1. **Shorten the clock for the test.** Quit Bosun, set
   `mounted_deep_probe_interval_seconds = 60` in `[global]`, start Bosun. Now
   `2D = 120 s`. (Run it once at the default 300 afterwards if you want the 10-minute
   figure itself; it is the same procedure with a longer wait.)
2. Test host `Mounted`; the drive check prints `ANSWERED`. Wait one full `D` so a deep probe has run.
3. **Kill the channel while port 22 stays reachable.** Which method works depends on
   what the test host is, which this document cannot know. In order of preference:

   **Method A0: block only the connections the mount holds now (needs an elevated
   PowerShell; the `bs-8cm` check).** Paste the helper block and `$H` into the elevated
   window too. Substitute the host's port for `22` if it is not 22. First make sure the
   mount is holding a connection, then block exactly those local ports:

   ```powershell
   Test-BosunDrive $Scratch          # use the mount, so rclone holds a connection
   $rc    = Get-Process rclone
   $ports = Get-NetTCPConnection -RemoteAddress $H -RemotePort 22 -State Established |
            Where-Object OwningProcess -eq $rc.Id | Select-Object -ExpandProperty LocalPort
   $ports
   New-NetFirewallRule -DisplayName 'Bosun protocol T7 (remove after the test)' -Direction Outbound -Action Block -Program $rc.Path -Protocol TCP -RemoteAddress $H -RemotePort 22 -LocalPort $ports
   ```

   **Expected:** `$ports` prints at least one port number, and the rule is created. If it
   prints nothing, rclone has already closed its idle connection: run the four lines again
   with no pause between them. A new connection from rclone uses a new local port, so the
   rule does not touch it, and Bosun's shallow probe comes from `Bosun.exe`, so the rule
   does not touch that either. Same caveat as Method A: whether Windows applies a new rule
   to a connection that is already open is not verified here.

   **Method A: block rclone only, on the desktop (needs an elevated PowerShell).**
   Bosun's shallow probe is a TCP connect from `Bosun.exe`; the mount's traffic comes
   from `rclone.exe`. A rule scoped to `rclone.exe` silences the channel and leaves
   the probe untouched:

   ```powershell
   $rc = (Get-Process rclone).Path
   New-NetFirewallRule -DisplayName 'Bosun protocol T7 (remove after the test)' -Direction Outbound -Action Block -Program $rc -Protocol TCP -RemoteAddress $H -RemotePort 22
   ```

   This models the nasty case: packets vanish and nothing resets the connection.
   Not verified here: whether Windows applies a new block rule to a flow that is
   already established. The evidence in step 5 tells you whether it did.

   **Method B: close the one connection, from Windows.** Sysinternals TCPView
   (`winget install Microsoft.Sysinternals.TCPView`), run as administrator: find
   the `rclone.exe` row to `<host>:22` and use *Close Connection*. This resets that one
   connection and leaves port 22 alone. Caveat: rclone's SFTP backend may reconnect
   by itself on the next operation, in which case the mount heals and there is nothing
   to detect (`VOID`, not `PASS`).

   **Method C: kill the session on the host.** Find rclone's local port:
   `Get-NetTCPConnection -RemoteAddress $H -RemotePort 22 -State Established | Where-Object { (Get-Process -Id $_.OwningProcess).ProcessName -eq 'rclone' } | Select LocalPort`.
   On the host, find the `sshd` process for that connection (`sudo ss -tnp 'sport = :22'`
   and match the client port) and kill that per-connection process, not the listening
   `sshd`: killing the listener drops port 22, which turns this into T3. Whether that
   is possible depends on the host: on a stock OpenSSH server the per-connection process
   is a child shown as `sshd: <user>@notty`; a NAS may run a different SSH server and
   it may not be possible at all. Restarting the SSH service usually does *not* end
   existing sessions, so it is not a way to do this. Same reconnect caveat as B.
4. Note the time `t0`. Do **not** open the drive in Explorer while you wait.
5. Confirm the signature. `Get-BosunLog "$Key|Mounted probe|Deep probe"`.
   **Expected:** after `t0` there are no `Mounted probe failed` lines (the shallow
   probe still passes; if there are, your method took port 22 down and this is a T3
   run, `VOID` for T7). Within `D` of `t0`:
   `Deep probe failed for mounted host <key> (<outcome>: <detail>): 1/2 consecutive deep-probe failures -- shallow TCP probes may still be succeeding ...`.
   No such line within `D` + a few seconds means the channel is not dead: `VOID`.

   **With Method A0, also run `Test-BosunDrive $Scratch 30` once a minute** until step 6
   or `t0 + 2D + 2P`, and note each result with its time. Read the outcome this way:
   - Deep probe failures appear and step 6 follows: the probe saw the mount's dead
     connection. This is the `bs-8cm` PASS.
   - Every drive check prints `ANSWERED` and no deep probe fails: rclone dropped the
     blocked connection and used a new one, so nothing was dead from the mount's side.
     `VOID` for detection. Write it down anyway: it is evidence about rclone's connection
     handling that ADR-016 rests on.
   - A drive check prints `NO ANSWER` while the deep probe keeps passing (no
     `Deep probe failed` line): the mount is stuck on the dead connection and the probe
     cannot see it. This is the `bs-8cm` FAIL, the exact case the change was for. Undo the
     cause straight away (step 8); the hung check's PowerShell window can then be closed.
6. Wait for the second deep tick.
   **Expected:** `... 2/2 consecutive deep-probe failures ...`, then
   `transitioned Mounted -> Draining (trigger: 2 consecutive deep-probe failures while mounted (threshold 2): SSH channel confirmed dead (ADR-016))`,
   `Unmount confirmed for <key> ...`, `Draining -> Disabled`. The tray shows the
   `<display name> was unmounted ...` notification. The letter is gone from the
   drive-type listing (see the Drive check shared step).
7. Time it. **Expected:** the `Mounted -> Draining` line is between `D` and `2D` after
   `t0` (it cannot be sooner without a network-change or resume event, whose trigger
   text would then say `immediately after`). The documented bound is `2D + 2P` (ADR-016's
   2026-11-02 amendment): each failing deep probe itself takes up to `P` seconds. A line
   between `2D` and `2D + 2P` is inside the bound; note that you needed the allowance.
8. Undo the cause (Methods A0 and A: `Remove-NetFirewallRule -DisplayName 'Bosun protocol T7*'`,
   then check `Get-NetFirewallRule -DisplayName 'Bosun protocol T7*'` finds nothing; B and
   C need nothing). **Expected:** the host re-probes, `Mounting -> Mounted` returns, the drive check
   prints `ANSWERED`.
9. Restore `mounted_deep_probe_interval_seconds` (remove the line or set 300) and restart Bosun.

**PASS** when the drive was taken down by the deep probe (trigger text of step 6), at
`t0 + D` to `t0 + 2D` (with the step 7 allowance), Explorer stayed responsive wherever
you tested it, and step 8 brought the drive back. **FAIL** when the drive was still
present at `t0 + 2D + 2P` with the signature of step 5 in place, and, with Method A0,
when a drive check printed `NO ANSWER` while the deep probe kept passing. **VOID** when
step 5's signature never appeared and the drive kept answering.

Optional, for the `bs-8cm` notes, with no pass or fail: count SSH logins from the desktop
on the host while the drive sits `Mounted` and unused for three deep-probe intervals. On a
systemd host with OpenSSH, `sudo journalctl -u ssh --since '-5min' | grep Accepted` (the
unit is `sshd` on some distributions; a NAS may log elsewhere or not at all). Bosun's own
deep probe should no longer open a login of its own, but rclone closes idle connections
after a minute, so with `D = 60` a fresh login per probe is still possible and is not a
failure. Record the count and `D`.

### T8 — Short sleep: suspend budget, and nothing mounts while suspended  *(bs-bv0; Invariant I8)*

A daytime check of the same suspend path T1 uses, with a one-minute sleep.

1. Persistent host `Mounted`. Open an Explorer window on the mounted drive (the
   unmount has to get past it). Note the time. Start > Power > Sleep. Wait at least
   60 s. Wake.
2. `Get-BosunLog 'suspend event|transitioned|Unmount confirmed|resume event'`.
   **Expected:** the five suspend lines listed in T1 step 5, in that order. Subtract
   the timestamp of `issuing SuspendAsync` from that of `drain confirmed within the 3s
   budget`: it must be **under `B` (3 s)**. Write the figure down.
   A `the 3s suspend budget (Invariant I8) elapsed before the drain confirmed`
   warning is a failure of this test, whatever happens afterwards.
3. Nothing mounts while suspended. List the transitions between the `issuing
   SuspendAsync` line and the `Trigger: system resume event` line.
   **Expected:** only the drain (`Mounted -> Draining`, `Draining -> Disabled`). **No
   `-> Mounting` transition** between those two timestamps. If something
   tried, the good evidence is `Not mounting <key> (<trigger>): the system is
   suspended or a suspend is pending (Invariant I8); staying ...`.
   Limit of this test: it can only show that nothing mounted. It cannot make a mount
   attempt land in the seconds between the suspend notice and the machine actually
   sleeping, which is the case `bs-bv0` closes; that is covered by unit tests only.
4. After the wake: persistent host remounts.
   **Expected:** the resume chain of T1 step 6; the drive check `ANSWERED` within 2 minutes.
5. Optional second run, same checks, with a larger local copy in progress into
   `$Scratch` when you press Sleep (copy a throwaway file you made; delete it
   afterwards). It is the case most likely to stretch the unmount past `B`.

**PASS** when the budget held, no mount happened inside the suspend window, and the
remount followed. **FAIL** otherwise.

### T9 — An on-demand drive you mounted comes back after wake  *(ADR-022; bs-hrg, bs-ane)*

Needs an on-demand host (as in T5; set `idle_unmount_seconds = 0` so the idle timer
cannot interfere). Parts A to D use your normal Bosun; part E uses the Debug build with an
injected fault, and is best done last.

**Part A: it comes back.**

1. Tray > the host > **Mount**; wait for `Mounted`. Sleep for at least 60 s. Wake.
2. **Expected:** with no click from you, within about a minute of wake the log shows
   `transitioned Disabled -> Probing (trigger: resume: previously enabled)`,
   `Probing -> Ready (trigger: initial probe succeeded (resume: previously enabled))`,
   `Ready -> Mounting (trigger: remount after resume: user-mounted before suspend (ADR-022))`,
   `Mounting -> Mounted (trigger: mount/mount succeeded)`; the row reads `P: is mounted`;
   the drive check `ANSWERED`. The idle timer counts from this new mount.

**Part B: a drive that was not mounted does not appear.** Host on-demand and `Ready`
(not mounted). Sleep, wake. **Expected:** no `-> Mounting` line for the host; the row
reads `P: is not mounted -- on-demand; mount it from the tray when you need it`.

**Part C: a drive you unmounted stays unmounted.** Mount it, then tray > **Unmount**.
Sleep, wake. **Expected:** it stays unmounted; no `-> Mounting` for the host.

**Part D: if the first probe after wake fails, it is forgotten.**

3. Mount the host. Power the **host** off (do not unplug the desktop's cable: a network
   change would drain the mount by another cause first and the record would never be
   set). Within a minute, sleep. Wake with the host still off.
   **Expected:** `Probing -> Unreachable (trigger: initial probe failed: ... (resume: previously enabled))`
   and `Not remounting <key> after resume: its first post-resume probe failed (...); the
   record is dropped and the host stays unmounted until the user mounts it (ADR-022)`.
4. Power the host on and wait 3 minutes.
   **Expected:** it does **not** mount by itself: an on-demand host that is
   `Unreachable` is not polled, and the record is gone. A click on **Mount** mounts it
   normally.

**Part E: rclone is not answering after the wake. The record waits, then either mounts or
expires at 10 minutes** *(bs-uzk; needs the Debug build, see *Shared steps > Debug build with an
injected fault*)*. The record is kept while something local is in the way (rcd not answering
`core/version` at the resume, or mounting unavailable). The supervisor's 30 s reconciliation
tick resolves it once `core/version` answers again, or drops it `RemountRecordWaitLimit`
(10 minutes) after the resume. With `BOSUN_FAULT=rcd-unavailable-at-resume`, `core/version` and
`mount/mount` fail for `BOSUN_FAULT_SECONDS` seconds (default 120) after each resume, then work
again. rcd itself is untouched, so nothing here risks a wedged drive; do not freeze `rclone.exe`.

Two runs, E1 and E2, each from a fresh Debug start. Write down `W`, the time you wake the machine.

**E1: rclone returns after 2 minutes, and the drive mounts.**

1. Do **F1 and F2**, then **F3** with `$Fault = 'rcd-unavailable-at-resume'` and
   `BOSUN_FAULT_SECONDS` unset (so 120 s). Use the same on-demand host as parts A to D.
2. Tray > the host > **Mount**; wait for `Mounted`. Sleep for at least 60 s. Wake; note `W`.
3. **Expected** within a few seconds of `W`:
   `Get-BosunLog 'FAULT INJECTION|Re-derivation after resume|Keeping the remount record'` shows, in
   order, `FAULT INJECTION ACTIVE ... the system resumed, so core/version and mount/mount fail on
   purpose until <time> UTC (120 s)` (that time is `W` + 120 s, in UTC); `Re-derivation after
   resume skipped: rclone rcd did not answer core/version`; and
   `Keeping the remount record for <key> (remount after resume: user-mounted before suspend (ADR-022)):
   rclone rcd did not answer core/version; the host will be re-probed once that clears ...`.
   The row reads `P: is not mounted`, and there is **no** `-> Mounting` line for the host yet. Do not
   click **Mount** during the 120 s: it fails by design. If instead you see `Not remounting <key>
   after resume: its first post-resume probe failed`, the network was not back at the wake and the
   record was dropped for that reason (part D), not the one under test: the run is `VOID`; repeat it.
4. **Expected** at `W` + 120 s, and up to 30 s later (the reconciliation tick):
   `FAULT INJECTION ENDED`, then `Ready -> Mounting (trigger: deferred remount after reconciliation
   tick: rclone rcd answers again (ADR-022))` and `Mounting -> Mounted (trigger: mount/mount succeeded)`.
   The row reads `P: is mounted`; the drive check `ANSWERED`. No click from you.
5. Do **F4**.

**E2: rclone is still away after 10 minutes, and the record expires.**

6. Do **F1 and F2**, then **F3** with `$Fault = 'rcd-unavailable-at-resume'` and
   `$env:BOSUN_FAULT_SECONDS = '900'` set before `Start-Process`. Any value above 630 works; 900
   keeps the fault on past the expiry.
7. Mount the host, wait for `Mounted`, sleep at least 60 s, wake; note `W`. **Expected:** the same
   three log entries as E1 step 3, with `until <time> UTC (900 s)`.
8. Wait until `W` + 11 minutes. **Expected:** between `W` + 10:00 and `W` + 10:30 the log has
   `Dropping the remount record for <key> (reconciliation tick): it waited 00:10:00 after the resume
   without the obstacle clearing, so the host is not remounted automatically; a click still mounts it
   (ADR-022 second amendment)`. There is no `-> Mounting` line for the host at any point, and the row
   still reads `P: is not mounted`.
9. Wait until `W` + 15 minutes, past the end of the fault. **Expected:** the host still does not
   mount by itself (the record is gone). Now tray > the host > **Mount**: it mounts normally
   (`Ready -> Mounting (trigger: user/persistent mount request)`, then `Mounted`). Do **F4**.

**PASS (A to D)** when each of those parts matches its Expected lines; **PASS (E)** when E1 and E2
each match. **FAIL** otherwise. A run in which the machine did not sleep (no
`System event: power resume` line) or the fault line is absent is `VOID`.

### T10 — Network-change debounce is capped at 5 s  *(bs-u4a item 2)*

Windows raises `NetworkAddressChanged` several times for one physical change, and
Bosun coalesces them: it waits for 750 ms of quiet, but never longer than **5 s**
after the first event of a burst. Without the cap a link flapping faster than 750 ms
would defer the re-check for as long as the flapping lasts.

The log does not record the raw events, only the public one, so the test is: make a
sustained burst by hand and read the timestamps of the public events.

1. Open an **elevated** PowerShell. This loop adds and removes a throwaway
   documentation-range address (`192.0.2.77`, reserved for examples) on your active
   adapter about 40 times. It changes no route and nothing else. Run it only when
   you are content for Windows to raise address-change events for about 12 s:

   ```powershell
   $if = (Get-NetAdapter | Where-Object Status -eq 'Up' | Select-Object -First 1).ifIndex
   $start = Get-Date; 'start ' + $start.ToString('HH:mm:ss.fff')
   1..40 | ForEach-Object {
       New-NetIPAddress -InterfaceIndex $if -IPAddress 192.0.2.77 -PrefixLength 32 | Out-Null
       Remove-NetIPAddress -InterfaceIndex $if -IPAddress 192.0.2.77 -Confirm:$false
       Start-Sleep -Milliseconds 100
   }
   'end   ' + (Get-Date).ToString('HH:mm:ss.fff')
   ```

   Not verified here: that each add or remove raises its own event, or how long each
   takes. If the loop does not produce events closer together than 750 ms, the result
   is `VOID`, not `PASS`.
2. `Get-BosunLog 'network address change'` and compare with `start` and `end`.
   **Expected:** the first `System event: network address changed (settled after
   debounce, or capped)` line is stamped **between about 4.5 and 6.5 s after `start`**,
   while the loop is still running, and further such lines follow at roughly 5 s
   intervals until the loop ends (each fired burst starts a fresh 5 s), with a last one
   about 0.75 s after the final event. Each is followed by
   `Trigger: network address change event -- issuing NetworkChangedAsync`. A persistent
   host that is `Mounted` stays `Mounted` throughout (the forced probes pass).
3. Read the pattern.
   **Expected:** more than one line while the loop runs is the cap working. A line within
   1.5 s of `start`, followed by lines about a second apart, means the events were not a
   continuous burst: `VOID`.

**PASS** when a line appears at roughly 5 s after `start` and not only after `end`.
**FAIL** when nothing is logged until after `end` (the cap is not applied).

### T11 — The first mount reaches `Mounted` on the first try  *(bs-dtk)*

After `mount/mount` returns, Bosun reads the drive's type and keeps the mount only if
it is `Network`. The open question is whether the letter exists by the time rclone
answers: if not, the read says `NoRootDirectory` and the mount is torn down.

1. Note the time. For a persistent host: restart Bosun. For an on-demand host: tray >
   **Mount**.
2. `Get-BosunLog "$Key"` since that time.
   **Expected:** `Ready -> Mounting`, then `Mounting -> Mounted (trigger: mount/mount
   succeeded)`, with **no** `Mounting -> Draining` between them. The window row reads `P: is mounted`.
3. Look for the failure strings:
   `Get-BosunLog 'NoRootDirectory|presented as a|could not verify that|reports DriveType|Could not read the drive type'`.
   **Expected:** no output newer than step 1.
4. `[IO.DriveInfo]::GetDrives() | ForEach-Object { '{0} {1}' -f $_.Name, $_.DriveType }`.
   **Expected:** `P:\ Network`. In Explorer, *This PC* lists the drive under *Network
   locations*, not under *Devices and drives*.
5. Repeat the unmount and mount (tray > **Unmount**, then **Mount**) twice more, with
   steps 2 and 3 each time.

**PASS** when all three mounts reached `Mounted` the first time with none of the
step 3 strings. **FAIL** otherwise. A `NoRootDirectory` line is the specific finding
that `mount/mount` returns before the letter exists; report it with the log lines,
because it would mean the guard needs a short wait.

### T12 — The mount supervisor fails to start: red tray  *(bs-4js; bs-uzk)*

Uses the Debug build with `BOSUN_FAULT=supervisor-start` (*Shared steps > Debug build with an
injected fault*). The injected fault makes the mount supervisor impossible to build, at the
point where the startup sequence and the window both resolve it. Nothing is probed or mounted,
and the Debug build still starts a real `rclone rcd`, which is why your normal Bosun must be
quit first and why this is never run from a worktree.

1. Do **F1 and F2**, then **F3** with `$Fault = 'supervisor-start'`.
   **Expected:** the build and the `FAULT INJECTION ACTIVE (BOSUN_FAULT=supervisor-start)` warning, as in F2 and F3.
2. Look at the tray within about 10 seconds of the start.
   **Expected:** the icon is **red**, not green or amber.
3. Tray > **Show window**.
   **Expected:** the banner reads `The mount supervisor failed to start: BOSUN_FAULT=supervisor-start: the
   mount supervisor was made to fail on purpose (injected, not a real fault)`, and the host list is empty.
4. `Get-BosunLog 'Failed to start the mount supervisor'` and the lines after it.
   **Expected:** `Failed to start the mount supervisor; no host will be probed or mounted this session`, at
   error level, followed by an `InvalidOperationException` carrying the same message as the banner.
5. Tray > **Copy diagnostics**, then extract the zip as in T14.
   **Expected:** it still works. `hosts.json` reads `unavailable: InvalidOperationException: BOSUN_FAULT=supervisor-start: ...`;
   `startup.json` and `summary.txt` carry the failure message, and `summary.txt` has `supervisor: FAILED TO START`.
6. Wait 2 minutes, then `Get-BosunLog 'transitioned'` for lines after the start, and
   `[IO.DriveInfo]::GetDrives() | ForEach-Object { '{0} {1}' -f $_.Name, $_.DriveType }`.
   **Expected:** no `transitioned` line for any host since the start, no mounted drive letter for a Bosun host,
   and the supervisor not retried (no second `Failed to start the mount supervisor`).
7. Click **Restart Bosun** in the banner.
   **Expected, by design, not observed:** a new Bosun starts and the old one exits, and the new one is
   **red again with the same banner**, because a restarted process inherits this PowerShell session's
   `BOSUN_FAULT`. That is the banner's button working; it does not mean the fix failed. To get a normal
   Bosun back, do **F4**. If the new one is green, record the difference as a finding.

**PASS** when steps 2 to 6 match. **FAIL** otherwise. A start with no `FAULT INJECTION` line is `VOID`.

### T13 — Bosun survives an exception on the UI thread  *(bs-twz; bs-uzk)*

Uses the Debug build with `BOSUN_FAULT=ui-exception`. About 5 seconds after the tray icon and
window objects exist, one `InvalidOperationException` is thrown from a timer tick on the UI
thread, which is the same route a throw from a button handler takes. It fires once per process.
For step 4, have one persistent host configured (as in T1) and `Mounted` before you start the clock:
mount it, then do the steps.

1. Do **F1 and F2**, then **F3** with `$Fault = 'ui-exception'`. Note the time `S` of the start.
   **Expected:** the build and the `FAULT INJECTION ACTIVE (BOSUN_FAULT=ui-exception)` warning, as in F2 and F3; no
   exception yet.
2. Watch the tray icon from `S` for 20 seconds.
   **Expected:** the process keeps running (`Get-Process Bosun` still shows it) and, about 5 seconds after the UI is up,
   the icon turns **red**. It does not turn back.
3. Tray > **Show window**.
   **Expected:** the banner reads `A UI error occurred; see the log`, names `InvalidOperationException` and the message
   `BOSUN_FAULT=ui-exception: injected unhandled exception on the UI dispatcher (not a real fault)`, and says mount
   supervision is still running.
4. `Get-BosunLog 'Unhandled dispatcher exception'`.
   **Expected:** one Critical entry: `Unhandled dispatcher exception (handled; 1 in the last 60 s, 1 since start).
   Supervision continues; the tray icon is marked faulted.` Preceded, a few seconds earlier, by the warning
   `FAULT INJECTION ACTIVE (BOSUN_FAULT=ui-exception): an unhandled exception will be thrown on the UI dispatcher in 5 s`.
5. Supervision really continues. With the persistent host `Mounted` and the icon red, do T3's step 1 (power the host off).
   **Expected:** within the T3 bound the drive goes away and the log shows the usual `transitioned` lines; the
   process is still the same one (same `Id` in `Get-Process Bosun`).
6. Wait 5 minutes with the window open.
   **Expected:** the icon stays red until Bosun is restarted, there is no second `Unhandled dispatcher exception`
   entry, and the banner offers **Restart Bosun** first.
7. The runaway guard (more than 5 exceptions within 60 s ends the process, with `no longer handling
   them, so Bosun will exit`) **cannot be reached with this hook**, which fires once. It is covered
   by `DispatcherExceptionPolicy`'s unit tests only; record it as such. Clicking **Restart Bosun** starts a
   new process that inherits the variable, so it throws once more about 5 seconds after its UI is up and goes
   red again; that is one exception per process, not a runaway.

Do **F4** at the end.

**PASS** when steps 2 to 6 match. **FAIL** otherwise. A start with no `FAULT INJECTION` line is `VOID`.

### T14 — Copy diagnostics works

1. Tray > **Copy diagnostics**, then again from the window's button.
   **Expected:** a dialog or Explorer window opens on a new
   `bosun-diagnostics-<yyyyMMdd-HHmmss>.zip` in `%LOCALAPPDATA%\Bosun\diagnostics\`
   each time (the second has a different name). No inline message box flashes and
   disappears.
2. Extract the zip into a scratch folder: `Expand-Archive <zip> -DestinationPath $env:TEMP\bosun-diag`.
   **Expected:** `summary.txt`, `health.json`, `startup.json`, `hosts.json`,
   `processes.json`, `drives.json`, `rclone-mounts.json`, `events.json`, `version.txt`, the
   config with secrets masked, and `logs\` with the last three days of logs.
3. Open `summary.txt`.
   **Expected:** a `DRIVES` line and a `RCLONE MOUNTS (n)` list that agree with each other
   (a mount marked `-- NOT among the logical drives` is a disagreement worth
   reporting); a `supervisor: running` line under `STARTUP`; either `COLLECTION
   PROBLEMS: none` or a list you can account for.
   Near the end, a **PRIVACY** section lists what is still in the zip about you and what was
   removed; it names the files each detail is in and says Bosun keeps the 5 newest bundles.
4. Secrets: `Select-String -Path (Get-ChildItem $env:TEMP\bosun-diag -Recurse -File).FullName -Pattern 'RCLONE_RC_PASS|rc-pass|BEGIN OPENSSH PRIVATE KEY'`.
   **Expected:** no private key block; any `RCLONE_RC_*` or `rc-pass` occurrence is
   followed by `***`, never a value.
5. `hosts.json` > `recentTransitions` is newest first and includes the transitions
   from your recent tests, with `from`, `to`, `trigger` and `drainCause`.
6. Delete `$env:TEMP\bosun-diag` (it holds your logs).
7. Old bundles: press **Copy diagnostics** until `%LOCALAPPDATA%\Bosun\diagnostics\` has held more
   than 5 bundles (open the folder and count the `bosun-diagnostics-*.zip` files after each).
   **Expected:** after the sixth, the oldest is gone and 5 remain, the newest being the one just
   written; any other file you put in that folder is still there.

The failure path (a write failure shown through the window-owned prompt, `bs-6bc`) is
not provoked here. **PASS** when steps 1 to 5 and 7 match. **FAIL** otherwise.

### T15 — A wake with nobody at the machine is still a resume  *(ADR-026; bs-4gv; Invariant I8)*

Until `bs-4gv`, a wake that sent no keyboard or mouse input (Wake-on-LAN, a wake timer) left Bosun
in its suspended state: nothing remounted until someone touched the machine, because
`SystemEvents` raises `Resume` only for the notification Windows sends once a user is present.
Bosun now also listens for `PBT_APMRESUMEAUTOMATIC`. This test needs a persistent host `Mounted`
and a wake that does not involve you.

1. Check wake timers can fire: in Power Options > Change plan settings > Change advanced power
   settings > Sleep > *Allow wake timers*, the setting for the plan in use is **Enable**. (*Important
   wake timers only* does not cover a user's task.) Persistent host `Mounted`; run the drive check
   (expect `ANSWERED`).
2. Create a one-off task that wakes the machine in about five minutes, and put the machine to sleep:
   ```powershell
   $a = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument '-NoProfile -Command Start-Sleep -Seconds 300'
   $t = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(5)
   $s = New-ScheduledTaskSettingsSet -WakeToRun
   Register-ScheduledTask -TaskName BosunT15Wake -Action $a -Trigger $t -Settings $s
   (Get-Date -Format 'HH:mm:ss.fff')
   ```
   Then Start > Power > Sleep. (A Wake-on-LAN magic packet sent from another machine is an equally good
   way to wake it, and needs no task.) **Do not touch the keyboard or mouse** from here until step 5.
3. Wait for the wake. The screen may stay off. Leave the machine alone for at least two minutes after
   the fan or lights show it woke.
4. Read the log without touching the machine (from another machine, if you can reach the log file;
   otherwise do this step after step 5 and note that you touched it first, which makes the
   no-input claim unprovable and the run `VOID`):
   `Get-BosunLog 'System event: (automatic )?power|system (suspend|resume) event|transitioned'`.
   **Expected:**
   - a `System event: power suspend` line before the sleep (as in T8);
   - after the wake, `System event: automatic power resume (PBT_APMRESUMEAUTOMATIC)` with **no**
     `System event: power resume` line before it;
   - `Trigger: system resume event -- issuing ResumeAsync` within about 5 s of the wake (the
     Kernel-Power 107 time from `Get-WinEvent`, as in T1 step 4);
   - then the T1 step 6 chain (`Disabled -> Probing -> Ready -> Mounting -> Mounted`) for the test host,
     the drive check `ANSWERED` within 2 minutes of the wake.
5. Now touch the keyboard or mouse and sign in if the lock screen is showing. Wait ten seconds, then
   repeat the log command.
   **Expected:** `System event: power resume ignored (already handled from the automatic-resume
   notification)` appears, and there is **no second** `Trigger: system resume event -- issuing
   ResumeAsync` for this wake and no second `Disabled -> Probing` chain.
6. Clean up: `Unregister-ScheduledTask -TaskName BosunT15Wake -Confirm:$false`.

Limits of this test: Windows may put an unattended machine back to sleep before step 4's checks finish.
If the log shows a `System event: power suspend` after the automatic resume line, the remount part of the
run is `VOID` (the resume line itself still counts); repeat with the wake task's sleep lengthened. This
test also cannot show that the callback is registered when Bosun starts, other than through its effect:
a start where registration failed logs `Could not register for automatic-resume notifications` and this
test would then show no automatic resume line, which is a `FAIL` with a different cause.

**PASS** when step 4 shows the automatic resume line, the resume trigger and the remount without any
input from you, and step 5 shows the duplicate ignored with no second resume. **FAIL** if the host
stays `Disabled` until you touch the machine, or if step 5 shows a second `ResumeAsync`.

### T16 — Host keys are checked, and your hosts still mount  *(ADR-025; bs-k9x)*

Since merge `f88dcf2`, every remote Bosun provisions carries
`known_hosts_file = %USERPROFILE%\.ssh\known_hosts`, so rclone refuses a host whose key
is not in that file or does not match it. This test settles three things the unit tests
cannot:

- that your hosts' entries are in a form rclone can match (hashed lines, or a host
  stored only under a different key type);
- that rclone's real error text is what Bosun looks for (the wording was read from
  rclone's and Go's source, not observed);
- that the window shows the right sentence and no drive letter appears.

**It never edits your `known_hosts`.** Part B uses files in a temporary folder and
Part C uses a throwaway host entry. Only optional step C4 adds a line, through `ssh.exe`.
Nothing here needs sleep, and it takes about 20 minutes.

Before you start:

- Run a Bosun built from `main` at or after `f88dcf2`. If you are unsure, rebuild it
  from current `main`.
- Paste the helper block (*Before you start*, step 5). For this test `$H` must be the
  test host's `hostname` exactly as written in `hosts.toml`, because that is the name
  rclone looks up. Then paste:

  ```powershell
  $KH   = "$env:USERPROFILE\.ssh\known_hosts"
  $Port = 22                                   # the test host's port from hosts.toml
  $Pat  = if ($Port -eq 22) { $H } else { "[$H]:$Port" }
  $T16  = Join-Path $env:TEMP "bosun-t16-$(Get-Random)"
  New-Item -ItemType Directory $T16 | Out-Null
  # The three patterns Bosun recognises (src/Bosun/Rclone/HostKeyFailure.cs), joined.
  $BosunRegex = 'ssh: handshake failed: knownhosts: key is unknown\b|ssh: handshake failed: knownhosts: key mismatch\b|couldn''t parse known_hosts_file: open [^\r\n]*: (?:The system cannot find the (?:file|path) specified\.|no such file or directory)'
  function Test-T16 { param([string]$File)
      $out = rclone lsd "bosun-${Key}:" --sftp-known-hosts-file $File --retries 1 --low-level-retries 1 2>&1 | Out-String
      $out
      'Bosun recognises it: {0}' -f [regex]::IsMatch($out, $BosunRegex)
  }
  ```

  If `hosts.toml` sets `rclone_config_path` to something other than the default, add
  `--config '<that path>'` to the `rclone lsd` line.

**Part A: your existing hosts still mount.** A1 and A3 only read.

1. **A1.** For each host in `hosts.toml`, run `ssh-keygen -F <name> -f $KH`. Use the
   host's `hostname`, written as `[<hostname>]:<port>` when the port is not 22.
   **Expected:** a `# Host ... found: line N` line and at least one key line for every
   host. Hashed lines print hashed, which is fine. Write down the key types shown
   (`ssh-ed25519`, `ecdsa-sha2-nistp256`, `ssh-rsa`). A host with nothing found will not
   mount. Fix that first by connecting once through its Terminal profile.
2. **A2.** Quit Bosun from the tray and start it again, so every remote is provisioned
   afresh. **Expected:** each persistent host reaches `Mounted`
   (`Get-BosunLog 'transitioned'`) and its row reads `<drive> is mounted`. Mount each
   on-demand host from the tray: each reaches `Mounted` too. Run the drive check on the
   test host: `ANSWERED`.

   If a host whose key you know has not changed shows
   `Host key does not match known_hosts...`, that is the key-type case and it is a
   finding. Do not delete the line. Record the A1 key types for that host and what the
   server offers, from `ssh-keyscan -p <port> <hostname>`. That command only reads the
   server's public keys.
3. **A3.** Confirm the setting reached rclone:
   `Select-String -Path "$env:APPDATA\rclone\rclone.conf" -Pattern 'known_hosts_file'`
   (or your `rclone_config_path`). **Expected:** one line per Bosun remote, each ending
   `\.ssh\known_hosts`. This file also holds your key-file paths, so do not paste its
   contents anywhere.

**Part B: rclone refuses, in words Bosun recognises.** This part calls rclone directly
and points it at temporary files. It only lists the host's top folder.

4. **B0, the control.** `Test-T16 $KH`. **Expected:** the host's top-level folders, as in
   *rclone remotes*, then `Bosun recognises it: False`. This shows the command works
   with your real file.
5. **B1, unknown key.** Run these two lines:

   ```powershell
   New-Item "$T16\empty" -ItemType File | Out-Null
   Test-T16 "$T16\empty"
   ```

   **Expected:** rclone fails with text containing `knownhosts: key is unknown`, then
   `Bosun recognises it: True`.

   If rclone lists the folders instead, the flag did not override the remote's own
   setting, and Part B is `VOID`. Record `rclone version`. If rclone fails with
   different wording and the line says `False`, that is a `FAIL`. Copy rclone's error
   line into the notes. It means Bosun would show the generic
   `mount failed ...; last error:` text instead of the instruction.
6. **B2, changed key.** Make a throwaway key, and write a file that lists it as this
   host's key:

   ```powershell
   ssh-keygen -t ed25519 -q -N 'bosun-t16-throwaway' -C t16 -f "$T16\fake"
   "$Pat " + ((Get-Content "$T16\fake.pub").Split(' ')[0..1] -join ' ') | Set-Content "$T16\wrong" -Encoding ascii
   Test-T16 "$T16\wrong"
   ```

   **Expected:** text containing `knownhosts: key mismatch`, then
   `Bosun recognises it: True`.
7. **B3, no file.** Run `Test-T16 "$T16\does-not-exist"`, then
   `Test-T16 "$T16\no-such-folder\known_hosts"`.
   **Expected:** both print `couldn't parse known_hosts_file: open ...`. The first ends
   `The system cannot find the file specified.` and the second
   `...find the path specified.` Both print `Bosun recognises it: True`. The Windows
   wording is the part that was inferred rather than read from source, so copy both
   lines into the notes whatever the result.
8. Clean up: `Remove-Item -Recurse $T16`. The folder holds only the throwaway key and the
   test files.

**Part C: the window says what to do, and nothing mounts.**

9. **C1.** Find a second name for the test host that is not in `known_hosts`, usually
   its IP address when `hostname` is a name. `ssh-keygen -F <second name> -f $KH` must
   print nothing. If you cannot find one, Part C is `NOT RUN`; note why.
10. **C2.** Quit Bosun. In `%LOCALAPPDATA%\Bosun\hosts.toml`, copy the test host's whole
    table (with its `.mount`, `.session` and `.probe` sub-tables) under a new key,
    `t16-hostkey`. In the copy, set:
    - `hostname` to the second name;
    - `display_name = "T16 host key"`;
    - `mode = "on-demand"`;
    - a `drive` no other host uses.

    Start Bosun. A `T16 host key` profile appears in Terminal. **Do not open it yet.**
11. **C3.** From the tray, mount `T16 host key`.
    **Expected:**
    - Within a few seconds its row reads `<drive> is not mounted -- Host key not verified: connect once through this host's Terminal profile, then Bosun will mount it.`
    - `Get-BosunLog 't16-hostkey'` shows `Deep probe failed for t16-hostkey while entering Mounting (... knownhosts: key is unknown ...); draining rather than mounting`, with no `-> Mounted` transition for it.
    - The drive-type listing (*Drive check*) does not show its letter.
12. **C4, optional.** This adds one line to `known_hosts`, through `ssh.exe`, the way the
    sentence tells you to. Open the `T16 host key` profile in Terminal, accept the key,
    and exit. Mount `T16 host key` from the tray again. **Expected:** it reaches
    `Mounted`, and the drive check on its letter prints `ANSWERED`. To remove the line
    later, run `ssh-keygen -R <second name>`. That edits `known_hosts`, so it is your
    call.
13. **C5.** Unmount `T16 host key` if it is mounted. Quit Bosun, delete the
    `[hosts.t16-hostkey]` tables, and start Bosun. **Expected:** the row and the Terminal
    profile are gone.

**PASS** when:
- Part A: every host mounts as before.
- Part B: B1, B2 and both B3 commands print `True`.
- Part C: C3 shows the sentence, and no drive letter appears.

**FAIL** in any of these cases:
- A host whose key has not changed fails to mount.
- A B step refuses the key but prints `False`.
- C3 shows the generic `mount failed` text.
- A drive letter for `t16-hostkey` appears before C4.

**VOID** when B1 lists folders.

### T17 — Import from other tools  *(ADR-019 amendment; bs-coy8.3)*

The unit tests use fakes for the files, the registry, ssh, the key converter and the dialogs, so none of
them has opened the real Import window, read a real registry key, run the real `ssh`, or written a key
with the real file-permission call. This test does. It never mounts anything and takes about 40 minutes.

**What it touches, and how it cleans up.** It adds throwaway entries named `t17...` to your ssh config
(Part A1) and to two registry keys (A3, A4), writes files under `$env:TEMP\bosun-t17`, and writes converted
keys under that folder (and, in B8, under `%LOCALAPPDATA%\Bosun\keys`). Part B saves one host and deletes it again. Step Z removes everything else. It does not change your `known_hosts`, your real
FileZilla, PuTTY, WinSCP or rclone data, or any existing host.

Before you start: run the Bosun you use day to day. Paste:

```powershell
$T17 = Join-Path $env:TEMP 'bosun-t17'
New-Item -ItemType Directory $T17 -Force | Out-Null
$Fixtures = '<path of your checkout>\tests\Bosun.Tests\Import\PpkFixtures'   # published test keys, safe to copy
Copy-Item "$Fixtures\sshnet-Key.PuTTY3.Ed25519.ppk" "$T17\plain.ppk"
Copy-Item "$Fixtures\sshnet-Key.PuTTY3.Ed25519.Encrypted.Argon2id.12345.ppk" "$T17\locked.ppk"
$HostsToml = "$env:LOCALAPPDATA\Bosun\hosts.toml"
$HostsBefore = (Get-FileHash $HostsToml).Hash
```

**Part A: each source.** In each step: open the window's **Import...** button, choose the source, and
check the list; select the row, press **Import**, then check the short-name prompt and the form.

1. **A1, OpenSSH config.** Add this at the **top** of `%USERPROFILE%\.ssh\config` (a
   `Match exec` that records that ssh ran it), and these lines at the end:

   ```
   Match exec "cmd /c echo ran>>%TEMP%\bosun-t17\ssh-ran.txt"

   Host t17-ssh
       HostName 192.0.2.10
       User t17user
       Port 2222
   ```

   Open Import > **OpenSSH config**.
   **Expected:** the list shows `t17-ssh` with no host, user or port (its Note says details are read when you
   press Import), and one sentence says only the picked entry is looked up with ssh. `Test-Path "$T17\ssh-ran.txt"`
   is **False**: choosing the source ran no ssh.
2. Select `t17-ssh`, press **Import**.
   **Expected:** `Test-Path "$T17\ssh-ran.txt"` is now **True** (ssh ran, for that name). The short-name prompt
   suggests `t17-ssh`. After **Continue** the form shows host `192.0.2.10`, port `2222`, user `t17user`, an empty
   key file field with the import notice saying no key file was found, and the **On demand** tier: not
   mounting. Close the form with **Cancel** (and **Yes** if it asks to discard).
   **Expected:** `(Get-FileHash $HostsToml).Hash -eq $HostsBefore` is True.
3. **A2, a user that is only a guess.** Remove the `User t17user` line from the `t17-ssh` block, and import
   it again.
   **Expected:** the form's user is your Windows account name, and the import notice says it is the Windows account
   name that ssh uses when the config sets none, and may be a guess. Cancel the form.
4. **A3, PuTTY.** Create a throwaway session, then import from **PuTTY**:

   ```powershell
   $k = 'HKCU:\Software\SimonTatham\PuTTY\Sessions\t17%20putty'
   New-Item $k -Force | Out-Null
   Set-ItemProperty $k HostName '192.0.2.20'; Set-ItemProperty $k Protocol 'ssh'
   Set-ItemProperty $k UserName 't17user'; Set-ItemProperty $k PortNumber 2200 -Type DWord
   Set-ItemProperty $k PublicKeyFile "$T17\plain.ppk"
   ```

   **Expected:** a row `t17 putty` with host `192.0.2.20`, user `t17user`, port `2200`. (Your other PuTTY
   sessions are listed too; a session that is not ssh is greyed out with the reason and cannot be selected.)
   Do not import it yet: Part B uses it.
5. **A4, WinSCP.** Create a throwaway site, then import from **WinSCP**:

   ```powershell
   $k = 'HKCU:\Software\Martin Prikryl\WinSCP 2\Sessions\t17%20winscp'
   New-Item $k -Force | Out-Null
   Set-ItemProperty $k HostName '192.0.2.30'; Set-ItemProperty $k UserName 't17user'
   Set-ItemProperty $k RemoteDirectory '/srv/t17'
   ```

   **Expected:** a row `t17 winscp`. Select it, **Import**, **Continue**: the form's remote path is `/srv/t17`, the
   tier is still **On demand**. Cancel the form. (Where WinSCP keeps its sites in `WinSCP.ini` and has no registry key,
   the list comes from `%APPDATA%\WinSCP.ini`; use **Choose file...** with a temporary `.ini` to see that path.)
6. **A5, FileZilla and rclone, by file.** Write two files:

   ```powershell
   @'
   <FileZilla3><Servers><Server><Host>192.0.2.40</Host><Port>2022</Port><Protocol>1</Protocol><Logontype>5</Logontype><User>t17user</User><Keyfile>C:\Windows\System32\drivers\etc\hosts</Keyfile><Name>t17 filezilla</Name></Server></Servers></FileZilla3>
   '@ | Set-Content "$T17\sitemanager.xml"
   "[t17rclone]`ntype = sftp`nhost = 192.0.2.50`nuser = t17user`nkey_file = C:\Windows\System32\drivers\etc\hosts`n" | Set-Content "$T17\rclone.conf"
   ```

   Import > **FileZilla** > **Choose file...** > `sitemanager.xml`, then **rclone** > **Choose file...** >
   `rclone.conf`. (The key path is an existing file that is not a key; this only checks that the path is carried over.)
   **Expected:** each shows one row (`t17 filezilla` with port `2022`; `t17rclone`). Importing either shows the
   key file field filled with `C:\Windows\System32\drivers\etc\hosts`, and neither mentions a password. Cancel the form.
   With no file chosen, **FileZilla** and **rclone** read `%APPDATA%\FileZilla\sitemanager.xml` and your configured
   rclone file; **Expected:** your own sites or remotes are listed, or the message names that exact path.
7. **A6, Bitvise.** Choose **Bitvise**.
   **Expected:** a file dialog opens at once; cancelling it leaves the message asking you to choose a profile.
   Choose a real `.bscp` or `.tlp` profile: **Expected:** one row named after the file, host and user filled in, port
   22, and the form's notice says Bosun does not read the port or the key from a Bitvise profile. (**NOT RUN** if you
   have no Bitvise profile.)

**Part B: a PuTTY key.** Use the `t17 putty` session (key `$T17\plain.ppk`).

1. **B1.** Import > **PuTTY** > `t17 putty` > **Import**.
   **Expected:** a question names `plain.ppk`, says ssh and rclone cannot read the format, that a new copy in
   OpenSSH format without a passphrase will be written, that only this Windows account can read it, that the `.ppk` is not
   changed, and suggests a place (`$T17\plain`). Nothing was written yet: `Get-ChildItem $T17` shows no new file.
   Note `(Get-FileHash "$T17\plain.ppk").Hash`.
2. **B2.** Answer **No**.
   **Expected:** the short-name prompt opens; after **Continue** the key file field is empty and the notice says
   the key was not converted. Cancel the form. No file was written.
3. **B3.** Import it again, answer **Yes**, then **Cancel** the save dialog.
   **Expected:** the dialog opened at `$T17\plain`. The form's key file field is empty and the notice says no place
   was chosen. No file was written.
4. **B4.** Import again, **Yes**, and in the save dialog type `P:\key` (or the drive letter of any host that is, or is
   configured to be, mounted; add a throwaway on-demand host with a drive letter if you have none).
   **Expected:** a message says that drive is one your hosts mount and a key cannot be kept on it; the save dialog opens
   again. **Cancel** it. Nothing was written to that drive.
5. **B5.** Import again, **Yes**, and type `\\localhost\c$\Temp\t17key`.
   **Expected:** a message says a network or device path is not allowed; the dialog opens again. If you have a mapped
   network drive, `X:\key` is refused the same way. **Cancel** the dialog.
6. **B6.** Import again, **Yes**, accept `$T17\plain`, then **Continue** the name and look at the form.
   **Expected:** the key file field holds `$T17\plain` and the notice says the key was converted and where. Then:

   ```powershell
   (Get-FileHash "$T17\plain.ppk").Hash      # unchanged from B1
   icacls "$T17\plain"                       # one entry: your account, (F); no "(I)" inherited entry
   ssh-keygen -l -f "$T17\plain"             # prints a fingerprint
   ```

   **Expected:** the `.ppk` hash is unchanged; the new file lists only your account (and not Everyone, Users or
   Authenticated Users); ssh-keygen reads the key (no "bad permissions" and no passphrase prompt).
7. **B7.** Press **Cancel** in the form (and **Yes** if it asks to discard).
   **Expected:** a message says no host was added and gives the path `$T17\plain`. The file is still there.
8. **B8.** Copy the `.ppk` into `%USERPROFILE%\.ssh` (`Copy-Item "$T17\plain.ppk" "$env:USERPROFILE\.ssh\t17plain.ppk"`), point the
   `t17 putty` session at it (`Set-ItemProperty $k PublicKeyFile "$env:USERPROFILE\.ssh\t17plain.ppk"`), import, answer **Yes**.
   **Expected:** the suggested place in the save dialog is under `%LOCALAPPDATA%\Bosun\keys`, not `.ssh`; that folder is
   only created if you accept. Cancel the dialog, then check `Test-Path "$env:LOCALAPPDATA\Bosun\keys"` is False (or was
   already True before this step). Delete `$env:USERPROFILE\.ssh\t17plain.ppk`.
9. **B9, a protected key.** Point the session at `$T17\locked.ppk` and import.
   **Expected:** no question is asked. The form's key file field is empty and the notice says the key is protected by a
   passphrase, that Bosun cannot convert a protected key yet, and that a protected key cannot mount a drive today.
10. **B10, a destination that is taken.** Import `plain.ppk` again, **Yes**, and type `$T17\plain` (the file from B6).
    **Expected:** a message says a file with that name exists and nothing is replaced; the dialog opens again.
11. **B11, saving, and a duplicate is marked.** Point the session back at `$T17\plain.ppk`. Import it, **Yes**, type
    `$T17\plain2`, **Continue** with the short name `t17putty`, and press **Save** in the form. **Expected:** "Host saved"; the
    host `t17putty` is in the window's list; it is not mounted. Now open Import > **PuTTY**. **Expected:** the `t17 putty` row says
    `Already added as 't17putty'` and can still be selected. Close the window.
12. **B12.** Right-click `t17putty` > **Delete Host...** > **Yes**. **Expected:** it is gone, and `hosts.toml` is back to its
    earlier content apart from the formatting a save rewrites.

**Part C: cancelling.** Hash `hosts.toml` before and after each step; it must not change.

1. **C1.** Open Import, choose a source, **Cancel** the window. **Expected:** nothing else opens.
2. **C2.** Pick a row, **Import**, then **Cancel** at the short-name prompt. **Expected:** nothing opens; the hash is unchanged.
3. **C3.** Pick a row, **Import**, **Continue**, change a field in the form, close it. **Expected:** it asks whether to discard;
   after **Yes** the hash is unchanged and no host was added.
4. **C4.** Choose a source and watch the window while it reads. **Expected:** it says **Reading...** with a moving bar,
   and the source box, **Choose file...** and **Import** are disabled until the read ends, so a second read cannot start.
   Closing the window during a read closes it with no error and nothing else opens. (**NOT RUN** is acceptable when no
   read is slow enough to see.)

**Part D: a source that is not there.**

1. **D1.** For each source you do not have (no FileZilla, no PuTTY sessions, no WinSCP, no rclone configuration, no `~/.ssh/config`),
   choose it. **Expected:** one plain message saying it was not found, ending in `Looked in:` and the exact place (a file path, or the
   registry key and, for WinSCP, `WinSCP.ini` too). Nothing is listed and **Import** stays disabled.
2. **D2.** Choose **FileZilla** > **Choose file...** > `$T17\rclone.conf`. **Expected:** a message that it is not a FileZilla site list; no crash.

**Part E: `hosts.toml` did not load.** Quit Bosun, put a line `this is not toml` at the end of `$HostsToml` (keep a copy first), start
Bosun, and press **Import...**. **Expected:** the same message as **Add Host...** ("Hosts cannot be added or changed ... could not be loaded"),
and no Import window. Restore the file and start Bosun again.

**Step Z, clean up.**

```powershell
Remove-Item 'HKCU:\Software\SimonTatham\PuTTY\Sessions\t17%20putty' -ErrorAction SilentlyContinue
Remove-Item 'HKCU:\Software\Martin Prikryl\WinSCP 2\Sessions\t17%20winscp' -ErrorAction SilentlyContinue
Remove-Item "$env:USERPROFILE\.ssh\t17plain.ppk" -ErrorAction SilentlyContinue
Remove-Item $T17 -Recurse -Force
```

Then remove the `Match exec` line and the `Host t17-ssh` block from `%USERPROFILE%\.ssh\config`, and
`%LOCALAPPDATA%\Bosun\keys\t17*` if B8 created anything there.

**PASS** when every Expected line holds. **FAIL** in any of these cases:
- `ssh-ran.txt` exists before a name was picked (A1), or `hosts.toml` changed without a Save (any hash check).
- A key was written on a mounted drive, a network path or over an existing file (B4, B5, B10).
- The converted key is readable by anyone besides your account (B6), or the `.ppk` changed.
- The `.ppk` was converted without the question (B1), or a protected key was offered a conversion (B9).
- An Expected message is missing, or names the wrong place.

**VOID** when the Import window cannot be opened because `hosts.toml` did not load (use Part E only).

### TA — Screen reader and high-contrast theme  *(bs-4shq)*

The unit tests check that every control and every table row has an accessible name, and that the colour
pairs measure at least 4.5:1 in the normal theme. They cannot start Narrator, switch Windows to a
high-contrast theme, or hear what is spoken. This test does. It changes nothing in Bosun, mounts nothing and
takes about 20 minutes. It uses Windows' own screen reader, Narrator, and one high-contrast theme.

Before you start: run the Bosun you use day to day, with at least one host configured, and open its window
from the tray. Have the **Import...** window ready (you need not import anything). Write down which theme
Windows is using now, so you can put it back.

**Part A: Narrator.**

1. Press **Win+Ctrl+Enter** to start Narrator, then click the Bosun window. **Expected:** Narrator says the
   window's title ("Bosun").
2. Press **Tab** until the focus has passed the three buttons at the top right. **Expected:** Narrator
   says "Import..." , "Add Host..." and "Copy diagnostics", each as a button.
3. Press **Tab** to the host table, then **Down arrow** once for each host. **Expected:** the table is
   announced as "Hosts". Each row is read as the host's name, the State word and the sentence from the
   Details column, for example "Mercury, Mounted. P: is mounted ...". It is never read as a type name such
   as "HostRowPresentation".
4. Press **Add Host...**. **Expected:** Narrator reads "Short name for this host" as the name of the text
   box. Type the short name of a host that already exists. **Expected:** Narrator says the sentence that
   the name is already used, without you moving the focus to it. Press **Cancel**.
5. Press **Add Host...** again, type a new short name, press **Continue**, and **Tab** through every field
   of the form. **Expected:** each text box and list is read with the sentence printed above it
   ("Hostname or IP address", "Port", "When to mount", "Drive letter (D: to Z:)", and so on); none is read as
   only "edit" or "combo box". The button beside the key field is read as "Browse for the private key
   file". The colour squares are read by name ("Forest", "Teal", "Indigo" ...), not as an unnamed button.
6. Clear **Hostname**, type `abc` in **Port**, and press **Save**. **Expected:** Narrator speaks the
   messages that appear under the two fields and the "Save failed" line. Press **Tab** to **Hostname**.
   **Expected:** Narrator reads its name, then the error message as its description. Press **Cancel**, and
   answer **Yes** if asked whether to discard.
7. Press **Import...**. **Expected:** the source list is read as "Import from:". Choose a source that has
   entries. **Expected:** Narrator speaks the status line ("Found ..." or why nothing was found). The list is
   read as "Connections found"; a row is read as its name, host, user and port, for example "nas,
   nas.example.test, user alice, port 22"; a row that cannot be imported ends with "cannot be imported" and
   the reason. Press **Cancel**.
8. Press **Win+Ctrl+Enter** again to stop Narrator.

**Part B: a high-contrast theme.**

9. With the Bosun window open and showing at least one host, open **Settings > Accessibility > Contrast
   themes** and choose **Night sky** (or another dark theme), then **Apply**. Do not restart Bosun.
   **Expected:** the Bosun window recolours by itself within a few seconds. Every piece of text is readable
   against its background. The window has no cream, pink or pale-yellow patches left: a row that needs a
   look is told apart by its mark and the words in the State column ("▲ Unreachable"), not by a colour.
10. Select a row, then select a different one. **Expected:** the selected row's text stays readable, in
    the colours of the theme's selection.
11. If a health banner or a row in Warning or Error is on screen (the Unreachable and Mount failing rows
    in T3 and T16 are examples), look at it. **Expected:** the banner has the theme's window colour with a
    border in the theme's text colour, and its text is readable.
12. Press **Add Host...** and **Continue**. **Expected:** the hint lines under the first field and the
    note about network drives are readable, not dark grey on black. Save with the Hostname empty.
    **Expected:** the error messages are readable. Cancel out of the form.
13. Open **Import...** and **Cancel**, to look at the window once in this theme. **Expected:** the
    explanatory sentences under "Import from:" are readable.
14. Choose **None** in **Settings > Accessibility > Contrast themes** and **Apply**. **Expected:** the
    window returns to its normal colours by itself: amber and pink rows and the cream banner come back, with
    dark text on each. Put back the theme you wrote down.

**PASS** when every Expected line holds. **FAIL** if any control is read with no name or with a type name,
if a message that appears is not spoken, or if any text is hard to read in Part B. **VOID** if Narrator did
not start, or Windows did not switch theme.

### Results

Leave a cell empty until the run has happened. "Performed on" is the date you ran it;
"Result" is `PASS`, `FAIL`, `VOID` (could not be performed validly) or `NOT RUN`
(with the reason in Notes). Put the log lines that justify the result in Evidence or in
the notes beside it.

| Test | Performed on | Bosun commit | Result | Evidence (log lines, bundle path) | Notes |
|---|---|---|---|---|---|
| T1 Overnight sleep, host reachable | | | | | |
| T2 Network interruption, variant A | | | | | |
| T2 Network interruption, variant B | | | | | |
| T3 Host dies while mounted | | | | | |
| T4 Drag and drop | | | | | |
| T5 Idle unmount | | | | | |
| T5b Activity postpones idle unmount | | | | | |
| T5c Cached reads do not keep it up (known limit) | | | | | |
| T6 Crash recovery | | | | | |
| T7 Dead mount, deep probe | | | | | |
| T7 Method A0, probe uses the mount's connections (bs-8cm) | | | | | |
| T8 Short sleep: budget, no mount while suspended | | | | | |
| T9 On-demand drive after wake (parts A to D) | | | | | |
| T9 part E, 10-minute expiry | | | | | |
| T10 Network-change debounce cap | | | | | |
| T11 First mount, drive type | | | | | |
| T12 Supervisor start failure, red tray | | | | | |
| T13 UI-thread exception survived | | | | | |
| T14 Copy diagnostics | | | | | |
| T15 Automatic wake (no input) is a resume | | | | | |
| T16 Part A, existing hosts still mount (bs-k9x) | | | | | |
| T16 Part B, rclone's refusal texts (bs-k9x) | | | | | |
| T16 Part C, window sentence, no mount (bs-k9x) | | | | | |
| T17 Part A, each source reads and pre-fills (bs-coy8.3) | | | | | |
| T17 Part B, .ppk conversion (bs-coy8.3) | | | | | |
| T17 Part C, cancel at each step (bs-coy8.3) | | | | | |
| T17 Parts D and E, missing source; hosts.toml not loaded (bs-coy8.3) | | | | | |
| TA Part A, Narrator reads every control and row (bs-4shq) | | | | | |
| TA Part B, high-contrast theme (bs-4shq) | | | | | |

`CLAUDE.md` §7 items 4 and 5 are T1 and T2. The ADR-020 recovery paths in `bs-e90`
that are not repeated here (an orphaned rcd, the health banner and Repair buttons,
Restart Bosun from the banner, bounded exit) are checked under that issue; its item 6 is
T1 and T2 and its drive-type note is T11.

### Reading the transition log

The log is the artifact that explains a result after the fact. Two places hold the
transitions:

- **The log files**, `%LOCALAPPDATA%\Bosun\logs\bosun-yyyyMMdd.log`. Complete and
  durable (see *Logs* for rolling and size). Every state change is one entry:

  ```
  2026-11-02 07:00:01.000 -05:00 [INF] Bosun.Supervisor.MountSupervisor
  Host <key> transitioned <From> -> <To> (trigger: <text>)
  ```

  The first line is time, level and source; the second is the message. Use the `Get-BosunLog`
  helper so the time stays attached to the message.
- **The diagnostics bundle**, `hosts.json` > `recentTransitions`: the supervisor's own
  in-memory history, **newest first, the last 300 entries, lost when Bosun restarts**. Each
  entry has `timestampUtc`, `hostKey`, `from`, `to`, `trigger` and `drainCause`. Use it
  when the log is not at hand; for anything older than the current Bosun run, use the files.
  (The window does not list transitions; its row shows only the present state.)

**How to read it.** The states are `Disabled`, `Probing`, `Ready`, `Unreachable`, `Mounting`,
`Mounted`, `Draining` (`docs/ARCHITECTURE.md` §4). The **trigger** is the part that says
why, so read it before the arrow. A healthy host that stays healthy writes almost
nothing: recurring probes run in place and log no transition (rule 10), so a transition
means something changed. Recipe for explaining any result:

1. Find the event that started it, in the system-event lines below, and note its time.
2. Follow that host's transitions from that time. Compare with the Expected chain in the test.
3. Look at `[WRN]` and `[ERR]` entries in the same minute: they carry the probe outcome and detail.
4. A trigger ending in `(<something>)` names the cause that caused the probe or drain.

**System-event lines** (not transitions):

| Line | Meaning |
|---|---|
| `System event: power suspend` / `power resume` | Windows told Bosun the machine is going to sleep / has woken. |
| `Trigger: system suspend event -- issuing SuspendAsync (Invariant I8 budget: 3s)` | The unmount-everything drain starts, with the budget. |
| `... drain confirmed within the 3s budget` | The drain finished in time. |
| `... the 3s suspend budget (Invariant I8) elapsed before the drain confirmed ...` | It did not; resume's re-check is the recovery. |
| `Trigger: system resume event -- issuing ResumeAsync` | Resume handling starts: reconcile with rclone, force-probe, re-enable. |
| `System event: network address changed (settled after debounce, or capped)` | One debounced network change (quiet for 750 ms, or 5 s after the first raw event). |
| `Trigger: network address change event -- issuing NetworkChangedAsync` | Same handling as resume's re-check. |
| `Re-derivation after <trigger> skipped: rclone rcd did not answer core/version ...` | rclone was not answering, so nothing was reconciled or drained that time. |
| `Mounted probe failed for <key> (<outcome>): n/N consecutive failures` | A shallow (TCP) probe of a mounted host failed. |
| `Deep probe failed for mounted host <key> (...): n/2 consecutive deep-probe failures ...` | The SFTP-level probe of a mounted host failed (ADR-016). |
| `Forced deep probe failed for mounted host <key> immediately after <resume or network change> ...` | The same probe forced by a transition; one failure is enough (ADR-017). |
| `Not mounting <key> (...): the system is suspended or a suspend is pending (Invariant I8) ...` | A mount was held back because the machine is suspending, or a suspend has been called and is waiting its turn. |
| `The <tick> tick for <key> was preempted by a pending suspend (Invariant I8, ADR-023) ...` | A routine check (idle probe, mounted shallow or deep probe, VFS sample, idle-unmount, reconciliation) was cut short by a suspend. Its result was thrown away; it did not count as a failed probe. |
| `Abandoning the mount of <key> (...): a suspend is pending and its deep probe passed (Invariant I8) ...` (or `... was preempted ...`) | A mount that was about to be sent was dropped because the machine is about to sleep. Not a mount failure. |
| `Not enabling <key> (...): a suspend is pending ...` | A host's re-enable was held back; it stays `Disabled` and resume enables it. |
| `Idle probe tick for <key> skipped: the system is suspended ...` | The recurring idle probe does nothing while suspended; resume probes the host. |

**Triggers on a transition** (`<x>` is filled in at run time; wording may change, so the
code's typed `drainCause` in `hosts.json` is the reliable field for scripts):

| Transition | Trigger text | Meaning |
|---|---|---|
| `Disabled -> Probing` | `startup` | Bosun started. |
| | `resume: previously enabled` | Waking after the suspend drain. |
| | `auto re-enable after drain` | A drain finished; probing again. |
| | `mount-retry backoff elapsed` | Retrying a failed mount, paced. |
| | `repair: re-probe after drain`, `repair: re-probe` | A Repair action. |
| | `config change: <x>` | `hosts.toml` changed. |
| `Probing -> Ready` / `Unreachable` | `initial probe succeeded (<why>)` / `initial probe failed: <outcome> (<why>)` | The one-shot probe after enabling. |
| `Unreachable -> Ready`, `Ready -> Unreachable` | `probe succeeded (<why>)` / `probe failed: <outcome> (<why>)` | A recurring probe changed the result. `<why>` is `periodic idle probe`, `network change: bypass backoff`, `resume: bypass backoff`, `user retry now`, or `user mount request: immediate probe (ADR-014 rule 8)`. |
| `Ready -> Mounting` | `persistent tier: auto-mount on becoming Ready` | A persistent host mounts itself. |
| | `user/persistent mount request` | A tray or window Mount. |
| | `remount after resume: user-mounted before suspend (ADR-022)` | An on-demand drive returning after wake. |
| | `resume: persistent host held back while suspended`, `mounting became available` | A mount that was held back is now allowed. |
| `Mounting -> Mounted` | `mount/mount succeeded` | The mount worked and read back as a network drive. |
| `Mounting -> Draining` | `deep probe failed entering Mounting: <detail>`, `mount/mount failed: <x>`, `... is presented as a <type> drive ...`, `... does not exist (drive type NoRootDirectory) ...`, `could not verify that <drive> is a network drive ...` | The mount was refused or torn down (Invariants I1 and I7). |
| | `system suspend pending: mount abandoned before mount/mount` | A suspend arrived during a mount's deep probe; `mount/mount` was never sent (ADR-023). |
| `Mounted -> Draining` | `system suspend` | I8: unmount before sleep. |
| | `user unmount` | You asked. The host is parked and will not remount by itself. |
| | `<n> consecutive mounted-probe failures (threshold <N>)` | The host stopped answering (T3). |
| | `<n> consecutive deep-probe failures while mounted (threshold 2): SSH channel confirmed dead (ADR-016)` | T7. |
| | `deep probe failed immediately after <resume or network change>: SSH channel confirmed dead post-transition (ADR-017 ...)` | T1 route B, T2 variant A. |
| | `idle timeout (<n>s without activity)` | T5. |
| | `reconciliation: mount missing from listmounts` | rclone no longer lists a mount Bosun believed in. |
| | `repair: unmount all and re-probe`, `config change: <x>` | A Repair, or a `hosts.toml` change. |
| `Draining -> Disabled` | `drain completed: <the drain's reason>` | The unmount was confirmed. |
| `Disabled -> Mounted` | `startup: adopted existing mount at <drive> ... crash recovery` | Bosun found a surviving mount of the right host at start (T6). |

A worked shape, invented for illustration (not output from a run): a drive that
vanished after a link drop reads as `Mounted -> Draining (trigger: deep probe failed
immediately after network change ...)`, `Draining -> Disabled (trigger: drain
completed: ...)`, `Disabled -> Probing (trigger: auto re-enable after drain)`,
`Probing -> Unreachable (trigger: initial probe failed: ...)`, and later, after the
link is back, `Unreachable -> Ready (trigger: probe succeeded (network change:
bypass backoff))`, `Ready -> Mounting`, `Mounting -> Mounted`. Read it as: network
event, drive taken down on purpose, host unreachable while the link was out, host
back, drive back.

### Repair actions: expected result

A manual test, like T1 to T17.

Do this from the tray (**Repair** submenu), then once more from the banner button if the banner is showing.
Do it with at least one persistent host mounted, and note its drive letter first. Every confirmation below
is the same dialog. If it is shown correctly, none of these should happen: it flashes and closes by itself,
or it sits behind another window. (A fault of that kind, bs-3hx, was the reason the dialog was rebuilt.)

**The dialog (all three).** Within about a second of the click the Bosun main window opens if it was hidden
(or comes to the front if it was open), and a "Bosun - <repair name>" dialog appears centred over it. It
stays up until you answer. It lists the mounted drive letters. **No** is the default button, so Enter means
No. Esc also means No. Closing it any other way (Alt+F4) is "no answer".

**Restart rclone**
- Press **Yes**.
- Log (`%LOCALAPPDATA%\Bosun\logs\`, newest file) shows, in order:
  `Repair: restarting rclone at the user's request; N mounted drive(s) will be dropped and reconciled from scratch`,
  then `Repair: rclone restarted and is healthy; every host is being reconciled from scratch`.
- Drives: every mounted drive letter disappears at once. Persistent hosts mount again, on their old letters,
  within one probe cycle after a fresh probe passes (up to a minute or so). On-demand hosts stay unmounted
  until you mount them from the tray.
- The banner, if it was showing for an rclone fault, clears.
- Press **No** instead: nothing changes, drives stay up, and the log has
  `Repair: Restart rclone was declined (the user answered No at the confirmation); the repair did not run`.

**Unmount all & re-probe**
- Press **Yes**.
- Log: `Repair: unmount all and re-probe at the user's request; draining N mounted drive(s)`, then
  `Repair: unmount all and re-probe was accepted by the supervisor`. The supervisor's own transition lines
  follow, for each host.
- Drives: every mounted drive letter disappears. Each persistent host is probed again and mounts again on its
  old letter once that probe passes. A host you had unmounted yourself, and on-demand hosts, stay unmounted.
- Press **No** instead: drives stay up, and the log says `... was declined (the user answered No ...)`.

**Restart Bosun**
- This dialog always appears, even with no drive mounted. Press **Yes**.
- Log (the old instance): `Repair: restarting Bosun at the user's request (N mounted drive(s)); this is a manual
  restart and is not counted against the watchdog's limit`. The window and tray icon disappear, then come
  back a few seconds later. The new instance's window opens by itself (it is a manual restart, not an
  autostart). The new process has a different PID in Task Manager.
- Drives: drives disconnect when the old Bosun closes. Persistent hosts mount again once the new Bosun has
  probed them. On-demand hosts stay unmounted.
- No "Bosun restarted itself" notice appears (that is for the watchdog), and the watchdog's restart count does
  not go up.
- Press **No** instead: nothing restarts, and the log says `... was declined (the user answered No ...)`.

**If the log says "was not confirmed (the confirmation closed without an answer)"** the dialog went away
without any button being used. That is the old fault, or something closed the dialog. Nothing ran. Report it
with the log lines around it.

### Claude Code session restore (ADR-021): not in this release

> **Do not run C1 to C10 yet.** The feature they test is not built (see *Claude Code session restore* at the
> end of this page). Mark them `NOT RUN`.

Setup for all of these: `[claude_sessions] enabled = true`, the plugin installed,
`remoteControlAtStartup` on, Terminal's own session restore off. "Three sessions"
means three tabs, in different folders, each running `claude` with at least one
prompt sent. "Wait" means at least one minute, so Bosun has classified at least
once.

#### C1: Restart with sessions open  *(the acceptance test for ADR-021)*
1. Three sessions open. Restart Windows.
2. **Pass:** after login, one Terminal window opens with three tabs, each in its
   original folder, each showing its resumed conversation. Each appears in the
   Claude app as connected through Remote Control. One toast says three sessions
   were restored.

#### C2: Restored sessions survive a second restart
1. Straight after C1, without typing into any restored tab, restart again.
2. **Pass:** the same three sessions are restored again.

#### C3: Shut down and power on
1. Three sessions open. Use **Shut down** (Fast Startup on, the Windows default).
   Power on.
2. **Pass:** as C1.

#### C4: Log off and back on
1. Three sessions open. Sign out. Sign back in.
2. **Pass:** as C1.

#### C5: Terminal exits underneath sessions
1. Three sessions open. End `WindowsTerminal.exe` from Task Manager.
2. **Pass:** nothing opens on its own. Launch Terminal: the three sessions are
   restored into that window.

#### C6: Deliberate ends are not restored
1. Four sessions open. In one, type `/exit`. Close a second with its tab's X while
   Terminal stays open. Open a fifth tab, run `claude`, and send nothing. Wait.
2. Restart Windows.
3. **Pass:** only the two untouched, prompted sessions are restored.

#### C7: Closing the only window
1. One Terminal window with two sessions. Close the window with its X.
2. **Pass:** nothing opens on its own. Launch Terminal: both sessions are restored
   (the accepted limitation in ADR-021 Decision 5).

#### C8: Non-interactive runs are not restored
1. In a tab, run a loop of `claude -p "say hi"` calls. Restart mid-loop.
2. **Pass:** no tab opens for any of them.

#### C9: Bosun restarts while sessions run
1. Three sessions open. Use **Repair** > **Restart Bosun** in the tray menu.
2. **Pass:** no new tabs open; the window still lists the three sessions.

#### C10: Tracking not installed
1. Uninstall the plugin and empty `%LOCALAPPDATA%\Bosun\claude-sessions\`. With
   `enabled = true`, start a session in Terminal. Wait.
2. **Pass:** the window says tracking is not reporting and names the plugin as
   the likely cause.

## Claude Code session restore (not in this release)

> **None of this works yet.** Bosun reads `[claude_sessions] enabled` but nothing acts on it: no plugin is
> written, no session is tracked and nothing is restored. This is the plan for the feature (ADR-021), kept
> here for the people who will build it. Do not follow these steps now.

Off by default (ADR-021). To turn it on:

1. Set `enabled = true` under `[claude_sessions]` in `hosts.toml` and save. Bosun
   writes its Claude Code plugin to `%LOCALAPPDATA%\Bosun\claude-plugin\`. If the
   window does not show tracking as on, restart Bosun.
2. Install the plugin once, from any shell:

   ```powershell
   claude plugin marketplace add "$env:LOCALAPPDATA\Bosun\claude-plugin"
   claude plugin install bosun-claude-sessions@bosun
   ```

3. In Claude Code, run `/config` and set **Enable Remote Control for all
   sessions** to `true` (`remoteControlAtStartup`), so restored sessions reconnect
   to your phone and the Desktop app on their own.
4. In Windows Terminal, set **Startup > When Terminal starts** to anything other
   than "Open windows from a previous session". Otherwise Terminal reopens the
   same tabs as plain shells beside the ones Bosun restores.

New sessions are tracked from then on. Sessions already running when you
installed the plugin are not, until they are restarted. The window lists tracked
sessions, and says so if a Claude Code session in Terminal is not reporting, or if
the plugin is out of date after a Bosun update.

What is restored: a session killed by a reboot, shutdown, or logoff reopens when
Bosun starts; a session killed because Terminal exited reopens the next time you
launch Terminal. Closing your last tab, or Terminal's only window, counts as
Terminal exiting, the same way Terminal's own session restore treats it.

What is not: a session you ended (`/exit`, Ctrl+D), a tab you closed while
Terminal kept running, a session you opened and never typed into, `claude -p`
runs, and sessions in an elevated Terminal window.

To turn it off, set `enabled = false`; Bosun stops restoring and leaves its
records alone. To remove it entirely, also run
`claude plugin uninstall bosun-claude-sessions@bosun` and delete
`%LOCALAPPDATA%\Bosun\claude-sessions\` and `%LOCALAPPDATA%\Bosun\claude-plugin\`.
