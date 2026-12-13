# 16 · Design system and window layout (planned, phase 7)

How Gekpull looks and how its window is laid out: the colour, type and size tokens, the components built from them,
the four window layouts, and the rules that keep the interface easy to use and understand. This replaces the visual
rules of [ui-ux-entry-redesign.md](../ui-ux-entry-redesign.md) §6 and extends [07](07-user-interface.md).

The live reference, with every component rendered in both themes, is the **Gekpull design system** artifact. The token
values below are copied from `docs/design/tokens.json`, which is the source of truth for code.

## 1. Principles

| # | Principle | Requirement |
|---|-----------|-------------|
| DS-1 | **Easy to use and understand** | Plain words first, the Modbus term second ("Holding registers (FC03)", "Decimal (32-bit)" before `Float32`). Every navigation and toolbar button has a visible label; icon-only buttons are for secondary tools and always have a tooltip with the name and shortcut. |
| DS-2 | **State in one glance** | The connection's state is written as a sentence ("Reading Power meter · Device 1 answers in 38 ms"). Colour repeats the words, never replaces them. |
| DS-3 | **The data is the hero** | The register table (or the value tiles in Monitor) is the only zone that grows. Chrome uses `bg-sunken`; content uses `bg-surface`. |
| DS-4 | **Errors say a cause and a next step** | "No answer from device 7. Check the cable, the device ID and the baud rate." with **Try again** and **Find devices**. |
| DS-5 | **One obvious next action** | At most one primary button in view, matching the state: Connect, Try again, Add a poll, Apply to N registers. |
| DS-6 | **Show the basics, hide the rest one click away** | Advanced settings (scaling, alarms, colour, raw views) sit in closed sections with a one-line summary. |
| DS-7 | **Explain Modbus where it appears** | A `?` tip beside holding registers, address style, byte (word) order, in one or two sentences. |
| DS-8 | **Safe by default** | Device writes keep the rules of [11](11-safety-and-security.md) W-1 to W-9. The only button coloured `write-fill` is **Write to device**. Say "Nothing is written to the device" where people may worry. |
| DS-9 | **Theme resources only** | No hard-coded colours in views; every colour, size and radius comes from a token (UI-5). User row swatches are user data, not UI. |
| DS-10 | **Accessible** | Text meets 4.5:1 on the grounds its token names, in both themes; marks, borders and focus rings meet 3:1. Focus is a 2px solid `focus-ring`. Status never relies on colour alone. |

## 2. Tokens

Two themes, `light` (first) and `dark`, follow the OS (UI-5). Token names map to Avalonia resource keys as
`Gk.<Name>` (for example `bg-surface` → `Gk.BgSurface`, a `SolidColorBrush` in a `ThemeDictionaries` entry per theme).

### 2.1 Colour

