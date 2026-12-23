# Bosun

Windows tray app for managing SSH sessions, Windows Terminal profiles, and
supervised SFTP drive mounts.

> **Warning — this tool mounts network filesystems.**
> Bosun creates and removes drive letters backed by SFTP. When a mount
> misbehaves, Windows File Explorer, file dialogs, and `dir` can hang for
> seconds at a time, in applications unrelated to Bosun. The design goes to
> some lengths to prevent this (mounts are removed proactively when a host stops
> responding), but you should understand the failure mode before installing it.

## What it does

- **Windows Terminal profiles**, generated per host, with per-host tab colours
  and optional tmux auto-attach. Written as a Terminal *fragment*, so your own
  `settings.json` is never touched.
- **Supervised SFTP mounts** via rclone + WinFsp. Each host is independently
  configured as persistent (mounted whenever reachable), on-demand (mounted from
  the tray), or none.
- **Session monitoring** — which hosts have live `ssh.exe` sessions, and their
  connection state.
- **Sleep and network awareness** — mounts are dropped before the machine
  suspends and re-established after it resumes, on whatever network it wakes up
  on. Sleeping overnight, or losing the network for a while, should leave nothing
  wedged: after any such transition Bosun re-derives what is actually mounted
  rather than trusting what it believed beforehand.

Drive letters mean drag-and-drop with real Explorer windows, in both directions.

### Importing hosts you already have

The window's **Import...** button fills in the new-host form from a connection saved by
another tool. It reads the OpenSSH config (`~/.ssh/config`), FileZilla, PuTTY, WinSCP,
rclone (the sftp remotes in its configuration file) or a Bitvise profile you choose. Nothing is read
until you pick a source, you pick one connection, and nothing is saved until you press
Save in the form. Saved passwords and passphrases are never read. For a PuTTY `.ppk` key
Bosun offers to write an unprotected OpenSSH copy where you say; it never does it silently, and a
passphrase-protected key is not converted. See `docs/OPERATIONS.md` (*Importing hosts*) and
ADR-019's `bs-coy8` amendment.

## Status

Early. Built for one person's daily workflow and shared in case it is useful to
someone else.

Bug reports are genuinely welcome, particularly from environments the author
cannot reproduce — corporate VPNs, domain-joined machines, docking stations,
bastion hosts. Feature requests that do not serve the author's own use are
likely to be declined; that is not hostility, it is the reason the tool stays
small enough to be reliable.

There is no support commitment and no schedule. Ideas that may or may not happen are listed under
*Possible later* in [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md).

## Requirements

- Windows 10 (1809 or later) or Windows 11, 64-bit
- Windows Terminal, and the OpenSSH client that comes with Windows
- [WinFsp](https://winfsp.dev/) and [rclone](https://rclone.org/), for the drives. Without them
  Bosun still runs, and the Terminal profiles still work.
- For each host, an SSH key. Password and multi-factor sign-in are not supported
  ([ADR-007](docs/DECISIONS.md)).

**To mount a drive, the key file must be in OpenSSH format and have no passphrase.** Bosun has no way
yet to unlock a protected key for rclone, even when `ssh-agent` holds it. A Terminal tab is plain
`ssh`, so a protected key works there: ssh uses your agent or asks for the passphrase.

## Install

There is no installer. Bosun is one file, `Bosun.exe`, with the .NET runtime inside it.

1. Install WinFsp and rclone:

   ```powershell
   winget install WinFsp.WinFsp
   winget install Rclone.Rclone
   ```

2. Download `Bosun.exe` and `Bosun.exe.sha256` from the
   [latest release](https://github.com/bbuehne/bosun/releases/latest). To check the download, compare
   the result of this command with the text in the `.sha256` file:

   ```powershell
   (Get-FileHash .\Bosun.exe).Hash
   ```

3. Move `Bosun.exe` to the folder where it will stay, for example
   `%LOCALAPPDATA%\Programs\Bosun`. *Start with Windows* remembers where the file was.
4. Start `Bosun.exe`, but not as administrator: drives mounted that way do not show up in Explorer.
   The file is not code-signed, so Windows may warn you about it first.
5. On first start the window says **No hosts configured yet**. Press **Add Host...**, or
   **Import...** to start from a connection another tool saved.
6. For a new host, choose **Open terminal** in its menu once, and accept the host key after checking
   it. Bosun mounts a drive only from a host whose key is in `%USERPROFILE%\.ssh\known_hosts`.
7. To start Bosun when you sign in, tick **Start with Windows** in the menu of its icon.

Closing the window leaves Bosun running in the notification area. Its icon there has a menu for
each host (mount, unmount, open a terminal, open in Explorer), for repairs, and for **Exit**, which
unmounts the drives first.

To build it yourself instead, install the .NET 10 SDK and run
`dotnet publish src/Bosun/Bosun.csproj -c Release -o publish`.

### Update

Choose **Exit** from the icon's menu, replace `Bosun.exe`, and start it again.

### Uninstall

1. In the icon's menu, clear **Start with Windows**, then choose **Exit**.
2. Delete `Bosun.exe`.
3. Delete `%LOCALAPPDATA%\Microsoft\Windows Terminal\Fragments\Bosun` to remove the Terminal profiles.
4. Delete `%LOCALAPPDATA%\Bosun` to remove your configuration and logs. **Look in its `keys` folder
   first:** SSH keys that Bosun converted for you may be there.
5. Optional: in rclone's configuration file, `%APPDATA%\rclone\rclone.conf`, delete the sections whose
   names start with `bosun-`.

## Configuration

You can do everything about hosts in the window. The settings are in
`%LOCALAPPDATA%\Bosun\hosts.toml`, which you can also edit by hand; Bosun applies a saved change while
it runs. [`docs/CONFIG-SCHEMA.md`](docs/CONFIG-SCHEMA.md) describes every setting, and
[`config/hosts.example.toml`](config/hosts.example.toml) is a full example.

No `~/.ssh/config` entry is needed: Bosun uses the `hostname`, `port`, `user` and `identity_file` you
give for each host. A `Host` block that matches the hostname still applies to Terminal tabs, for
example one with `ProxyJump` (ADR-013, Amendment 1). It does **not** apply to drives: rclone does not
read the ssh config.

Your `hosts.toml` never leaves your machine. Keep it out of bug reports, or replace the host and user names.

## When something goes wrong

A coloured icon and a banner in the window say what is wrong and offer the matching repair.
[`docs/OPERATIONS.md`](docs/OPERATIONS.md) explains the messages, the logs and the repair menu.

## Design

- [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) — components, the mount state
  machine, failure modes
- [`docs/DECISIONS.md`](docs/DECISIONS.md) — why it is .NET and not Python, why
  rclone and not sshfs-win, why mounts are dropped rather than retried

## Why "Bosun"

The boatswain is the crew member responsible for the rigging: inspecting the
lines, replacing them before they part, keeping everything secure while everyone
else gets on with their work.

## Licence

[MIT](LICENSE).
