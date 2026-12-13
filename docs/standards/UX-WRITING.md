# UX writing style guide

Based on the Microsoft Writing Style Guide and simplified technical English principles (ASD-STE100 used as inspiration;
no compliance is claimed). US English for project-authored text. Terms: [TERMINOLOGY.md](TERMINOLOGY.md).

## Rules

| ID | Requirement | Pri. | Acceptance | Verification | Exceptions |
|---|---|---|---|---|---|
| IPM-TEXT-001 | Sentence case for menus, buttons, check boxes, options, tabs, tooltips, table headers and form labels | P1 | no Title Case label | Auto: `UxWritingLintTests` | **E2** feature and product names keep their capitals (Credential Manager, Notification Center, Device Inventory, License Conversion, Remote Registry, NetBIOS, WinRM); window titles are feature names (IPM-TEXT-002); export column names are a contract (IPM-DATA-011); a justified line carries `ux-exception:` |
| IPM-TEXT-002 | Window titles are feature names (title case as a proper name) | P2 | — | Review | — |
| IPM-TEXT-003 | Short labels have no end punctuation; "…" marks an action that opens a dialog | P1 | — | Review | — |
| IPM-TEXT-004 | Messages are complete sentences: problem, then corrective action; the verified cause when known | P1 | "Connection timed out after 5 s. Check the address and the firewall." | Review | protocol replies quoted verbatim |
| IPM-TEXT-005 | No raw exception text as the whole message; an exception message may follow a sentence that says what failed | P2 | "Export failed: <reason>" | Review | diagnostic logs and detail panes |
| IPM-TEXT-006 | No secrets, community strings, tokens or private paths in messages | P1 | redaction tests | Auto (`SecretRedactionTests`) | — |
| IPM-TEXT-007 | No promotional words, exclamation marks or all-caps labels inside the app | P1 | — | Review | — |
| IPM-TEXT-008 | Machine-readable output (CLI results, exports, JSON) is never reworded to match UI text | P1 | contract tests | Auto (CLI tests, `ExportSchemaTests`) | — |
| IPM-TEXT-009 | Persisted settings never depend on display text: shortcuts and toolbar visibility are keyed by stable action ids (IPM-UI-020) | P1 | catalog = registered ids | Auto (`MenuRegistryTests`, `ActionIdMigrationTests`) | — |

## Action vocabulary

| Action | Label |
|---|---|
| Begin an operation / a scan | Start / Start scan |
| End an ongoing operation | Stop |
| Suspend / continue | Pause / Resume |
| Abort a pending action | Cancel |
| Update displayed information | Refresh |
| Empty a field or list | Clear |
| Permanently delete data | Delete |
| Detach an item | Remove |
| Read / write an external file | Import / Export |
| Read / write IPMaster configuration | Load / Save |
| Send one request | Send |
| Copy selected information | Copy |
| Restore default settings | Reset to defaults |
| Show detailed information | Properties / Details |

## Examples

| Avoid | Use |
|---|---|
| START NETWORK SCANNING | Start scan |
| Scan Has Been Completed Successfully! | Scan completed |
| Please Enter The IP Address | IP address |
| Export To CSV File | Export to CSV |
| Mac Address / Ip Address | MAC address / IP address |
| Something went wrong | Name the failure and the next step |
