# Design system

The desktop UI's visual tokens and shared building blocks. Source of truth: `src/IPMaster.Desktop/Styling/`
(`Tokens.axaml`, `Controls.axaml`, `Theme.cs`) and the helpers `Ui`, `ToolKit`, `Form` in `src/IPMaster.Desktop/Views/`.
Avalonia 12 with the Fluent theme; Light and Dark follow the system or the View menu.

## Tokens

| Group | Tokens (`DynamicResource`) | Use |
|---|---|---|
| Text | `IpmTextPrimary`, `IpmTextSecondary`, `IpmTextDisabled`, `IpmTextOnAccent`, `IpmLink` | all text |
| Surfaces | `IpmResultsSurface`, `IpmSubtleSurface`, `IpmAlternateRow`, `IpmRowHover`, `IpmMatchSurface`, `IpmUserHighlight` | grids, panels, selection aids |
| Borders | `IpmBorder`, `IpmBorderSubtle` | separators, frames |
| Status | `IpmSuccess`, `IpmWarning`, `IpmError`, `IpmInfo` and their `…Surface` | state text and banners, never alone (IPM-UI-006) |
| Device state | `IpmOnline`, `IpmOffline` | scan result markers |
| Tabs | `IpmTabIdle`, `IpmTabHover`, `IpmTabSelected` | tab headers |
| Charts | `IpmChartSurface`, `IpmChartText`, `IpmChartGrid`, `IpmChartGood`, `IpmChartCritical`, `IpmSeries1`–`4` | data visualisation; series in fixed order |
| Diagrams | `IpmBitNetwork`, `IpmBitHost`, `IpmBitReserved`, `IpmNode*` | IP calculator bits, topology nodes |

## Type scale (`Theme.TypeScale`)

Body text is 12 px (Fluent default, `Controls.axaml`); monospaced technical text 12.5 px (`Theme.MonoFontSize`, class
`mono`). Fonts: the platform UI font (Segoe UI on Windows) and Cascadia Mono → Consolas → Menlo for `mono`.

| Step | Size | Use |
|---|---|---|
| `Caption` | 11 | captions under values, chart axes |
| `Small` | 12 | compact technical text |
| `Emphasis` | 13 | monospaced emphasis in a diagram cell |
| `Section` | 15 | section headings inside a tool |
| `Value` | 16 | a key value in a summary tile |
| `Headline` | 20 | a headline result |
| `Display` | 34 | the single live figure of a running measurement |

## Spacing and sizes (`Theme`)

`PageMargin` 12, `SectionGap` 8, `ControlGap` 8, `FormRowGap` 6, `TightGap` 4, `StatusGap` 6. Tool windows: minimum
`ToolMinWidth` 560 × `ToolMinHeight` 380; dialogs `DialogMinWidth` 360 × `DialogMinHeight` 240.

## Text classes (`Controls.axaml`)

`section` (heading), `label`, `hint` (secondary information, always visible), `note` (explanatory, hidden in the compact
UI), `description`, `status`, `result`, `mono`, state classes `success` `warning` `error` `info`; `Border.banner` with a
state class for banners; `Button.tool` for icon buttons.

## Building blocks

| Helper | Purpose |
|---|---|
| `Ui.Row`, `Ui.Layout`, `Ui.Window`, `Ui.Banner`, `Ui.Button`, `Ui.Grid` | rows, window frames, banners, buttons, data grids (names itself from its columns) |
| `ToolKit.Layout(inputs, actions, main, status)` | the standard tool layout: configuration, primary actions, results, status |
| `ToolKit.Text`, `ToolKit.Number`, `ToolKit.Combo`, `ToolKit.CopyButton`, `ToolKit.ExportButton`, `ToolKit.StatusLine` | labelled inputs and actions |
| `Form.Add(label, control)` | label + input rows; the label becomes the input's accessible name |
| `ToolRunner` | busy state, cancellation and status for long operations |
| `MainWindow.ToolEntries` | the Tools menu registry; every tool window is opened from here |

## Requirements

| ID | Requirement | Source | Pri. | Acceptance | Verification | Exceptions |
|---|---|---|---|---|---|---|
| IPM-UI-001 | Colours come from tokens via `DynamicResource`, role classes or `ThemedControl`; no colour literals in views | Fluent, D-098 | P1 | no literal in `Views/` | Auto: `UiColourLintTests` | line comment `theme-exception: <reason>` |
| IPM-UI-002 | Every window renders in Light and Dark at its minimum size | ISO 9241-110 | P1 | window list in `UiDesignSystemTests` | Auto | none |
| IPM-UI-003 | Font sizes come from `Theme.TypeScale` or a `Controls.axaml` class | this document | P1 | no literal size in `Views/` | Auto: `Views_use_the_type_scale_not_literal_font_sizes` | `theme-exception:` |
| IPM-UI-004 | Spacing uses `Theme` constants; tool windows use `ToolKit.Layout` | this document | P2 | review | Review | dense diagram views (IP calculator) |
| IPM-UI-005 | No action is cut off and no button label is clipped at the minimum window size | Windows guidelines | P1 | `AssertNoActionCutOff` | Auto | none |
| IPM-UI-006 | State is never shown by colour alone (text or symbol with it) | WCAG 1.4.1 | P1 | status texts carry words ("✔ Licensed") | Review | charts with a table view |
| IPM-UI-007 | New windows are added to the design-system test list | this document | P1 | `OtherWindows` / `ToolEntries` | Auto (coverage review) | none |
| IPM-UI-020 | Every menu item, tool command and toolbar button declares a stable action id (`v:ActionIdentity.Id`, `ToolEntry.Id`) from `ActionIds`; ids never change; a renamed or moved item keeps its id; settings migrations map any retired id | D-128 | P1 | the command catalog equals `ActionIds.All` | Auto: `MenuRegistryTests`, `ActionIdMigrationTests` | none |