| Token | Light | Dark | Use |
|-------|-------|------|-----|
| `bg-canvas` | `#f6f7f9` | `#0b1220` | Window background behind panels; the document area's ground. |
| `bg-surface` | `#ffffff` | `#111a2b` | Register table, inspector, dialogs, text-field fill. The ground for ink, ink-muted, ink-faint, accent and the status-*-text colors. |
| `bg-sunken` | `#eef1f4` | `#0e1626` | Chrome: toolbar, connections sidebar, tab strip, status bar. ink, ink-muted and accent read on it. |
| `bg-hover` | `#e6eaef` | `#1a2538` | Hover fill for tree items, toolbar buttons, table rows. |
| `bg-selected` | `#e0f2fe` | `#0c3247` | Selected table row and selected tree item. Text stays ink on it. |
| `bg-alarm` | `#fde4e4` | `#4a1d22` | Register row whose value is outside its alarm limits. Always paired with the alarm icon; ink on it. |
| `border-subtle` | `#e3e7ec` | `#1f2a3c` | Hairlines between table rows and inside cards. Decorative only, not a control boundary. |
| `border-default` | `#cdd3db` | `#2c3a50` | Panel and card outlines, splitter lines, tab strip underline. |
| `border-strong` | `#8a94a3` | `#5b6b82` | Text field, combo box and secondary button outlines (3:1 on bg-surface in both themes). |
| `ink` | `#0f172a` | `#e6edf5` | Primary text and icons on every bg-* surface. |
| `ink-muted` | `#475569` | `#a3b1c2` | Labels above fields, column headers, secondary text in the tree and status bar. Reads on bg-surface, bg-sunken and bg-canvas. |
| `ink-faint` | `#64748b` | `#7f8ea3` | Continuation rows (the 2nd word of a Float32), placeholders, timestamps. On bg-surface only. |
| `accent` | `#0e7490` | `#22d3ee` | Signal cyan, from the app icon. Primary button fill, active tab underline, focus ring, links and the selected-tree marker. As text on bg-surface and bg-sunken. |
| `accent-hover` | `#155e75` | `#67e8f9` | Primary button hover. |
| `on-accent` | `#ffffff` | `#0b1220` | Text and icons on an accent fill. |
| `focus-ring` | `{accent}` | `{accent}` | 2px keyboard focus outline on every control. Solid, at least 3:1 on every surface. |
| `write-fill` | `#b45309` | `#fbbf24` | Fill of the one button that sends a device write ('Write to device', spec 11 W-2). Never used for anything else. |
| `on-write` | `#ffffff` | `#0b1220` | Text on write-fill. |
| `readonly-fill` | `#e0e7ff` | `#1e2a55` | Read-only connection chip ground (spec 11 W-8). ink on it. |
| `brand-navy` | `#1e293b` | `#1e293b` | App icon body top. Cover and marketing; not a UI surface. |
| `brand-deep` | `#0b1220` | `#0b1220` | App icon body bottom and the dark canvas. |
| `brand-sky` | `#38bdf8` | `#38bdf8` | App icon signal start. Marketing and the chart's first series only. |
| `brand-cyan` | `#22d3ee` | `#22d3ee` | App icon signal middle; equals the dark-theme accent. |
| `brand-green` | `#4ade80` | `#4ade80` | App icon signal end and poll-tick dots. |
| `status-ok` | `#16a34a` | `#4ade80` | Status dot and Rx marker: connected and polling OK. A mark, never body text in light (3.3:1 on white). |
| `status-warn` | `#d97706` | `#fbbf24` | Status dot: recent errors, scan exception. A mark, not text in light. |
| `status-error` | `#e5484d` | `#ff6b6f` | Status dot: failing or port lost; error banner icon. A mark, not text in light. |
| `status-idle` | `#6b7280` | `#6b7a90` | Status dot: disconnected or stopped. |
| `status-tx` | `#3b82f6` | `#60a5fa` | Tx marker in Traffic. |
| `status-ok-text` | `#15803d` | `#4ade80` | OK counts, slave-ID badge fill (with on-accent text), 'Polling' label. On bg-surface and bg-sunken. |
| `status-warn-text` | `#b45309` | `#fbbf24` | Warning text such as the serial timeout hint. On bg-surface. |
| `status-error-text` | `#c42b30` | `#ff6b6f` | Error counts, validation messages, exception names in Traffic. On bg-surface. |
| `status-tx-text` | `#1d4ed8` | `#60a5fa` | 'Tx' label text in Traffic. On bg-surface. |
| `swatch-red` | `#e5484d` | `#e5484d` | Row text color option. Picked by the user in the inspector; same in both themes, kept exactly as in RegisterItemViewModel.TextColors. |
| `swatch-orange` | `#ea580c` | `#ea580c` | Row text color option. Picked by the user in the inspector; same in both themes, kept exactly as in RegisterItemViewModel.TextColors. |
| `swatch-yellow` | `#ca8a04` | `#ca8a04` | Row text color option. Picked by the user in the inspector; same in both themes, kept exactly as in RegisterItemViewModel.TextColors. |
| `swatch-green` | `#16a34a` | `#16a34a` | Row text color option. Picked by the user in the inspector; same in both themes, kept exactly as in RegisterItemViewModel.TextColors. |
| `swatch-teal` | `#0d9488` | `#0d9488` | Row text color option. Picked by the user in the inspector; same in both themes, kept exactly as in RegisterItemViewModel.TextColors. |
| `swatch-blue` | `#2563eb` | `#2563eb` | Row text color option. Picked by the user in the inspector; same in both themes, kept exactly as in RegisterItemViewModel.TextColors. |
| `swatch-violet` | `#7c3aed` | `#7c3aed` | Row text color option. Picked by the user in the inspector; same in both themes, kept exactly as in RegisterItemViewModel.TextColors. |
| `swatch-grey` | `#808080` | `#808080` | Row text color option. Picked by the user in the inspector; same in both themes, kept exactly as in RegisterItemViewModel.TextColors. |

