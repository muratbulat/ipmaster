# Standards register

The external references IPMaster's engineering rules are based on, and how each one applies. IPMaster is **not certified**
against any of them and claims no formal conformance; where a rule is met, the evidence is in
[docs/audit/COMPLIANCE-MATRIX.md](../audit/COMPLIANCE-MATRIX.md).

Kinds: **Formal** (a published standard), **Guidance** (an informative guideline or framework), **Platform** (a vendor
convention), **Project** (an IPMaster policy). Editions are those known on 2026-12-13; re-check an edition before
quoting it externally.

| Area | Reference | Kind | How IPMaster uses it | Rules |
|---|---|---|---|---|
| Product quality | ISO/IEC 25010:2023 | Formal | quality characteristics used to group requirements (performance efficiency, reliability, security, usability, compatibility, maintainability) | all |
| Quality in use | ISO/IEC 25019:2023 | Formal | informs usability and freedom-from-risk goals; not measured | UI |
| Life cycle | ISO/IEC/IEEE 12207:2017 | Formal | process vocabulary only | REL |
| Testing | ISO/IEC/IEEE 29119 | Formal | test levels and documentation terms | TEST |
| Architecture | ISO/IEC/IEEE 42010:2022 | Formal | `docs/ARCHITECTURE.md` describes views and boundaries | ENG |
| User documentation | ISO/IEC/IEEE 26514:2022 | Formal | structure of user docs | DOC |
| Interaction | ISO 9241-110:2020, ISO 9241-210:2019 | Formal | interaction principles (suitability, self-descriptiveness, error tolerance) | UI |
| Desktop design | Microsoft Windows app design guidelines, Fluent | Platform | layout, spacing, controls, focus | UI |
| Avalonia | docs.avaloniaui.net | Platform | controls, styling, automation peers | UI, A11Y |
| Apple HIG, Linux desktop conventions | | Platform | macOS/Linux behaviour where applicable | UI |
| Usability heuristics | Nielsen's 10 heuristics | Guidance | UI audit checklist | UI |
| Web accessibility | WCAG 2.2 Level AA | Formal (W3C Rec.) | target for the website | A11Y |
| Desktop accessibility | WCAG2ICT (W3C Note), EN 301 549 | Guidance / Formal | target interpretation for the desktop app | A11Y |
| Writing | Microsoft Writing Style Guide; ASD-STE100 principles | Guidance | UI text; STE used only as inspiration, no compliance claimed | TEXT |
| Secure development | NIST SP 800-218 SSDF v1.1 | Guidance | practice groups PO/PS/PW/RV mapped in SECURITY.md | SEC |
| App security | OWASP guidance, OWASP Thick Client ASVS (draft maturity) | Guidance | threat checklist | SEC |
| Weaknesses | MITRE CWE | Guidance | finding classification | SEC |
| Threat modelling | STRIDE | Guidance | administrative features | SEC |
| Supply chain | SLSA v1.x, OpenSSF Scorecard | Guidance | provenance attestations, pinned actions | REL, SEC |
| SBOM | CycloneDX (1.7 output), SPDX licence identifiers | Formal (ECMA-424) / Formal (ISO/IEC 5962) | release SBOM; `GPL-3.0-only` identifier | REL |
| Versioning | Semantic Versioning 2.0.0 | Guidance | release numbers | REL |
| Commits | Conventional Commits 1.0.0 | Guidance | commit subjects | REL |
| Changelog | Keep a Changelog 1.1.0 | Guidance | `CHANGELOG.md` | REL |
| Documentation | Diátaxis | Guidance | tutorials / how-to / reference / explanation split | DOC |
| Markdown | CommonMark, GitHub Flavored Markdown | Formal / Platform | all docs | DOC |
| Licence | GNU GPL v3; SPDX `GPL-3.0-only` | Formal | `LICENSE`, notices, `SOURCE.txt` | REL |
| Network protocols | IETF RFCs, IEEE 802 | Formal | see NETWORK-PROTOCOLS.md | NET |
| Data formats | ISO 8601, RFC 3339, RFC 5952, RFC 8259, RFC 4180, BCP 47, SI, IEC 80000-13 | Formal | see DATA-FORMATS.md | DATA |
| Project policy | CLAUDE.md, AGENTS.md, `docs/internal/` decisions | Project | binding for contributors and agents | all |

## Requirement documents

| Prefix | Document |
|---|---|
| IPM-ENG | [ENGINEERING.md](ENGINEERING.md) |
| IPM-UI | [UI-UX.md](UI-UX.md), [DESIGN-SYSTEM.md](DESIGN-SYSTEM.md) |
| IPM-TEXT | [UX-WRITING.md](UX-WRITING.md), [TERMINOLOGY.md](TERMINOLOGY.md) |
| IPM-A11Y | [ACCESSIBILITY.md](ACCESSIBILITY.md) |
| IPM-NET | [NETWORK-PROTOCOLS.md](NETWORK-PROTOCOLS.md) |
| IPM-DATA | [DATA-FORMATS.md](DATA-FORMATS.md) |
| IPM-SEC | [SECURITY.md](SECURITY.md) |
| IPM-PERF | [PERFORMANCE.md](PERFORMANCE.md) |
| IPM-TEST | [TESTING.md](TESTING.md) |
| IPM-REL | [RELEASE.md](RELEASE.md) |

Every requirement row has: ID, requirement, source, priority (P1 must, P2 should, P3 may), acceptance criteria,
verification method (Auto = automated test or CI gate, Review = code or document review, Manual = needs a person or
assistive technology), and the exception policy. Exceptions carry an ID such as `IPM-TEXT-001-E1` and a rationale.
