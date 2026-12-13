# Testing standard

xUnit v3 on Microsoft Testing Platform, Avalonia Headless for UI. Mechanics: [docs/DEVELOPMENT.md](../DEVELOPMENT.md).

| ID | Requirement | Pri. | Acceptance | Verification |
|---|---|---|---|---|
| IPM-TEST-001 | Every change adds or updates tests; the full suite passes before merge | P1 | CI `Build and test` on Windows and Ubuntu | Auto |
| IPM-TEST-002 | Network tests use loopback fixtures (`HttpFixture`, DNS/SMTP/syslog fixtures) and fakes; never real infrastructure or real recipients | P1 | review | Review |
| IPM-TEST-003 | Synthetic data only, in tests and tools; public screenshots use the `murat.local` demo data (`WebsiteGalleryTests`) and are reviewed image by image before publishing | P1 | review | Review + Manual |
| IPM-TEST-004 | Every window is in the design-system list and renders in Light and Dark at its minimum size | P1 | `UiDesignSystemTests` | Auto |
| IPM-TEST-005 | Accessibility gates: accessible names, contrast | P1 | `AccessibleNameTests`, contrast tests | Auto |
| IPM-TEST-006 | Contract tests for CLI switches, exit codes, stdout/stderr and export formats | P1 | CLI and export tests | Auto |
| IPM-TEST-007 | Settings and history files from earlier versions load (configuration and database compatibility) | P1 | settings round-trip tests | Auto |
| IPM-TEST-008 | Tests that start `/live` or listeners cancel them; the suite runs with a hard time cap | P1 | `-longRunning` / timeout | Auto |
| IPM-TEST-009 | A flaky test is fixed or quarantined with a reason, never retried silently | P1 | review | Review |
| IPM-TEST-010 | UI snapshot changes are reviewed visually; snapshots are never regenerated blindly | P1 | `IPMASTER_UI_SNAPSHOTS` review | Manual |
| IPM-TEST-011 | Packaging smoke test: the packaged executable starts and reports its version | P2 | `--cli /version` on a package | Auto: CI `package` (win-x64) and `package-unix` (linux-x64, osx-arm64), command line only |

Resolved (D-131): `PathAnalysisTests.Real_dont_fragment_ping_on_loopback` failed in 14 of 30 local runs because the MTU
probe sent all-zero payloads, which the host intermittently left unanswered; with a patterned payload it passed 30 of 30.
Loopback socket tests can still time out under heavy parallel load on a busy machine; they pass on re-run and in CI.

## Platforms

CI runs the whole suite on Windows, Ubuntu and macOS. UI tests are headless (Avalonia.Headless): they check layout,
names and keyboard behaviour, not a real desktop session. Tests that need one operating system return early elsewhere
and say why in their first line:

| Needs | Tests |
|---|---|
| Windows (WMI, registry, services, performance counters, EDID, SMB shares, `gpresult`, DPAPI, junctions, cscript) | `Phase4Tests.Registry_files_services_wmi_and_performance_on_this_computer`, `Phase4Tests.Os_protected_vault_and_encrypted_export`, `Phase4GapTests.Local_edids_match_wmi_monitor_id`, `Phase2ProbeTests.Share_write_check_cleans_up_its_file`, `GroupPolicyTests.Real_collection_*`, `GroupPolicyTests.Cancellation_stops_collection`, `KmsHelperResultTests.A_request_folder_swapped_for_a_junction_is_refused`, `SecretRedactionTests` (two webhook tests) |
| Windows process behaviour (`cmd`, `.cmd` stubs) | `RemainingReviewTests` (three neighbour-tool tests), `PresentationDefaultsTests.Configured_nmap_is_validated_with_a_version_check` |
| Unix file modes | `SettingsMigrationSafetyTests.Backup_is_never_more_readable_than_the_settings_file_on_unix` |
