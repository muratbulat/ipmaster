# Security policy

## Supported versions

Security fixes go into the latest release only. IPMaster is pre-1.0; update to the newest version from
<https://github.com/muratbulat/ipmaster/releases/latest>.

## Reporting a vulnerability

Report privately through GitHub: **Security → Report a vulnerability** on
<https://github.com/muratbulat/ipmaster/security/advisories/new>. Do not open a public issue.

Include the affected version, the platform, the steps to reproduce and the impact you expect. Do not include real
credentials or data from a production network. You will get an acknowledgement; a fix and an advisory follow once the
problem is confirmed.

## Verifying a download

- Compare the SHA-256 of a package with `SHA256SUMS.txt` attached to the same release.
- Releases from the release workflow carry signed build provenance (`gh attestation verify <file> -R muratbulat/ipmaster`)
  and a CycloneDX SBOM (`IPMaster-<version>-sbom.cdx.json`). Releases published before this was added do not.
- The binaries are **not code-signed** (no Authenticode or Apple Developer ID certificate is available to the project);
  Windows SmartScreen and macOS Gatekeeper may warn. See [docs/standards/RELEASE.md](docs/standards/RELEASE.md).

## Scope and design

How IPMaster handles credentials, TLS, external processes and administrative actions is described in
[docs/standards/SECURITY.md](docs/standards/SECURITY.md).
