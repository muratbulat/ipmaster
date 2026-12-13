# IPMaster

IPMaster is a portable network scanner and administration toolkit for Windows, Linux and macOS. One executable
provides a desktop application and a command line. Website and downloads: <https://getipmaster.xyz/>.

## Key capabilities

- IPv4/IPv6 range scanning (ICMP, ARP, TCP ports) with host names, MAC addresses, vendors and device types.
- Remote queries: WMI, registry, services, performance counters, SNMP v1/v2c/v3, SSH, PowerShell and scripts.
- Discovery: DHCP servers, UPnP, mDNS, WSD, ONVIF, duplicate IP addresses, Wake-on-LAN.
- Continuous operations: live monitoring (latency, loss, jitter), background scanning, device history and notifications.
- Network tools: DNS diagnostics and bulk audit, TCP, TLS, HTTP/API, LDAP, NTP, SMTP tools (client tester and a local server that captures mail for inspection), syslog receiver, SNMP tester and
  interface monitor, LLDP/CDP topology, path and MTU analysis, iPerf throughput tests (with an installed iperf3 or iperf2), IP calculator, download/transfer calculator, RAID capacity calculator, device IP
  discovery with an isolated DHCP server, a Wi-Fi analyzer (Windows) and a KMS activation manager (Windows: Windows and Office
  licence status, official KMS client setup keys, confirmed activation against your own KMS host, and License Conversion: Retail, OEM or MAK to KMS, Windows Server Evaluation to the full edition with DISM, Office Retail to Volume with an Office Deployment Tool configuration, each previewed and verified), a WinGet manager (updates and new installs)
  (Windows) and a read-only Group Policy viewer (Windows).
- Exports: CSV, TXT, HTML, XML, JSON, SQLite; light and dark themes; keyboard shortcuts and a command navigator.

## Supported operating systems

- Windows 10/11 (x64, Arm64): all features.
- Linux and macOS (x64, Arm64): scanning, exports, CLI and most tools; Windows-only features (WMI, registry, Wi-Fi
  analysis, some management actions) report "unsupported" with a reason.
- Per-feature details, verification status and the external contracts (CLI, exit codes, files): [COMPATIBILITY.md](COMPATIBILITY.md).

## Requirements

