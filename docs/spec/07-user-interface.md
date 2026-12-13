# 07 · User interface

> **Planned redesign:** the look, the tokens and the new window layouts (Easy, Monitor, Split) and Inspector are specified in [16](16-design-system.md).

## 1. Window layout

```text
┌ Menu (macOS: system menu bar; Windows/Linux: in-window) ─────────────────────────────┐
├ Toolbar: Connection · Poll · Connect · Disconnect · Settings · Remove │ Traffic · Graph ·
│          Simulator · Scan · Scripts · Converter · Device · Send Packet                │
├ Format bar: Signed · Unsigned · Hex · Binary · Long · Float · Double · [byte order] · PLC addr
├──────────────┬──────────────────────────────────────────────────────────────────────┤
│ Connections  │ Document tabs: Poll 1 · Poll 2 · Graph · Traffic · Slave Simulator · … │
│ tree         │                                                                        │
│  Conn 1  ●   │   (active document)                                                    │
│   Poll 1 ID1 │                                                                        │
├──────────────┴──────────────────────────────────────────────────────────────────────┤
│ Status bar: version · MCP state                                                       │
└─────────────────────────────────────────────────────────────────────────────────────┘
```

- **Connections tree:** each connection has a status dot, and its polls are listed under it with their slave ID badges.
  Selecting a poll opens its document.
- **Document tabs:** each document keeps its view while other tabs are shown, so graphs and tables survive tab switches.
  A tab can be closed; reopening it brings back the same document.
- **Format bar:** applies to the active poll's selected rows, or to all rows when none are selected.

## 2. Documents

