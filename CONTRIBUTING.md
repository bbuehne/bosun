# Contributing

Bosun is a personal tool developed in the open. That shapes what is useful.

**Bug reports: yes, please.** Especially from environments the author cannot
reproduce — corporate VPNs, domain-joined machines, docking stations, bastion
hosts, unusual SFTP server configurations. Include:

- Windows version, WinFsp version, rclone version, and the Bosun release you run
- The part of the log in `%LOCALAPPDATA%\Bosun\logs\` that covers the problem
- Your `%LOCALAPPDATA%\Bosun\hosts.toml`, with host names, user names and key paths replaced
- What the host's row in the window said, and any banner

**Copy diagnostics**, in the tray menu and the window, collects most of this in one zip file. Bosun masks
passwords and secrets in it, but not host names, user names or file paths. Issues here are public,
so read the files before you attach them. *Logs* in [`docs/OPERATIONS.md`](docs/OPERATIONS.md#logs) lists
what the zip holds.

**Feature requests: probably no.** Not out of hostility. This tool is reliable
because it is small and serves one workflow. Additions that serve a hypothetical
different user make it worse for the actual one. If you need something
different, forking is encouraged — MIT, do as you like.

**Pull requests:** open an issue first so we can agree the change belongs before
you spend time on it. *Running the tests* in
[`docs/OPERATIONS.md`](docs/OPERATIONS.md#running-the-tests) says how, and why you should not start a
build of Bosun beside the one you use: both would drive the same rclone port, drive letters and
Terminal profiles.

**No support commitment.** Responses happen when they happen.
