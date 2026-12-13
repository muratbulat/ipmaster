# Engineering quality

A public summary of how IPMaster is checked against its engineering standards ([docs/standards/](standards/STANDARDS-REGISTER.md)).
IPMaster claims no certification or formal conformance; this page states what is verified, how, and what is not verified.
Last updated: 2026-12-13.

## Automated gates (every push; tests on Windows, Ubuntu and macOS CI)

| Gate | What it checks | Rules |
|---|---|---|
| Build | 0 warnings (warnings are errors), .NET analyzers | IPM-ENG-002 |
| Formatting | `dotnet format --verify-no-changes` | IPM-ENG-002 |
| Tests | about 1,600 unit, integration, CLI-process and headless UI tests on all three systems; loopback and synthetic data only | IPM-TEST-001, IPM-TEST-011 |
| Design system | tokens only, type scale only, every window in Light and Dark at its minimum size, no clipped labels | IPM-UI-001..007 |
| UX writing | sentence-case labels: a source check and a rendered check of every window and tab page; terminology | IPM-TEXT-001 |
| Accessibility (automated) | accessible name for every button and input; Tab and Shift+Tab reach every control and wrap in every window, no trap; WCAG AA token contrast | IPM-A11Y-001..004 |
| Contracts | stable action ids for shortcuts and toolbar; export column names; CLI exit codes; settings migration | IPM-UI-020, IPM-DATA-011, IPM-TEST-006/007 |
| Dependencies | vulnerable and deprecated package check; Dependabot alerts | IPM-SEC-006 |
| Static analysis | CodeQL | IPM-SEC-013 |
| Packages | Windows x64 packages built and their command line run; Linux x64 and macOS Arm64 archives built, unpacked and their command line run (`/version`, unknown argument); the desktop window is not opened | IPM-REL, IPM-TEST-011 |
| Release (on a version tag) | full test run, every package, SHA-256 checksums, licence files, CycloneDX SBOM, build provenance attestations (since 0.11.0, see Supply chain) | IPM-REL |

## Performance

Measured with `tools/IPMaster.Bench`: the real scan engine with simulated probes (20 % of addresses answer in 2–10 ms, the
rest stay silent until a 200 ms timeout; 256 parallel probes). It measures the scheduler, not a network. Windows 11, 32
logical CPUs, .NET 10, Release build.

| Targets | Median of runs | Before this work (main) | Peak working set |
|---|---|---|---|
| 10,000 | 6.71 s (3 runs: 6.64, 6.72, 6.71 s) | 6.71 s | 94 MB |
| 100,000 | 65.86 s (1 run) | 65.95 s | 114 MB |

The lower bound set by silent hosts is 6.4 s and 62.6 s; the scheduler stays within 5 % of it.

Reproduce: `dotnet run -c Release --project tools/IPMaster.Bench -- 10.0.0.1-10.1.134.160 256 200`.

### Scenarios (2026-12-13, commit 02dd7ac + this change)

Synthetic or loopback only; nothing is sent to another computer. Same machine as above (Windows 11 build 26300, 32 logical
CPUs, .NET 10.0.15, Release), 3 runs each; the range of the runs is shown.

| Scenario | Command | Result (3 runs) |
|---|---|---|
| 254 addresses, 20 % live | `ipmaster-bench 10.0.0.1-10.0.0.254 256 200` | 0.22–0.24 s, peak 37 MB |
| 10,000 addresses, 0 % live | `ipmaster-bench 10.0.0.1-10.0.39.16 256 200 0` | 8.39–8.41 s (floor 8.0 s), 75 MB, stop 3–4 ms |
| 10,000 addresses, 20 % live | `… 256 200 20` | 6.73–6.87 s (floor 6.4 s), 94–96 MB, stop 3–4 ms |
| 10,000 addresses, 80 % live | `… 256 200 80` | 8.62–8.68 s (floor from silent hosts 1.6 s), 107–108 MB, stop 9 ms |
| 10,000 addresses, 20 % live, DNS not answering | `… 256 200 20 silent` | 64.5–65.6 s, 89–90 MB: each live host waits the 1 s DNS timeout, 32 lookups at a time (2,000 × 1 s ÷ 32 ≈ 62.5 s) |
| 254 addresses, 80 % live, DNS not answering | `ipmaster-bench 10.0.0.1-10.0.0.254 256 200 80 silent` | 7.11–7.12 s |
| 10,000 addresses, 80 % live, 256 DNS lookups at a time | `… 256 200 80 answers 256` | 4.30–4.38 s (8.62–8.68 s with the default 32) |
| 100,000 result rows, then XML export | `ipmaster-bench results 100000 <file.xml>` | insert 408–481 ms, sort by host name 362–426 ms, filter 28–30 ms, format 500,000 cells 283–286 ms, 54.4 MB XML in 1.20–1.45 s; 24 MB model |
| Path monitor cadence, 1 and 10 targets at 100/250/500/1000 ms (synthetic 2 ms probe, stamped when it completes) | `IPMASTER_BENCH_PATH=<file>` + `dotnet test … --filter-method "*Measure_cadence*"` | achieved p50 within 6 % of the request (94.6–100.1 ms at 100 ms), p95 ≤ 115 ms at 100 ms; route traces stay at one a second (11 in 10 s for one target at 100 ms, the same as at 1 s); stop ≤ 1 ms after a run |
| Host name cache under route churn | `IPMASTER_BENCH_NAMES=<file>` + `dotnet test … --filter-method "*host_name_cache*"` | a confirmed route change every 0.75 s adds about 0.5 names a second (92 bytes each); at most 4 lookups wait when DNS never answers |

