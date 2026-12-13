# Accessibility

Targets: **WCAG 2.2 Level AA** for the website; **WCAG2ICT** interpretation (and EN 301 549 where applicable) for the
desktop app, through the platform accessibility APIs that Avalonia's automation peers expose (UI Automation on Windows,
AT-SPI on Linux, NSAccessibility on macOS). Automated checks do not replace testing with a screen reader; that has not
been done yet (see [docs/QUALITY.md](../QUALITY.md#accessibility)).

| ID | Requirement | Source | Pri. | Acceptance | Verification | Exceptions |
|---|---|---|---|---|---|---|
| IPM-A11Y-001 | Every visible button has an accessible name (text content, `AutomationProperties.Name`, or the tooltip for icon buttons) | WCAG 4.1.2 / WCAG2ICT | P1 | peer name non-empty in every registered window | Auto: `AccessibleNameTests` | none |
| IPM-A11Y-002 | Every input and table (TextBox, ComboBox, NumericUpDown, Slider, ListBox, DataGrid, TreeView) has an accessible name; `Form.Add` names the input from its label, `Ui.Grid` from its columns | WCAG 1.3.1, 4.1.2 | P1 | as above | Auto: `AccessibleNameTests` | none |
| IPM-A11Y-003 | Keyboard operation of every function; every enabled control reachable with Tab and no trap; visible focus (Fluent focus adorners stay enabled) | WCAG 2.1.1, 2.1.2, 2.4.7 | P1 | real Tab and Shift+Tab presses reach every control and wrap in every window | Auto: `KeyboardNavigationTests` + Manual | the IP Calculator defect (D-132) is fixed (D-135); canvas diagrams offer the same data in a table |
| IPM-A11Y-004 | Text contrast ≥ 4.5:1 (3:1 for large text and UI graphics) in Light and Dark | WCAG 1.4.3, 1.4.11 | P1 | token contrast checks | Auto: contrast tests in `UiDesignSystemTests` | — |
| IPM-A11Y-005 | Status is never colour-only | WCAG 1.4.1 | P1 | words or symbols with colour | Review | — |
| IPM-A11Y-006 | Text scales with the OS setting; layouts reflow without clipping at the minimum size | WCAG 1.4.4, 1.4.10 | P2 | IPM-UI-005 at 100 %; other scales manual | Auto + Manual | — |
| IPM-A11Y-007 | Dialogs set default and cancel buttons; validation messages are text next to the field and in the status line | WCAG 3.3.1 | P1 | review | Review | — |
| IPM-A11Y-W01 | Website: semantic landmarks, one h1, skip link, `lang`, alt text, visible focus, reduced-motion support | WCAG 2.2 AA | P1 | `tests/website` Playwright (one h1, `lang`, skip link, keyboard reach and focus outline, reduced motion, overflow 320–1440 px) and Lighthouse accessibility 100 | Auto (CI Website job) | — |
| IPM-A11Y-W02 | Website contrast ≥ 4.5:1 for text in the Light and Dark themes (tokens in `styles.css`) | WCAG 1.4.3 | P1 | computed token ratios; Lighthouse colour-contrast in light and dark | Auto (CI Website job) | — |
| IPM-A11Y-W03 | Website gallery filters are toggle buttons (`aria-pressed`) and announce the visible count once | WCAG 4.1.3 | P2 | `site.js`; Playwright gallery test | Auto | — |
| IPM-A11Y-W04 | Website themes: Light, Dark and System (default, `prefers-color-scheme`) from one token set; the switch has an accessible name with the current theme | WCAG 1.4.3, 4.1.2 | P2 | Playwright theme test | Auto | — |
