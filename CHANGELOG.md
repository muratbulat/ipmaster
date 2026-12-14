# Changelog

All notable changes to IPMaster. The format follows [Keep a Changelog 1.1.0](https://keepachangelog.com/en/1.1.0/) and the
project uses [Semantic Versioning 2.0.0](https://semver.org/spec/v2.0.0.html) (pre-1.0: a minor version may change behaviour).

## [Unreleased]

## [0.12.0] - 2026-12-14

### Added

- DNS Tools → Benchmark: measures resolvers over UDP (TCP after a truncated reply), TCP, DNS over TLS and DNS over HTTPS, IPv4
  and IPv6. Three workloads are kept apart: a repeated name (usually cached), each lookup name once (may still be cached) and
  random names that should not exist (NXDOMAIN; resolvers that answer them with addresses are marked). Median, 95th percentile,
  valid-answer rate, timeouts and errors per resolver; only complete runs with at least 95 % valid answers are ranked. One
  attempt per query, a reproducible randomised order, a global query rate and a limit on resolvers at once; encrypted
  connections are validated against the system's trusted certificates and their set-up time is shown separately. System
  resolvers are detected and marked; public presets, custom endpoints, pinning, list import/export and CSV/JSON export with
  the run parameters. Nothing is sent before Start, and the system's DNS settings are never changed. Navigator command
  "DNS Tools: Benchmark".

### Changed

- Credential Manager moved from the Tools menu to Options, next to the other managers. Its command id, saved shortcuts,
  Navigator entry and modal window are unchanged.
- **Network Path & MTU Monitor** redesigned: a compact toolbar (target, Start and Stop, interval, **Settings…**, **Export ▾**
  with copy, CSV, HTML and PNG, **Session ▾** with save and load), a target list you can hide and resize, and summary cards
  for latency, packet loss, jitter, sampling and route. The **Trace** tab shows the hop table with a best–average–worst
  bar per hop above two synchronized timelines (end to end and a chosen hop; zooming or panning one moves both). Route
  changes and alerts share one tab; History and Path MTU are unchanged in function. Probe, alert and history settings
  moved to a settings dialog.
- Intervals are in milliseconds: 100 ms, 250 ms, 500 ms, 1 s (the new default, was 2 s), 2 s, 5 s or any custom value
  from 100 ms to 1 hour, changeable while monitoring. The route is traced at its own interval (1 s by default); rounds in
  between probe only the destination, and a trace runs beside them, so routers that do not answer never slow the
  end-to-end cadence. Rounds never overlap and a slow round is not followed by a burst. The sampling card shows the
  measured interval and why it is longer when lost probes wait for their timeout. The timeline keeps one hour at any
  interval; history is written only when a minute completes or the route changes. Settings and session files of 0.11
  (interval in seconds) still load.
- **Path MTU** shows the value prominently with **Exact** or **Lower bound** (the largest size tested was answered), the
  probes sent, the ping payload and the largest size tested; the largest size is configurable from 576 to 9,216 bytes for
  jumbo frames.
- **RAID Calculator** redesigned as a compact two-column tool: configuration on the left, results on the right (stacked
  in a narrow window). Disks, hot spares and RAID groups are number boxes with arrow buttons (the slider is gone);
  explanations moved to tooltips and only errors you can act on stay visible. A **strip size** (4 KiB to 2,048 KiB, or
  custom) adds the stripe geometry: data stripe width, data stripe size, redundancy per stripe and full stripe size, per
  group for RAID 50/60 and N/A for RAID 1 and JBOD; it never changes the capacity. The disk layout boxes each group,
  mirror pair and the hot spares, and draws the second parity of RAID 6/60 in its own colour.

### Fixed

- Syslog Server: stopping the receiver on macOS and Linux could end with a socket error instead of stopping cleanly.

## [0.11.0] - 2026-12-13

### Added
- **Update check** (Help → **Check for updates…**, and **Automatically check for updates**, on by default): release builds
  ask GitHub for the latest stable release once a day, 3 seconds after the main window opens (never during start-up or in
  the CLI). A newer version shows a dismissible notice with **Download update** (opens the release page in the browser)
  and **Skip this version**. Nothing is downloaded, run or installed; drafts and pre-releases are never offered; offline,
  proxy, certificate and rate-limit problems are silent for the automatic check. One anonymous request (the version is in
  the User-Agent), a 5-second limit, the cached ETag, and the operating system's certificate validation.
- Tools → **Network Path & MTU Monitor** (the Network Path & MTU Analyzer, upgraded; same command id and shortcut): continuous
  traceroute to up to 10 targets at once, IPv4 and IPv6. Hops are found with ICMP, several TTLs in parallel; end to end is
  measured with ICMP echo or a TCP connection to a port. Per hop: sent, received, loss, last, best, average, worst, median,
  95th percentile and jitter, with the reverse DNS name. Tabs: Live trace, Timeline (zoomable latency with a loss band and
  route-change marks), Route changes (every route with its own statistics, load-balanced hops, alerts), History (optional
  per-minute statistics in a local database with retention, `ipmaster.paths.db`) and Path MTU. Configurable loss, latency
  and route-change alerts; CSV, HTML and PNG export, copy, and saved sessions (JSON). The notes separate real loss from
  routers that only rate-limit ICMP, probes that could not be sent and cancelled rounds, and never claim a definite fault.
  UDP probing is not offered: it needs raw sockets.
- Tools → **SMTP Tools** → **Server & mail capture**: a local SMTP server that keeps every message it receives for
  inspection and never relays or forwards one. Listen address and port (127.0.0.1:2525 by default; another address only
  after a confirmation), Start and Stop with live status, a searchable message list (From, To, subject, time, size,
  attachments), plain text, HTML shown as text (no scripts, no remote images), headers, raw source and attachments (saved
  on request, never opened), copy, delete, clear and export as .eml. Advanced settings: STARTTLS or implicit TLS with a
  temporary in-memory certificate or a .pfx file, required authentication, message size, connection and storage limits,
  and an optional history of .eml files. One click sets the client tester up to send to it. Built on SmtpServer (MIT).
- Tools → Calculators → **RAID Calculator**: usable, raw, redundancy and hot spare capacity (decimal and binary units),
  storage efficiency and fault tolerance for RAID 0, 1, 5, 6, 10, 50, 60 and JBOD with equal-sized disks; a disk layout
  with distributed parity, mirror pairs, groups and spares; a comparison of every level; live recalculation. Guaranteed
  and conditional fault tolerance are stated separately. Offline: no disk is read or changed.
- Options → **Reset to defaults**: every option on the Options tabs back to its default after a confirmation; ranges,
  credentials, profiles, columns and applications stay. Nothing is saved until OK.
- Release workflow: a CycloneDX SBOM of the shipped executable (listed in `SHA256SUMS.txt`) and SLSA build
  provenance attestations, signed by GitHub, for every package (`gh attestation verify <file> -R muratbulat/ipmaster`).
- Engineering standards in `docs/standards/` with stable requirement IDs and a public quality summary in `docs/QUALITY.md`.
- Options > View > "ISO 8601 timestamps with UTC offset in results and exports" (off by default).
- Automated checks for sentence-case labels (in the source and in every rendered window and tab page), keyboard
  reachability (Tab and Shift+Tab in every window) and export column names.
- CI runs the test suite on macOS too, and unpacks the Linux x64 and macOS Arm64 archives and runs their command line.

### Changed
- **Release packages** (D-142): Windows downloads are the program itself, `IPMaster-<version>-win-<arch>-portable.exe`, and
  `IPMaster-<version>-win-<arch>-setup.msi`; Linux and macOS are `IPMaster-<version>-<linux|osx>-<arch>.tar.gz`. Every
  package is self-contained (no .NET runtime to install) and holds only the program: the ZIPs, the framework-dependent
  builds and the README, LICENSE, notices and `SOURCE.txt` files are gone. The licence, the third-party notices and the
  source commit are shown in the program (Help → **Third-party notices…**, `--cli /notices`) and are on GitHub.
- The MSI installs `IPMaster.exe` only, runs no custom actions or helper programs during setup (the .NET runtime check
  is gone with the framework-dependent build) and records its folder in `HKLM\SOFTWARE\IPMaster`. It upgrades the 0.10
  MSI in place; settings and history in `%APPDATA%\IPMaster` are kept.
- Documentation: a new README, [docs/INSTALL.md](docs/INSTALL.md) (packages, MSI options, verification, settings) and
  [docs/WEBSITE.md](docs/WEBSITE.md); community files (code of conduct, support, issue forms, pull request template).
- Development happens on `dev`; `main` is updated only by pull request from `dev` and is the only source of releases and
  the website. `scripts/release-dev.ps1` builds checked packages of `dev` for local testing (never tagged or uploaded);
  `scripts/release-main.ps1` builds, tags and, after explicit authorization, publishes stable releases from `main`.
  Automatic Dependabot update pull requests are turned off; vulnerability alerts and the CI package check remain.
- The SMTP Client Tester is now the Client tester tab of Tools → SMTP Tools (same command id and shortcut), with a compact layout. Server, port, security, authentication, From, To, Subject and Message stay in
  view; connection options (timeouts, EHLO name, authentication mechanism, certificate checks), more message options (Cc,
  Bcc, body format, attachments) and the SMTP envelope are collapsed and open by themselves when they hold a value. The
  envelope overrides are now "SMTP sender (MAIL FROM)" and "SMTP recipients (RCPT TO)" and show the addresses derived from
  From, To, Cc and Bcc. Results are a table of stage, status, SMTP reply code and duration with an explanation only where a
  stage needs attention; the redacted session log is in a collapsed section with copy and save. The buttons are "Test
  connection", "Test recipients" and "Send test email". Server acceptance is never shown as delivery.
- The LLDP / CDP Topology Explorer's Tools menu access key is now X (L belongs to the RAID Calculator).
- Menus, buttons, check boxes, tabs, tooltips, form labels and table headers use sentence case ("Load results…",
  "Test connection", "IP address", "Hostname"). Export column names are unchanged.
- Keyboard shortcuts and hidden toolbar buttons are stored by stable action ids; settings migrate automatically to schema 2
  (the previous file is kept as `ipmaster.settings.json.schema1.bak`, or `schema1-2.bak` if a different copy exists; it is
  encrypted when a master password is set).
- More labels in sentence case: IP Calculator, KMS Activation Manager, Device & IP Discovery, DNS and SNMP tools, Group Policy
  Viewer ("GPO name"), Remote Query Manager, SMTP Client Tester and WinGet Manager ("Up to date", "Update available").
- iPerf and the Download Calculator show rates in SI notation (kbit/s, Mbit/s, Gbit/s) and sizes in kB; older inputs such
  as "100 Mbps" still work, and exports are unchanged.
- Selectable result text is no longer a Tab stop.
- The Options window uses the standard 12 px body text and the standard 560 px minimum width.
- The website uses the custom domain <https://getipmaster.xyz/>.

### Fixed
- Closing the main window ended the process with an unhandled exception (services were disposed synchronously).
- Path MTU discovery sent all-zero ICMP payloads, which some hosts leave unanswered; it now sends a patterned payload.
- 26 inputs and tables had no accessible name (screen readers announced only the control type).
- "Reset to defaults" was clipped at the Options minimum width and sat right of Cancel.
- Settings migration: unlocking an encrypted older settings file did not keep a backup; a failed backup was not reported and
  the file could be rewritten without one. The file is now changed only after a backup exists, and a wrong master password
  changes nothing.
- Setting, changing or removing the master password left earlier settings backups unencrypted or under the old password; they
  now follow the current password (removing it keeps them encrypted).
- Tab stopped at the last control in windows whose last control sat on a tab page (IP Calculator and others); Tab and
  Shift+Tab now wrap. The Nmap page reaches its buttons in layout order.

## [0.10.0] - 2026-11-29

### Added
- Notification Center: rules for background scans, live monitoring and scans, delivered to ntfy, webhooks, Gotify,
  e-mail or the desktop; `/notify` command-line switches.
- KMS License Conversion: Retail, OEM or MAK to KMS; Windows Server Evaluation to the full edition with DISM; Office
  Retail to Volume with an Office Deployment Tool configuration. Each conversion is previewed and verified.
- External Tools Manager: detection, verified installs and updates of Nmap, Python, iperf, Npcap and more.
- Project website and GitHub Pages workflow; licence GPL-3.0-only.

### Fixed
- Project health audit fixes (`/live` exit, button exceptions, install concurrency, device URL safety, PATH handling,
  time-bounded shutdown, ONVIF credentials, encrypted webhook URLs and more).
- A scan stopped while its results view faulted now reports the fault.

## [0.9.0] - 2026-11-26

### Added
- iPerf Network Performance, Group Policy Viewer, WinGet Manager and KMS Activation Manager.
- MSI installer in the release pipeline.

## [0.8.0] - 2026-11-25

### Added
- First public release: range scanning, device discovery, remote queries, monitoring and network tools; portable and
  framework-dependent packages.

[Unreleased]: https://github.com/muratbulat/ipmaster/compare/v0.12.0...HEAD
[0.12.0]: https://github.com/muratbulat/ipmaster/compare/v0.11.0...v0.12.0
[0.11.0]: https://github.com/muratbulat/ipmaster/compare/v0.10.0...v0.11.0
[0.10.0]: https://github.com/muratbulat/ipmaster/compare/v0.9.0...v0.10.0
[0.9.0]: https://github.com/muratbulat/ipmaster/compare/v0.8.0...v0.9.0
[0.8.0]: https://github.com/muratbulat/ipmaster/releases/tag/v0.8.0
