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
| Release (on a version tag) | full test run, every package, SHA-256 checksums, licence files, CycloneDX SBOM, build provenance attestations (configured; none generated yet, see Supply chain) | IPM-REL |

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
SLSA build provenance attestations (`gh attestation verify <file> -R muratbulat/ipmaster`). The attestation step is configured
in the GitHub-hosted release workflow and runs only there: no release has been published with it yet, so no attestation has
been generated or verified. An attestation is signed by GitHub and proves where a file was built; it is not code signing.
The binaries are not code-signed: the project has no Authenticode or Apple Developer ID certificate.

## Not verified

- Interoperability with real equipment for SNMPv3, SSH, remote PowerShell (WinRM), Nmap and Python queries, and UPnP, mDNS,
  WSD, ONVIF and LLDP discovery: implemented and covered by tests against fixtures, not run against real devices.
- The desktop app on Linux and macOS, and Windows on Arm64 (packages are built; the command line runs in CI on Linux x64
  and macOS Arm64).
- Screen readers and display scaling (see Accessibility).