Notes:
- `status-ok`, `status-warn`, `status-error` and `status-idle` are the colours of `Views/StatusBrushes.cs`, kept exactly. They are marks (dots, icons, borders). The light-theme green and amber are below 4.5:1 as text, so text in those meanings uses the `*-text` tokens.
- `swatch-*` are exactly `RegisterItemViewModel.TextColors`.
- `brand-*` come from `tools/make-icon.cs`.

### 2.2 Type

Families: **Inter** (`sans`, shipped by Avalonia.Fonts.Inter) and the system mono stack (`mono`: SF Mono, Cascadia Mono,
Menlo, Consolas, DejaVu Sans Mono). Data styles always use tabular figures so values don't shift while they update.

| Style | Family | Size / line | Weight | Use |
|-------|--------|-------------|--------|-----|
| `title` | sans | 18px / 24px | 600 | Dialog titles. |
| `heading` | sans | 15px / 20px | 600 | Panel headings, inspector register name. |
| `body` | sans | 13px / 18px | 400 | Tabs, field values, tree items, buttons. |
| `body-strong` | sans | 13px / 18px | 600 | Connection names in the tree, primary button labels. |
| `small` | sans | 12px / 16px | 400 | Table cells, status bar, field labels. The most used size in the app. |
| `caption` | sans | 11px / 14px | 500 | Toolbar labels under icons, section overlines. |
| `overline` | sans | 11px / 14px | 600 | Uppercase sidebar and column-group headings. |
| `badge` | sans | 10px / 12px | 600 | Slave-ID badges, counters. |
| `data` | mono | 12px / 16px | 400 | Raw, Value and Address cells; always tabular figures. |
| `data-strong` | mono | 12px / 16px | 600 | Decoded value in the inspector card. |
| `data-small` | mono | 11px / 14px | 400 | Traffic hex frames, script output. |
| `readout` | mono | 22px / 28px | 500 | Big live value on the inspector card. |

### 2.3 Spacing, radius, sizes

| Spacing | Value | Use |
|---------|-------|-----|
| `space-0.5` | 2px | Badge vertical padding, icon-to-label gap in toolbar buttons. |
| `space-1` | 4px | Tight gaps: dot to label, field label to field. |
| `space-1.5` | 6px | Tab strip inner padding, separator margin. |
| `space-2` | 8px | Default control padding and gap between toolbar groups. |
| `space-2.5` | 10px | Card inner padding, table cell horizontal padding. |
| `space-3` | 12px | Panel padding, gap between request fields. |
| `space-4` | 16px | Gap between page sections and between inspector cards. |
| `space-6` | 24px | Dialog padding. |

| Radius | Value | Use |
|--------|-------|-----|
| `radius-sm` | 3px | Badges and format chips. |
| `radius-md` | 4px | Buttons, text fields, combo boxes, table, tree selection. |
| `radius-lg` | 6px | Cards, panels, dialogs. |
| `radius-pill` | 12px | Toggle switch track, status pill. |

