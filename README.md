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

There is no roadmap and no support commitment.

## Requirements

- Windows 10 (1809+) or Windows 11
- [WinFsp](https://winfsp.dev/)
- [rclone](https://rclone.org/) — on `PATH`, or in a standard install location
  (see `docs/OPERATIONS.md`, *Where Bosun looks for rclone*)
- Windows Terminal
- SSH key-based authentication with `ssh-agent` (password and MFA auth are not
  supported — see `docs/DECISIONS.md`, ADR-007)
No `~/.ssh/config` entry is required. Bosun's Terminal profiles connect using the
`hostname`, `port`, `user` and `identity_file` you configure for each host. If you
*do* have a `Host` block matching a host's hostname — for `ProxyJump` through a
bastion, say — it still applies, since ssh matches `Host` patterns against the
target on the command line. See `docs/DECISIONS.md`, ADR-013 Amendment 1.

## Configuration

Bosun reads `%LOCALAPPDATA%\Bosun\hosts.toml`. The first time it starts and finds
nothing there it writes a template with no hosts in it; add hosts from its window, or
copy `config/hosts.example.toml` over that file and edit. Bosun applies a saved change
to the file while it runs. The schema is documented in
[`docs/CONFIG-SCHEMA.md`](docs/CONFIG-SCHEMA.md).

The file lives outside the repository and never leaves your machine. A
`config/hosts.toml` inside a checkout is gitignored for the same reason; it is only a
development override, used when a build is pointed at it.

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

MIT.