Live-heavy scans are bounded by reverse DNS, not by the scheduler: a worker keeps its scan slot while it waits for one of the
32 DNS slots (`DnsConcurrency`), so at 80 % live the scan takes about twice as long as with 256 DNS slots, and a DNS server
that does not answer costs each live host the full DNS timeout. The default is unchanged here; a change needs its own
measurement of DNS servers' tolerance for more parallel queries.

Covered by tests rather than timings: syslog input (`Full_queue_drops_and_counts_instead_of_growing`), SMTP capture limits and
sessions (`MailCaptureLogicTests`, `MailCaptureServerTests`), notification volumes (`NotificationLoadTests`), update checks offline, failing or timing out
(`UpdateCheckerTests`: typed failures, a 5 s timeout, cancelling on exit), and stop or close during blocked probes
(`Stop_and_closing_the_window_cancel_blocked_probes_promptly`).

Measured by hand (no reliable automated number yet); repeat each 3 times and record machine, build and result:
- Start-up: cold (after a restart, first launch) and warm (second launch) time from starting `IPMaster.exe` until the main
  window accepts input; use a stopwatch or Windows Performance Recorder.
- Idle: CPU and working set of the main window after 2 minutes without input (Task Manager details or
  `Get-Process IPMaster | Select CPU, WorkingSet64` twice, 60 s apart).
- Opening and closing tool windows: open and close each Tools window 20 times; the working set after a forced idle minute
  should return to within 10 % of the starting value.
- Sustained syslog and SMTP capture: send loopback traffic (`127.0.0.1`) at a fixed rate for 10 minutes and record received,
  dropped and the working set; never point the senders at another computer.
- UI responsiveness: during a 10,000-address bench scan in the GUI, scrolling and sorting the results grid must not freeze.

## Accessibility

Automated (headless renderer, real key presses): every visible button and input in every window has an accessible name as
Avalonia's automation peers report it; Tab and Shift+Tab reach every enabled control in every window and wrap without a trap;
the IP Calculator's address-family choice, address box and tabs work from the keyboard; text tokens meet WCAG 2.2 AA contrast
in Light and Dark. The website is checked in CI with Playwright (Chromium, Firefox, WebKit, a mobile viewport: keyboard reach,
visible focus, reduced motion, no overflow from 320 px, themes) and Lighthouse (accessibility 100 in light and dark, performance
and best practices at least 95, SEO 100); see docs/WEBSITE.md. These checks do not show how a screen reader
announces the app.

Not verified yet: use with a screen reader (Narrator, NVDA, Orca, VoiceOver), keyboard-only use by a person, and layouts at
125–200 % display scaling (automated renders are at 100 %; Avalonia lays out in device-independent units).

## Platforms

| Platform | Build | Command line | Desktop app |
|---|---|---|---|
| Windows 11 x64 | CI and local; test suite | verified (packages, CI and local) | verified locally: launches and closes cleanly |
| Linux x64 | CI (Ubuntu) and local; test suite | verified (package in CI, WSL Ubuntu) | not verified |
| macOS Arm64 | CI; test suite | verified (package in CI) | not verified |
| macOS x64, Windows Arm64, Linux Arm64 | packages built on release | not verified | not verified |

Headless UI tests on Linux and macOS check layout and keyboard behaviour in Avalonia's headless platform, not in a real
windowing system, so they do not verify the desktop app on those systems.

## Supply chain

Releases carry SHA-256 checksums, a CycloneDX SBOM of the shipped executable (all runtime packages, no test packages) and
SLSA build provenance attestations (`gh attestation verify <file> -R muratbulat/ipmaster`). The attestation step runs only in
the GitHub-hosted release workflow; 0.11.0 is the first release published with it, and each of its files, the SBOM included,
has an attestation. An attestation is signed by GitHub and proves which repository and workflow built a file; it is not code
signing.
The binaries are not code-signed: the project has no Authenticode or Apple Developer ID certificate.

## Not verified

- Interoperability with real equipment for SNMPv3, SSH, remote PowerShell (WinRM), Nmap and Python queries, and UPnP, mDNS,
  WSD, ONVIF and LLDP discovery: implemented and covered by tests against fixtures, not run against real devices.
- The desktop app on Linux and macOS, and Windows on Arm64 (packages are built; the command line runs in CI on Linux x64
  and macOS Arm64).
- Screen readers and display scaling (see Accessibility).