| Size | Value | Use |
|------|-------|-----|
| `row-height` | 28px | Register table rows (default). |
| `row-height-compact` | 22px | Register table rows in compact mode. |
| `control-height` | 30px | Text fields, combo boxes, buttons. |
| `toolbar-height` | 52px | Main toolbar with icon-over-label buttons. |
| `tab-height` | 34px | Document tab strip. |
| `statusbar-height` | 24px | Bottom status bar. |
| `sidebar-width` | 240px | Connections sidebar, collapsible. |
| `inspector-width` | 280px | Inspector panel; collapses to a 24px rail. |
| `icon-size` | 18px | Toolbar icons; 16px inline. |

Shadows: `shadow-popover` (menus, dropdowns, tooltips) and `shadow-dialog` (modal dialogs) only. Panels use 1px
`border-default`, not shadows.

## 3. Window layouts

All layouts share the title bar, status bar and components, so they are views of one window, chosen under
**View > Layout** or with Ctrl+K.

| Zone | A · Classic (today) | B · Workbench / Easy (default) | C · Monitor | D · Split |
|------|---------------------|--------------------------------|-------------|-----------|
| Document switching | Toolbar buttons | Labelled activity rail, left | Labelled rail | Labelled rail |
| Connections tree | Left, 240 px | Explorer, left of the work area | Hidden (state pills in header) | Explorer |
| Run state | Toolbar Connect / Disconnect | State card in the document header | Header pills | Pane header |
| Request (slave, FC, range, interval) | Fields above the table | A sentence of clickable fields | Group title | Pane header, mono |
| Format and byte order | Window format bar | Per row: **Show as** column; Inspector | Tile menu | Table toolbar, focused pane |
| Inspector | Right, always | Right, 280–300 px, collapses to 24 px | None | Mini inspector in the dock; slide-over |
| Traffic | Separate tab | Bottom dock (Traffic, Graph, Script output) | Rail | Bottom dock, full width |
| Best for | Familiar setup | Setting up and reading registers | Watching values | Comparing two devices |

### 3.1 Easy layout (default)

```text
┌ Title bar 40 px: workspace · safety chips · [ Ctrl K search ] · "2 of 3 connected" ───────────────────────┐
├ Rail 76 ┬ Explorer 240 ┬ Work area ──────────────────────────────────────────────┬ Inspector 280 ─────────┤
│ Read    │ CONNECTIONS  │ Tabs                                                     │ 2  Voltage L2          │
│ Traffic │ ▾ Meter bus ●│ ● Reading Power meter · Device 1 answers in 38 ms [Disc.]│ 229.80 V  ▬▬▬|▬▬       │
│ Graph   │   Power meter│ Read [Holding registers FC03▾] from device [1▾] starting │ ▸ Basics               │
│ Simul.  │   Inverter   │ at address [0], [12] registers, every [0.25 s▾]  (?)     │ ▾ Show as              │
│ Find    │ ▾ RS485 RO  ●│ [Find a register…]            Address style [0 | 40001]  │   ◉ Decimal 32  229.80 │
│ Scripts │   Flow meter │ Address · Name · Value · Unit · Show as ▾ · Raw (hex)    │   ○ … CDAB  −107 617…  │
│ Tools   │ [+ Add conn.]│ … register table (grows) …                               │ ▸ Scaling and alarms   │
│ Send    │              │ Traffic · "6 requests failed: no answer from device 1" ▴ │ [Change value on dev.] │
├─────────┴──────────────┴──────────────────────────────────────────────────────────┴────────────────────────┤
│ Status bar 24 px                                                                                           │
└────────────────────────────────────────────────────────────────────────────────────────────────────────────┘
```