| Document | Opened by | Content |
|----------|-----------|---------|
| Poll | selecting a poll | register table and inspector (§3) |
| Graph | Ctrl+2 | live chart (§4) |
| Traffic | Ctrl+3 | analyzer ([05](05-traffic-analyzer.md)) |
| Slave Simulator | Ctrl+4 | simulator ([04](04-slave-simulator.md)) |
| Bus Scanner | Ctrl+5 | scanner ([03 §5](03-master.md#5-bus-scanner)) |
| Scripts | Ctrl+6 | editor, API reference, output ([08](08-scripting.md)) |
| Converter | Ctrl+7 | value ⇄ registers, checksums ([06 §6](06-data-formats-and-addressing.md#6-converter)) |
| Device Functions | Ctrl+8 | FC08/11/17/22/23/43 ([03 §4](03-master.md#4-device-functions-document)) |
| Bus Monitor | Ctrl+9 | listen-only capture of a serial bus ([14](14-serial-monitoring.md)) |
| Serial Pass-through | | relays an application's serial traffic to a device through a virtual port ([14 §9.2](14-serial-monitoring.md#92-serial-pass-through-cap-3)) |
| TCP Pass-through | | relays an application's Modbus TCP traffic to a device and decodes it ([14 §9.1](14-serial-monitoring.md#91-tcp-pass-through-cap-4)) |

The Send Packet and Write Value windows are dialogs, not documents.

## 3. Poll document

### 3.1 Header

Fields:
- slave ID;
- function;
- start address (typed in the current address mode);
- quantity;
- interval;
- Active toggle.

Also in the header:
- **Group rows:** show rows under their group headers.
- **Log to CSV… / Stop logging.**
- A summary: the request, OK and error counts, the last error.
- A line under the header with the response time (last, min/avg/max) and, on serial lines, a warning when the timeout
  is too short.

### 3.2 Register table

| Column | Content |
|--------|---------|
| Address | protocol or PLC form |
| Name | alias, else "Reg N" |
| Raw | the raw word |
| Value | decoded, scaled, with unit; alarms highlighted |
| Format | the row's format |
| Comment | free text |

Rows:
- Continuation rows (the 2nd–Nth words of a multi-word value) are dimmed and show no value.
- A row's background and text colours come from its settings. An alarm overlays the background.
- Multiple selection is supported (Shift and Ctrl/Cmd). Group headers can't be selected.
- Double-click opens the **Write Value** dialog for writable tables.

### 3.3 Inspector (right panel)

For the selected row:
- **Raw views:** signed, unsigned, hex, binary.
- **Settings:** name, unit, group (autocompletes from existing groups), comment, format, length (strings), byte order,
  scale, offset, decimals, alarm low/high.
- **Colours:** text colour and background, from swatches or typed as `#RRGGBB`.
- **Actions:** "Apply format to all rows", **Write value…**.

## 4. Graph

- **Series panel:** one expandable group per poll, with a tick box per register. Ticking plots it. Series from different
  polls and connections can be on one chart.
- Until something is ticked, the first active poll is plotted whole, leaving out non-numeric rows.
- Each series keeps its colour (a 20-colour palette).
- **Time window:** 10, 30, 60 or 300 s.
- **Controls:** **Fit all** rescales the Y axis to the data; **Clear** drops the history but keeps the series; **Untick all**.
- **Plotted values:** engineering values, using each register's current settings.
- **Right Y axis:** the **R** toggle next to a ticked series draws it against a second axis on the right ("Value (R)"),
  for a value on a very different scale (e.g. a pulse counter beside a temperature). Each axis fits its own series.
- **Cursors:** with **Cursors** on, a click on the plot (not a drag, which pans) places cursor A, the next click B, then A
  again. Turning cursors on stops **Follow live data**, so the cursors stay in view. A readout under the plot shows the
  A/B times, Δt, and each plotted series' value at A, at B and B − A. A value at a cursor is the series' last sample at
  or before that time (a register holds its value between reads). **Clear** and **Clear cursors** remove them.
- **Export ▾:** **Image (PNG)** saves the plot at its on-screen size with a legend (the series panel isn't in the
  picture); **Data (CSV)** saves the plotted history: `Time` (local, ms), `Seconds` since the first sample, then one
  column per series, one row per sample time, empty where a series has no sample at that time.
- **Saved in the workspace:** the ticked series, by connection name, poll name and address, and whether each is on
  the right axis (`rightAxis`, optional). Cursors and the history are not saved.

## 5. Menus and shortcuts

Ctrl means Cmd on macOS.

| Menu | Item | Shortcut |
|------|------|----------|
| File | New Connection | Ctrl+N |
| | New Poll | Ctrl+T |
| | New Workspace | Ctrl+Shift+N |
| | Open Workspace… | Ctrl+O |
| | Save Workspace / Save As… | Ctrl+S / Ctrl+Shift+S |
| | Exit | Ctrl+Q |
| Connection | Connect / Disconnect | F5 / Shift+F5 |
| | Connection Settings… | Ctrl+, |
| | Remove Selected | |
| View | Graph · Traffic · Slave Simulator | Ctrl+2 · Ctrl+3 · Ctrl+4 |
| | Next Tab · Previous Tab · Close Tab | Ctrl+Tab · Ctrl+Shift+Tab · Ctrl+W |
| | PLC Addresses (40001) | |
| | Clear Graph · Clear Traffic Log | |
| Tools | Send Packet… | Ctrl+P |
| | Bus Scanner · Scripts · Converter and Checksum · Device Functions · Bus Monitor | Ctrl+5 · Ctrl+6 · Ctrl+7 · Ctrl+8 · Ctrl+9 |
| | TCP Pass-through · Serial Pass-through | |
| | Log Device Writes to File… · Stop Logging Device Writes | |
| | MCP Server (AI access) | |
| | Check for Updates… | |

**Rule:** only add menu items for features that work.

## 6. General UI requirements

| # | Requirement |
|---|-------------|
| UI-1 | The UI thread never waits on device I/O. All I/O runs on connection loops or the simulator's tasks. |
| UI-2 | Every device write shows the exact request first, and runs only on an explicit button press. |
| UI-3 | Invalid input shows a validation message next to the field and changes nothing. |
| UI-4 | Long lists (Traffic, script output) are capped and add items in batches. |
| UI-5 | Light and dark themes follow the OS (Fluent 2 theme). |
| UI-6 | Every control is reachable by keyboard; tooltips explain non-obvious fields. See §7. |
| UI-7 | All bindings are compiled (`x:DataType`). |

## 7. Accessibility

| # | Requirement |
|---|-------------|
| A11Y-1 | Every input, toggle and icon button has a screen-reader name: the visible label next to it (`AutomationProperties.Name`), or the tooltip for icon buttons ("Refresh port list", "Close Poll 1"). Fields whose label changes with the function (Send Packet's address and quantity, the generator's duration) take the same changing label. |
| A11Y-2 | List rows, tree items, tabs and picker entries read as text, never as a type name: a poll row reads "Tank level, 230.5", a continuation row "Register 1, part of the value before it", a connection "Conn 1, TCP 127.0.0.1:502, Connected", a poll "Poll 1, poll on Conn 1, slave 1, error", a scanner row "Slave 3, Response, …", a Traffic line its time, kind, bytes and note. |
| A11Y-3 | Status shown by colour alone (the tree's health dots and badges) is also in the item's spoken name (connection status; poll "paused", "warning", "error"). |
| A11Y-4 | Keyboard: Tab moves through the fields in reading order; Enter on a poll row opens Write Value, like a double-click; Enter in a simulator value cell commits it; Ctrl+Tab / Ctrl+Shift+Tab switch tabs and Ctrl+W closes the active one. Focus is shown by the Fluent theme's focus ring. |
| A11Y-5 | Secondary text (hints, timestamps, the version) is drawn at 70 % opacity or more, so it keeps enough contrast in light and dark themes; continuation rows in register tables at 65 %. |
| A11Y-6 | `AccessibilityTests` opens the main window with every document and the dialogs, and fails on any reachable control without a name or any row or tab that reads as a type name. New views are covered as soon as they are opened there. |
