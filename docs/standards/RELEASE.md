# Release standard

## Branches and channels

Two permanent branches: `dev` (all development) and `main` (stable; updated only by a pull request from `dev` after CI
passes). CI runs on both; the website is deployed only from `main`. Both channels share the same source checks, quality
gates (build with warnings as errors, formatting, full test suite) and packaging engine (`scripts/publish.ps1`, Release
configuration), in `scripts/release-common.ps1`:

| | Development | Production |
|---|---|---|
| Script | `scripts/release-dev.ps1` | `scripts/release-main.ps1` |
| Source | committed `dev`, equal to `origin/dev` | committed `main`, equal to `origin/main` |
| Output | `artifacts/dev/packages`, `artifacts/dev/release` | `artifacts/main/packages`, `artifacts/main/release` |
| Contents | every package, `SHA256SUMS.txt`, SBOM | the same |
| Tags and GitHub releases | never; packages stay on the build computer | `-Tag` pushes the stable tag `vX.Y.Z` (CI builds a draft with provenance); `-Publish -AuthorizeRelease vX.Y.Z` publishes it as a stable release |

Versions are stable `X.Y.Z` only; pre-releases are not used. A tag is created only on `main`, and the release workflow
refuses a tag whose commit is not on `main`.

## Requirements

Releases are built only by `.github/workflows/release.yml` from a pushed `vX.Y.Z` tag on `main` that matches
`Directory.Build.props`; the workflow creates a **draft**, a maintainer reviews the assets and publishes it as a stable
release (`release-main.ps1 -Publish`).

| ID | Requirement | Source | Pri. | Acceptance | Verification |
|---|---|---|---|---|---|
| IPM-REL-001 | Semantic Versioning, stable `X.Y.Z` only (no pre-releases); the tag equals the project version and is on `main` | SemVer 2.0.0 | P1 | workflow check; `release-common.ps1` | Auto |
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