| # | Requirement |
|---|-------------|
| LY-1 | The rail lists document types only (Read, Traffic, Graph, Simulator, Find devices, Scripts, Tools; Send Packet at the bottom), each an icon over a label. The active one has a surface ground; Traffic carries an error count. |
| LY-2 | The title bar shows the workspace name, a chip per read-only connection (W-8), **Logging writes** while the audit log is on (W-9), a command search (Ctrl+K) reaching every menu command, register and connection, and a "n of m connected" pill. |
| LY-3 | The document header is a **state card** (§4) and the request as a sentence of fields; each field keeps the validation of [03 §2](03-master.md#2-polls) and UI-3. |
| LY-4 | Format is chosen per row in the table's **Show as** column or in the Inspector, not from a window-wide format bar. The Classic format bar remains in phase 7 for the selection, as a table-toolbar menu. |
| LY-5 | The bottom dock holds Traffic, Graph and Script output for the active connection; collapsed it shows one line of problems in words. It remembers its height and tab per workspace; Ctrl+J toggles it. |
| LY-6 | The Inspector collapses to a 24 px rail (⇥) and is restored with the same button. |
| LY-7 | A new or empty workspace shows **First run** (§4) instead of an empty table. |
| LY-8 | Layout choice, dock state and Inspector state are saved in the workspace `layout` ([10](10-files-workspace-and-csv.md)). |

### 3.2 Monitor layout

Value tiles grouped by poll: name and address, the live value (28 px mono), a sparkline over the chosen window
(1, 5 or 30 min) with the alarm band, and the limits. Alarm tiles use `bg-alarm` and the alert icon; stale tiles (three
missed cycles or a disconnected line) use `ink-faint` and a dashed line; bit fields show 16 cells. Registers are pinned
from any poll (row menu **Pin to Monitor**, or the Inspector pin); pins are saved in the workspace.

### 3.3 Split layout

Two poll panes side by side, each with a compact header (dot, name, request in mono, response time). The focused pane
has a 2 px accent line; the table toolbar acts on it. The dock is full width with a mini inspector. Below 1100 px the
panes stack.

## 4. Components

Every component has a live preview and guidelines in the design system artifact. Behaviour that already exists is
specified in [07](07-user-interface.md); this table fixes the look and the new behaviour.

| Component | Purpose | Key rules |
|-----------|---------|-----------|
| Button | Text actions | Variants primary, secondary, ghost, danger, **write** (only for Write to device, never the default button). Sentence-case verbs; "…" opens a dialog. |
| ToolbarButton | Toolbar and rail | **Run-state button**: one button that shows what it will do (Connect F5 / Connecting… / Disconnect ⇧F5), replacing two buttons of which one was always disabled. Tool buttons in labelled group trays; pressed = open document; count badges; icon-only only with a tooltip; split buttons for Map ▾ and Export ▾. |
| FormatChips | Segmented choices | Address style, byte order. Pressed = `accent` with `on-accent`. Over seven options: a menu. |
| TextField | Labelled input | Label above; mono for numbers; unit inside on the right; live validation with the allowed range ("1–125 for FC03"). |
| Toggle | Immediate settings | Active, Keep reading, Group, Allow device writes (always starts off, W-4). |
| StatusDot, SlaveBadge | Health marks | Dot always beside words; Timeout in the scanner is a hollow ring. |
| StateCard | Connection state as a sentence | Title says what is happening; the line under it gives the proof or the likely cause; one action that fits. Error state: `status-error` border on `bg-alarm`. |
| Banner | Document-level problem | Error or warning; bold what happened, then what it means, then at most two buttons. |
| ConnectionTree | Explorer | Name, endpoint in mono, health dot, RO chip; selected poll has `bg-selected` and a 3 px accent bar. |
| DocumentTabs | Open documents | Active tab joins the document with a 2 px accent underline. |
| RegisterTable | The hero | 28 px rows (22 compact); mono tabular values right-aligned; continuation rows "↳ part of N" in `ink-faint`; alarm rows `bg-alarm` + alert icon; **Show as** column with plain format names. |
| Inspector | Selected register(s) | See §4.1. |
| TrafficLog | Analyzer lines | Tx `status-tx-text`, Rx `status-ok-text`, CRC verdict right-aligned, error lines on `bg-alarm`. |
| CoilGrid | Simulator bits | 16 per row; on = accent with "1", off = outline with "0". |
| StatusBar | Window footer | Connection, poll, last response, RTT, OK/Err counts, rate; MCP state and Logging writes on the right. |
| WriteValueDialog | Guarded write | Target, exact request, words, frame and read-back value before **Write to device** (W-2). |
| FirstRun | Empty workspace | Three numbered steps (Add a connection, Say what to read, Connect) and **Try with the simulator**. |

### 4.1 Inspector

| # | Requirement |
|---|-------------|
| IN-1 | Header: address badge, name, Pin to Monitor, close. |
| IN-2 | Hero: the value at 30 px mono with its unit; one line with the plain format name, the addresses it uses and its age; a **range bar** showing the alarm limits as the normal band and the value as a mark. In alarm the hero uses `bg-alarm`, the alert icon and "Above the high limit (12.00 A) since 21:41:10". |
| IN-3 | Sections, each with a one-line summary when closed: Basics (name, unit, decimals, group), Show as, Scaling and alarms, Colour and notes, Raw values. Basics and Show as start open; the open set is remembered per workspace. |
| IN-4 | **Show as** lists the likely formats and word orders, each decoded from the register's current words with `RegisterDecoder`, plain name first and the technical name under it. The candidate whose value is plausible (finite, within the alarm range when set) is marked **Looks right**; implausible values are `ink-faint`. "All 27 formats…" opens the full list. |
| IN-5 | Scaling and alarms shows the formula in words and worked with the live value ("1538 × 0.01 + 0 = 15.38 A") as the user types. |
| IN-6 | With several rows selected: a chip per register, fields that differ show *mixed* and keep each value unless edited, and the footer is **Apply to N registers** (primary). |
| IN-7 | With nothing selected: what the inspector is for, how to select (click, Shift-click, Ctrl+A, F2) and one tip. |
| IN-8 | Selecting a continuation row selects its owner. |
| IN-9 | Footer: **Change value on device…** with "You'll see exactly what will be sent before anything is written." Hidden for input registers, discrete inputs (W-6) and read-only connections (W-8). |

## 5. Content rules

- Sentence case for labels, buttons, menus and titles; proper names keep their case (Modbus TCP, RTU, MCP).
- Verbs on buttons; "…" when a dialog opens.
- Function codes as `FC03`, hex as `0x0A`, after the plain term.
- Numbers keep their units and thin-space grouping ("184 327.5 kWh", "38 ms").
- No exclamation marks, apologies or emoji. The fault flyout's ⚠ becomes the alert icon.

## 6. Icons and logo

- Material Design icons (Apache License 2.0), 24×24 path data, the set in `Views/MainWindow.axaml`, drawn at 18 px in the
  toolbar and 14–16 px inline, in `ink` or the colour of their state. One addition: the Material "warning" triangle for
  alarms and banners.
- The app icon comes from `tools/make-icon.cs`; it is never redrawn or recoloured. Beside text the name is set in Inter 600.

## 7. Implementation

| Step | Work | Depends on |
|------|------|------------|
| 7a | `Styles/Tokens.axaml`: the tokens of §2 as theme-dictionary resources, generated from `docs/design/tokens.json`; replace hard-coded colours (`StatusBrushes`, Traffic, swatches) with them | — |
| 7b | Components: run-state button, state card, toolbar groups, Show as column, plain format names (`EnumLabels`) | 7a |
| 7c | Inspector (§4.1), including the Show as candidates and range bar | 7a, `RegisterDecoder` |
| 7d | Easy layout: title bar with Ctrl+K, labelled rail, explorer, bottom dock; layout saved in the workspace | 7b, 7c |
| 7e | First run; Monitor layout (pinned tiles with sparklines); Split layout | 7d |

Tests: an `[AvaloniaFact]` per layout that the window opens, the table grows and nothing overlaps at 1240×760; the
existing accessibility test extended to the rail labels and the Inspector sections; a contrast check of every text
token pair in both themes from `tokens.json`.
