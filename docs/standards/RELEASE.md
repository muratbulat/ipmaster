# Release standard

Releases are built only by `.github/workflows/release.yml` from a pushed `vX.Y.Z` tag that matches
`Directory.Build.props`; the workflow creates a **draft**, a maintainer reviews the assets and publishes it.

| ID | Requirement | Source | Pri. | Acceptance | Verification |
|---|---|---|---|---|---|
| IPM-REL-001 | Semantic Versioning; the tag equals the project version | SemVer 2.0.0 | P1 | workflow check | Auto |
| IPM-REL-002 | Every package and `SHA256SUMS.txt` is attached; portable (self-contained) and framework-dependent archives for win/linux/osx × x64/arm64, Windows MSIs | project | P1 | workflow | Auto |
| IPM-REL-003 | A CycloneDX SBOM of the shipped executable is attached and listed in `SHA256SUMS.txt` | CycloneDX, SSDF PS.3 | P1 | `Generate the SBOM` step | Auto (on tag) |
| IPM-REL-004 | Signed SLSA build provenance for every package (`gh attestation verify <file> -R muratbulat/ipmaster`) | SLSA v1, SSDF PS.2 | P1 | `Attest build provenance` step | Auto (on tag) |
| IPM-REL-005 | Every archive contains `LICENSE` (GPL-3.0-only), `THIRD-PARTY-NOTICES.md` and `SOURCE.txt` (source commit) | GPLv3 §6, SPDX | P1 | workflow check | Auto |
| IPM-REL-006 | The full test suite passes in the release job before packaging | project | P1 | workflow | Auto |
| IPM-REL-007 | `CHANGELOG.md` moves **Unreleased** to the version before tagging; release notes summarise it | Keep a Changelog | P1 | review | Review |
| IPM-REL-008 | Binaries are not claimed as signed unless they are signed and the signature is verified | policy | P1 | — | Review |
| IPM-REL-009 | A published release is never replaced silently; a replacement before publication (draft) deletes all old assets | project | P1 | — | Review |

## Code signing (blocked)

Windows Authenticode and macOS Developer ID signing and notarization need certificates the project does not have.
Until then the binaries are unsigned, `SECURITY.md` says so, and downloads are verified with `SHA256SUMS.txt` and the
build provenance. Options when funding allows: an OV/EV code-signing certificate or Azure Trusted Signing for Windows;
an Apple Developer ID for macOS notarization. No self-signed or deceptive substitute is used.