- Release packages come in two flavours: **portable** (`…-portable`, self-contained, no .NET installation needed) and
  **normal** (smaller; needs the [.NET 10 runtime](https://dotnet.microsoft.com/download/dotnet/10.0)). Windows also has
  an MSI installer of the normal flavour.
- Building from source needs the .NET 10 SDK (see `global.json`).
- Optional: Npcap (Windows) or libpcap for packet capture features; Nmap or Python for their query types.

## Build

```powershell
dotnet build IPMaster.slnx
dotnet test --project tests/IPMaster.Tests
./scripts/dev.ps1                  # development build: artifacts/dev/<runtime>/IPMaster(.exe)
```

See [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md) for details.

## Usage

```powershell
IPMaster                           # desktop application
IPMaster --cli /help               # command-line help
IPMaster --cli /range:192.168.1.0/24 /auto:results.csv
IPMaster /version                  # slash switches select the command line directly
IPMaster --help                    # launcher options
```

The command line writes results to stdout or the given file, diagnostics to stderr, and returns an exit code
(0 success, 1 usage, 2 targets, 3 settings, 4 output, 6 scan failed, 130 cancelled).

Updates: release builds of the desktop application check GitHub for a newer stable release at most once a day and show a
notice; nothing is downloaded or installed automatically. Turn it off under Help → Automatically check for updates. The
command line never checks.

## Release packages

```powershell
./scripts/publish.ps1 -Runtimes win-x64     # or -All for Windows, Linux and macOS
./scripts/release-dev.ps1                   # the same packages from dev, checked, in artifacts/dev/ (local testing)
```

Published releases are built from `main` only ([docs/standards/RELEASE.md](docs/standards/RELEASE.md)).

Every package is self-contained (no .NET to install) and holds only the program:

| Platform | Package | |
|---|---|---|
| Windows x64 / Arm64 | `IPMaster-<version>-win-<arch>-portable.exe` | the program itself: run it from any folder |
| Windows x64 / Arm64 | `IPMaster-<version>-win-<arch>-setup.msi` | installs `IPMaster.exe` for all users |
| Linux x64 / Arm64 | `IPMaster-<version>-linux-<arch>.tar.gz` | `IPMaster` (executable) |
| macOS x64 / Apple silicon | `IPMaster-<version>-osx-<arch>.tar.gz` | `IPMaster.app` (unsigned, not notarised) |

They are written to `artifacts/packages/` with `SHA256SUMS.txt`; releases add the CycloneDX SBOM and signed build
provenance. A portable copy keeps its settings next to the executable when that folder is writable, otherwise in the
user's application-data folder. The licence (GPL-3.0-only), the third-party notices and the source are on GitHub; the
GPL text and the notices the bundled components require are also inside the program (Help → Third-party notices, `IPMaster --cli /notices`),
together with the source commit it was built from. The Windows packages are not code-signed unless a release says so.

### Windows Installer (MSI)

```powershell
./scripts/publish.ps1 -Format InstallerMSI -Runtimes win-x64   # -All builds the MSIs with the other packages
```

The MSI installs `IPMaster.exe` in `Program Files\IPMaster` for all users, adds a Start Menu shortcut and an Installed Apps
entry, and supports repair and major upgrades (including from the 0.10 MSI). It runs no custom actions or helper programs
and downloads nothing. Settings and history stay in `%APPDATA%\IPMaster` and are kept on uninstall. Built with WiX Toolset
v5 (MS-RL).

```powershell
msiexec /i IPMaster-<version>-win-x64-setup.msi                         # interactive
msiexec /i IPMaster-<version>-win-x64-setup.msi /qn /norestart          # silent
msiexec /i IPMaster-<version>-win-x64-setup.msi /qn DESKTOPSHORTCUT=1   # with a desktop shortcut
msiexec /x IPMaster-<version>-win-x64-setup.msi /qn /norestart          # silent uninstall
```

A newer installed version is never replaced by an older MSI; uninstall it first.

## Website

<https://getipmaster.xyz/> is the static site in `website/` (plain HTML, CSS and a small script; no build
step: the folder is published as is), deployed by `.github/workflows/pages.yml` on pushes to `main` that change it.
One-time setup: **Settings → Pages → Source: GitHub Actions**. Preview locally with:

```powershell
python -m http.server 8080 -d website      # then open http://localhost:8080/
```

Custom domain: `getipmaster.xyz`, set under **Settings → Pages → Custom domain** (an Actions-deployed site needs no
`CNAME` file). The `canonical` and `og:` URLs in `website/index.html` and `website/license/` use it; change them together
with the domain.

## Documentation

- [CHANGELOG.md](CHANGELOG.md): changes per release.
- [CONTRIBUTING.md](CONTRIBUTING.md) and [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md): build, test and contribute.
- [docs/standards/](docs/standards/STANDARDS-REGISTER.md): engineering, UI, writing, accessibility, protocol, security,
  performance, testing and release rules.
- [SECURITY.md](SECURITY.md): reporting a vulnerability and verifying a download.

## License

Copyright (C) 2026 Murat Bulat.

IPMaster is free software, licensed under the **GNU General Public License version 3 only** (SPDX: `GPL-3.0-only`).
The full text is in [LICENSE](LICENSE).

- You may use, study and modify IPMaster under the terms of the GPLv3.
- If you distribute IPMaster or a modified version, you must do so under the GPLv3: keep the copyright and licence
  notices, mark your changes, and provide the corresponding source code.
- IPMaster comes with no warranty, to the extent permitted by law (GPLv3 sections 15 and 16).
- Third-party components keep their own licences: see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

Distribution and source details: [docs/LICENSING.md](docs/LICENSING.md). The GPL applies to the source in this
repository from the commit that added `LICENSE`; it does not change the terms of packages published before then.
