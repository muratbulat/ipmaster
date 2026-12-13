# Security standard

Secure-by-default and least privilege for a tool that holds credentials, runs external programs and can change systems.
Practices are mapped to NIST SP 800-218 (SSDF) groups: PO prepare, PS protect software, PW produce well-secured software,
RV respond to vulnerabilities. Weaknesses are classified with MITRE CWE. Reporting: [SECURITY.md](../../SECURITY.md).

| ID | Requirement | SSDF / CWE | Pri. | Acceptance | Verification |
|---|---|---|---|---|---|
| IPM-SEC-001 | Credentials live only in the credential vault (DPAPI or master password, AES-GCM `SecretBox`); never in logs, exports, command echoes or messages | PW.1 / CWE-312, CWE-532 | P1 | redaction and vault tests | Auto (`SecretRedactionTests`, vault tests) |
| IPM-SEC-002 | TLS certificates are validated; a user exception pins one SHA-256 fingerprint; plain-text credentials only to private hosts with explicit consent | PW.5 / CWE-295 | P1 | HTTP/LDAP/SMTP/notification tests | Auto |
| IPM-SEC-003 | SSH host keys are verified against known hosts; a new key needs the user's trust | PW.5 / CWE-322 | P1 | `KnownHostStore` tests | Auto |
| IPM-SEC-004 | External programs start by full path with an argument list (no shell strings); relative PATH entries are ignored | PW.5 / CWE-78, CWE-427 | P1 | `PathLookupSafetyTests`, `LaunchArgumentTests` | Auto |
| IPM-SEC-005 | Downloads (External Tools Manager) are verified by size and SHA-256 pinned in the catalog before saving or running | PW.4 / CWE-494 | P1 | `VerifiedDownloader` tests | Auto |
| IPM-SEC-006 | Dependencies are pinned centrally (`Directory.Packages.props`), workflow actions by commit SHA; vulnerable and deprecated packages are checked in CI and by GitHub Dependabot alerts; updates are made by hand on `dev` (no automatic update branches, D-139) | PO.3, PS.3 / CWE-1104 | P1 | CI "Vulnerable packages" job; Dependabot alerts | Auto |
| IPM-SEC-007 | Administrative actions (KMS, WinGet, DISM, remote shutdown, Wake-on-LAN, adapter addresses) are explicit, previewed, confirmed and verified; elevation is requested per action, never for the whole app | PW.1 / CWE-269 | P1 | feature tests (KMS, WinGet) | Auto + Review |
| IPM-SEC-008 | Licensing operations use only documented Microsoft mechanisms with official GVLKs; no activation bypass | policy | P1 | catalog-only keys (`Kms.ValidateRequest`, `KmsConversion.ValidateEdition`) | Auto |
| IPM-SEC-009 | Device-reported URLs open only as http/https; no file:// or UNC from the network | PW.5 / CWE-601, CWE-73 | P1 | `DeviceUrlSafetyTests` | Auto |
| IPM-SEC-010 | Imports parse untrusted files with bounded sizes; CSV exports can neutralise formulas | PW.5 / CWE-1236, CWE-400 | P1 | import and export tests | Auto |
| IPM-SEC-011 | Temporary files go to per-user folders and are deleted; the elevated KMS helper refuses linked folders | PW.5 / CWE-377, CWE-59 | P1 | `KmsHelperResultTests` | Auto |
| IPM-SEC-012 | No telemetry, no automatic transmission; every outbound request is user-initiated or configured (notifications, geolocation) and documented. One exception, on by default and switchable (Help → Automatically check for updates): in release builds of the GUI, at most one anonymous GET a day to the GitHub latest-release API (version in the User-Agent, cached ETag); nothing is downloaded or installed (D-141) | PO.1 | P1 | review, `UpdateCheckerTests` | Review |
| IPM-SEC-013 | Static analysis (CodeQL) runs on every push; analyzer warnings are errors | PW.7, PW.8 | P1 | CI | Auto |
| IPM-SEC-014 | Releases carry SHA-256 checksums, an SBOM and signed build provenance | PS.2, PS.3 / SLSA | P1 | release workflow | Auto (on tag); configured, not yet run on a release |
| IPM-SEC-016 | Listeners (Syslog Receiver, SMTP mail capture, DHCP server) start only when the user starts them, listen on this computer unless the user confirms another address, and are bounded (message size, connections, storage). The mail capture stores messages and never relays or forwards them; its HTML preview is text only (no script, no remote resource) and attachments are never opened | PW.5 / CWE-400, CWE-441, CWE-79 | P1 | `MailCaptureServerTests`, `MailCaptureLogicTests`, `SmtpTesterWindowTests` | Auto |
| IPM-SEC-015 | Vulnerabilities are reported privately (GitHub advisories) and fixed in the latest release | RV.1–RV.3 | P1 | SECURITY.md; private reporting enabled in the repository settings | Review |

## Threat model summary (STRIDE)

| Threat | Main surfaces | Controls |
|---|---|---|
| Spoofing | rogue devices answering discovery, SSH servers | host-key pinning, certificate validation, credentials only to the responder |
| Tampering | downloaded tools, settings file | pinned hashes, vault-encrypted secrets |
| Repudiation | administrative actions | operation reports (KMS, WinGet logs) |
| Information disclosure | logs, exports, notifications, screenshots | redaction, no secrets in exports, synthetic data in public screenshots |
| Denial of service | malformed replies, huge imports, large scans | bounded parsers, bounded channels, cancellation |
| Elevation of privilege | elevated helpers (KMS, DISM, installers) | per-action UAC, validated requests, catalog-only keys, refuse linked folders |
