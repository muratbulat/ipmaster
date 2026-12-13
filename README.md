<p align="center">
  <img src="website/public/images/branding/ipmaster-icon.png" alt="" width="88" height="88">
</p>

<h1 align="center">IPMaster</h1>

<p align="center"><strong>From SysAdmins, for SysAdmins.</strong><br>
Network scanning, monitoring and diagnostics in one desktop toolkit, with a command line in the same executable.</p>

<p align="center">
  <a href="https://github.com/muratbulat/ipmaster/releases/latest"><img alt="Latest release" src="https://img.shields.io/github/v/release/muratbulat/ipmaster?sort=semver&display_name=tag"></a>
  <a href="https://github.com/muratbulat/ipmaster/actions/workflows/ci.yml?query=branch%3Amain"><img alt="CI" src="https://github.com/muratbulat/ipmaster/actions/workflows/ci.yml/badge.svg?branch=main"></a>
  <a href="LICENSE"><img alt="Licence: GPL-3.0-only" src="https://img.shields.io/badge/licence-GPL--3.0--only-blue"></a>
</p>

<p align="center">
  <a href="https://getipmaster.xyz/">Website</a> ·
  <a href="https://github.com/muratbulat/ipmaster/releases/latest">Download</a> ·
  <a href="docs/INSTALL.md">Install</a> ·
  <a href="CHANGELOG.md">Changelog</a> ·
  <a href="SECURITY.md">Security</a>
</p>

![IPMaster main window after scanning 10.20.0.1-10.20.0.64 of the synthetic murat.local network: sixteen devices with IP address, MAC address, response time, host name and device type](website/public/images/gallery/scan-results.png)

IPMaster is an open-source network scanner and administration toolkit for Windows, with Linux and macOS builds. It finds
the devices on a network, keeps watching them, and puts the everyday diagnostics a system administrator needs in one place:
no account, no cloud service, no telemetry.

## Download

| Platform | Package |
|---|---|
| Windows 10/11 x64, Arm64 | Portable package (run from anywhere) or MSI installer (all users, silent install, upgrades) |
| Linux x64, Arm64 | `.tar.gz` with the `IPMaster` executable (preview) |
| macOS Apple silicon, Intel | `.tar.gz` with `IPMaster.app`, unsigned (preview) |

All packages are on the [latest release](https://github.com/muratbulat/ipmaster/releases/latest) page with `SHA256SUMS.txt`;
from 0.11 every package is self-contained, so no .NET installation is needed (0.10's MSIs need the .NET 10 Desktop Runtime). Installation, MSI options, verification and where
settings are kept: [docs/INSTALL.md](docs/INSTALL.md).

## Key capabilities

- **Scanning**: IPv4 and IPv6 ranges with ICMP, ARP and TCP ports; host names, MAC addresses, vendors and device types;
  exports to CSV, TXT, HTML, XML, JSON and SQLite.
- **Discovery**: DHCP servers, UPnP, mDNS, WS-Discovery, ONVIF, LLDP/CDP topology, duplicate addresses, Wake-on-LAN, and
  device IP discovery with an isolated DHCP server.
- **Monitoring**: live latency, loss and jitter, background scans, device history and notifications (ntfy, webhooks,
  Gotify, e-mail, desktop); a continuous network path and MTU monitor.
- **Network tools**: DNS diagnostics and bulk audit, TCP, TLS, HTTP/API, LDAP, NTP, SMTP (client tester and a local capture
  server), syslog receiver, SNMP v1/v2c/v3 with an interface monitor, iPerf throughput tests.
- **Remote management**: WMI, registry, services, performance counters, SNMP, SSH, PowerShell and script queries as scan
  columns, with an encrypted credential store.
- **Windows administration**: Wi-Fi analyzer and optimizer, WinGet manager, read-only Group Policy viewer, KMS activation
  manager with licence conversion.
- **Calculators**: IP subnets (IPv4 and IPv6), download/transfer time and RAID capacity.

<table>
  <tr>
    <td width="50%"><img src="website/public/images/gallery/network-path-mtu-monitor.png" alt="Network Path and MTU Monitor with per-hop loss, median, 95th percentile and jitter for a synthetic path"></td>
    <td width="50%"><img src="website/public/images/gallery/ip-calculator.png" alt="IP Calculator with an IPv4 subnet, its bit-level breakdown and subnet splitting"></td>
  </tr>
  <tr>
    <td><img src="website/public/images/gallery/smtp-tools.png" alt="SMTP Tools client tester showing each SMTP stage of a test against a demo server"></td>
    <td><img src="website/public/images/gallery/wi-fi-analyzer-optimizer.png" alt="Wi-Fi Analyzer and Optimizer with networks, channels and channel advice from demo data"></td>
  </tr>
</table>

Screenshots use synthetic demo data. More on the [website](https://getipmaster.xyz/#screenshots).

## Platforms

| | Windows 10/11 | Linux | macOS |
|---|---|---|---|
| Desktop application | Yes | Preview, not yet validated | Preview, not yet validated |
| Command line | Yes | Run on x64 | Built |
| Scanning, discovery, monitoring, network tools | Yes | Yes | Yes |
| WMI, registry, Wi-Fi, WinGet, Group Policy, KMS | Yes | Unsupported (with a reason) | Unsupported (with a reason) |

Per-feature status and the stable contracts (command line, exit codes, files): [COMPATIBILITY.md](COMPATIBILITY.md).

## Command line

```powershell
IPMaster --cli /help                                   # all switches
IPMaster --cli /range:192.168.1.0/24 /auto:results.csv # scan and save
IPMaster /version                                      # a slash switch selects the command line directly
```

Results go to stdout or the given file, diagnostics to stderr; exit codes: 0 success, 1 usage, 2 targets, 3 settings,
4 output, 6 scan failed, 130 cancelled.

## Documentation

- [docs/INSTALL.md](docs/INSTALL.md): packages, MSI options, download verification, settings, updates.
- [CONTRIBUTING.md](CONTRIBUTING.md) and [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md): build, test, package and contribute.
- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md): projects, layers and the scan engine.
- [docs/standards/](docs/standards/STANDARDS-REGISTER.md): engineering, UI, writing, accessibility, protocol, security,
  performance, testing and release rules; [docs/QUALITY.md](docs/QUALITY.md) for their status.
- [docs/WEBSITE.md](docs/WEBSITE.md): the website and its quality gates.
- [SECURITY.md](SECURITY.md): reporting a vulnerability. [SUPPORT.md](SUPPORT.md): getting help.

## License

Copyright (C) 2026 Murat Bulat. IPMaster is free software under the **GNU General Public License version 3 only**
(`GPL-3.0-only`, [LICENSE](LICENSE)), with no warranty. Third-party components keep their own licences
([THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)); distribution and source obligations: [docs/LICENSING.md](docs/LICENSING.md).
