# Data formats

Display formats follow the user's locale where it helps reading; machine-readable formats are invariant and documented.
Existing export schemas are contracts ([COMPATIBILITY.md](../../COMPATIBILITY.md)).

| ID | Requirement | Source | Pri. | Acceptance | Verification |
|---|---|---|---|---|---|
| IPM-DATA-001 | Machine-readable times are ISO 8601 / RFC 3339 with offset (.NET round-trip format `"O"`), invariant culture | ISO 8601, RFC 3339 | P1 | JSON/XML fields, history, reports | Auto (`TimestampFormatTests`). Result columns default to the released local `yyyy-MM-dd HH:mm:ss` (exported as shown); Options > View > "ISO 8601 timestamps with UTC offset" switches results and CSV/TXT/HTML exports to RFC 3339 with each value's stored offset (D-130). WMI date strings without a known zone keep no offset. |
| IPM-DATA-002 | IPv6 text is RFC 5952 canonical (lowercase, `::` compression); input accepts any valid form | RFC 5952 | P1 | parser and display tests | Auto |
| IPM-DATA-003 | Rates use SI bit units with lowercase k: bit/s, kbit/s, Mbit/s, Gbit/s | SI, IEC 80000-13 | P1 | iPerf, interface monitor | Auto (`IperfParserTests`) |
| IPM-DATA-004 | Sizes are SI (kB, MB, GB = 10^n) or IEC (KiB, MiB, GiB = 2^10n), labelled correctly, never mixed | IEC 80000-13 | P1 | Download Calculator, iPerf | Auto (calculator tests) |
| IPM-DATA-005 | JSON is RFC 8259, UTF-8 without BOM | RFC 8259 | P1 | `System.Text.Json` output | Auto |
| IPM-DATA-006 | CSV follows RFC 4180 quoting; formula-like cells can be protected (`CsvProtectFormulas`); the encoding is selectable (UTF-8, UTF-8 with BOM for Excel, UTF-16) | RFC 4180, OWASP CSV injection | P1 | export tests | Auto |
| IPM-DATA-007 | MAC addresses display in the chosen format (default `AA-BB-CC-DD-EE-FF`; colons, dots and others selectable) and parse from any of them | IEEE 802 | P2 | `MacFormat` | Auto |
| IPM-DATA-008 | "No data" stays distinct from zero and empty (`Observation<T>` states; "—" or "N/A" with the reason) | project | P1 | typed states | Auto + Review |
| IPM-DATA-009 | Locale-aware display (numbers, dates) does not leak into exports or CLI results | project | P1 | invariant culture in writers | Auto |
| IPM-DATA-010 | Language tags, when used, are BCP 47 | BCP 47 | P3 | — | Review |
| IPM-DATA-011 | Export column names are a contract, separate from grid captions: `ResultColumn.Header` is the export name, `DisplayHeader` the caption | project | P1 | the 33 released names in order, in every format | Auto: `ExportSchemaTests` |

Display examples: `192.168.1.1`, `192.168.1.0/24`, `2001:db8::1`, `AA-BB-CC-DD-EE-FF`, `10 ms`, `1.5 s`, `100 Mbit/s`,
`512 MiB`, `10 GB`, `0.5 %`.
