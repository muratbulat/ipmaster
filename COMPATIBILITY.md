# Compatibility

What IPMaster supports on each platform, and the external contracts that changes must not break without a migration.
Status words: **Verified** (run on that platform, with evidence), **Built** (packages are produced, not validated on that
platform), **Unsupported** (the feature reports *Unsupported/Unavailable* with a reason).

## Platforms

| Platform | Architectures | Desktop app | Command line | Evidence |
|---|---|---|---|---|
| Windows 10/11 | x64, Arm64 | Verified (x64) | Verified (x64) | full test suite and packaged-app smoke tests on Windows 11 x64; Arm64 is built, not run |
| Linux | x64, Arm64 | Built (preview) | Verified (x64) | CI `Build and test (ubuntu-latest)` (headless tests) and `Packages (linux-x64)` (command line of both archives); CLI run in WSL Ubuntu |
| macOS | x64, Arm64 | Built (preview) | Verified (Arm64) | CI `Build and test (macos-latest)` (headless tests) and `Packages (osx-arm64)` (command line of both archives); unsigned `IPMaster.app`; the desktop app has not been opened on a Mac |

Requirements: Windows packages marked *portable* are self-contained; the other packages and the MSI need the .NET 10
runtime. Packet capture needs Npcap (Windows) or libpcap (Linux, macOS).

## Feature capability matrix

| Feature | Windows | Linux | macOS | Notes |
|---|---|---|---|---|
| Range scanning (ICMP, TCP, DNS, ports) | Yes | Yes | Yes (not validated) | raw ICMP may need privileges on Linux/macOS |
| ARP / MAC addresses | SendARP | neighbour table | neighbour table | |
| WMI, registry, services, Windows queries | Yes | Unsupported | Unsupported | |
| SNMP, SSH, HTTP/API, LDAP, NTP, SMTP, DNS, TLS, TCP tools | Yes | Yes | Yes (not validated) | |
| SMTP server and mail capture | Yes | Yes | Yes (not validated) | loopback integration tests run on all three in CI | Yes | Unsupported | Unsupported | |
| Packet capture (passive discovery, DHCP, LLDP listening) | Npcap | libpcap | libpcap | optional external dependency |
| Wi-Fi Analyzer | Yes (Native Wifi API) | Unsupported | Unsupported | nl80211 / CoreWLAN not implemented |
| WinGet Manager, Group Policy Viewer, KMS Activation Manager | Yes | Unsupported | Unsupported | |
| Temporary adapter address | Yes | Unsupported (manual `ip addr add`) | Unsupported (manual `ifconfig alias`) | |
| Nmap / Python queries, iPerf | with Nmap, Python, iperf3/iperf2 installed | same | same | External Tools Manager detects them |
| Credential vault | DPAPI or master password | master password | master password | |

## External contracts

Changes to these need an issue, a migration where data is involved, and a CHANGELOG entry.

| Contract | Definition | Compatibility rule |
|---|---|---|
| CLI switches and help | `src/IPMaster.Cli/CommandLine.cs` | switches are never renamed or removed; an unimplemented switch exits 5 |
| CLI exit codes | 0 ok, 1 usage, 2 invalid/empty/oversized targets, 3 settings error, 4 output error, 5 switch not implemented, 6 scan failed, 7 notification not delivered, 130 cancelled | values never change meaning |
| CLI streams | results on stdout, diagnostics on stderr | scripts may rely on this split |
| Settings file | `ipmaster.settings.json` (portable folder or the user profile; `IPMASTER_CONFIG_DIR`), schema 2 | new properties have defaults; older files load and migrate forward (D-016); the pre-migration file is kept as `ipmaster.settings.json.schema<N>.bak` (an existing different copy is kept and the new one is `schema<N>-2.bak`, `-3`…) before the file is rewritten; if no backup can be written, the file is not changed; under a master password the backups are encrypted too; a wrong master password changes nothing; a newer schema is opened read-only, never overwritten |
| History database | `ipmaster.history.db` (SQLite) | schema changes are additive or migrated |
| Exports | `.csv .txt .htm .html .xml .json .db` (SQLite: `DEVICE` and `SHARE` tables), XML results for `/load` | export column names are fixed (`ResultColumn.Header`, tested by `ExportSchemaTests`) and independent of grid captions; timestamps default to the released local form, ISO 8601 with offset is opt-in (Options > View) |
| Keyboard shortcuts, toolbar | stored by stable action id (`file.save-results`; `ActionIds`) since settings schema 2 | ids never change; ids from earlier versions (menu text, tooltips) migrate automatically (D-128) |
| Packages | `IPMaster-<version>-win-<arch>-portable.exe`, `…-win-<arch>-setup.msi`, `…-<linux|osx>-<arch>.tar.gz`, `SHA256SUMS.txt` (D-142; up to 0.10: zips and `…-setup-framework-dependent.msi`) | names stable from 0.11; the MSI upgrades in place, including from 0.10 |
