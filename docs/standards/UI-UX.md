# UI and UX standard

IPMaster is a tool for system administrators and network engineers: dense, fast and exact. Priorities, in order:
performance, reliability, technical accuracy, information density, usability, consistency, security, accessibility,
cross-platform behaviour, maintainability. Visual tokens are in [DESIGN-SYSTEM.md](DESIGN-SYSTEM.md); text rules in
[UX-WRITING.md](UX-WRITING.md).

## Tool window anatomy

1. Window title: the tool's feature name ("SMTP Client Tester").
2. Configuration: labelled inputs (`Form.Add`, `ToolKit.Text/Number/Combo`).
3. Primary actions in one row, the main action first; destructive or system-changing actions last and confirmed.
4. Results: a data grid or report area that takes the remaining space.
5. Status line: progress, counts and the last outcome (`ToolKit.StatusLine`, `ToolRunner`).

`ToolKit.Layout(inputs, actions, main, status)` builds this; a tool that does not fit it documents why.

## Requirements

| ID | Requirement | Source | Pri. | Acceptance | Verification | Exceptions |
|---|---|---|---|---|---|---|
| IPM-UI-010 | Tools follow the anatomy above and reuse the shared helpers; no tool re-implements a helper | ISO 9241-110 (conformity with expectations) | P2 | review of new windows | Review | diagram-heavy tools |
| IPM-UI-011 | Long operations show progress, can be cancelled, and report completion, cancellation or failure | ISO 9241-110 (controllability) | P1 | `ToolRunner` with Cancel; status text after the run | Auto (tool tests) + Review | operations the OS cannot cancel (licensing service, DISM): "stopped waiting" message |
| IPM-UI-012 | System-changing actions (KMS, WinGet, DISM, Wake-on-LAN, remote shutdown, adapter addresses) show the target and change first, need confirmation, and verify the result | ISO 9241-110 (error tolerance), STRIDE | P1 | confirmation dialog with preview; result read back | Auto (feature tests) | none |
| IPM-UI-013 | Windows are resizable with a minimum size; layouts reflow, grids scroll | Windows guidelines | P1 | minimum size test | Auto | fixed-size message dialogs |
| IPM-UI-014 | Full keyboard operation: logical tab order, default and cancel buttons, access keys in menus | WCAG2ICT 2.1.1 | P1 | default/cancel set in dialogs | Review + Manual | — |
| IPM-UI-015 | Scaling: layouts work at 100–200 % | Windows guidelines | P2 | headless tests render at 100 %; other scales by manual check | Manual | — |
| IPM-UI-016 | Grids sort by value (IP addresses numerically, numbers, timestamps chronologically, natural text), keep "no data" distinct from zero, show full values in tooltips when trimmed, copy selected rows | this standard | P1 | `SmartSort`, `ValueOrder`, `TrimmedTextTips` | Auto (`ResultsViewTests`, sorting tests) | — |
| IPM-UI-017 | Results grids stay responsive at 65,536 rows (virtualised, no per-row UI-thread work) | IPM-PERF | P1 | 65,536-row grid test | Auto | — |
| IPM-UI-018 | No decorative gradients, animations or oversized cards in the desktop app | product principle | P2 | review | Review | the website (separate rules) |
| IPM-UI-019 | Icons: one icon per action, Fluent-style `PathIcon` geometry from `Views/Icons.axaml` (original, project-authored), with an accessible name | IPM-A11Y-001 | P1 | `AccessibleNameTests` | Auto | status symbols in text (✔ ⚠ ✖) always paired with words |
