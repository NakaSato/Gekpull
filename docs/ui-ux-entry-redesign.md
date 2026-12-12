# Entry screen (Modbus Poll) — UI/UX redesign

Status: proposal · Scope: the first screen users see, `Views/ModbusPollView.axaml` and the window shell.

## 1. Problems with the current screen

| # | Problem | Effect |
|---|---------|--------|
| P1 | Connection settings (port, baud) and request settings (slave, address, count, interval) are mixed in one wrapping row of text boxes. | Hard to scan, and it wraps unpredictably on narrow windows. |
| P2 | Serial only, fixed 8N1. No parity, stop bits or TCP. | Many meters use 8E1; Serial-to-Ethernet gateways can't be used. |
| P3 | Connection state is only a line of status text. | You can't tell at a glance whether polling is running, stalled or failing. |
| P4 | Addresses are shown 0-based only. | Device manuals often use 1-based numbers or 4xxxx notation, which causes off-by-one mistakes. |
| P5 | The row editor always takes 270 px, even when nothing is selected. | Less room for the table, which is the main content. |
| P6 | Formatting is one row at a time, plus "apply to all". | Setting up 20 float registers out of 60 is tedious. |
| P7 | Invalid input (Count = 0, Slave = 300) only shows in the status text after pressing Start. | Errors are found late. |
| P8 | One poll definition per app. | You can't watch a meter and an inverter side by side (roadmap item 2). |

## 2. Goals

1. **The state is readable in about 1 second**: connected or not, healthy or not, how fast.
2. **Connection and request are separate concepts.** A connection (port/IP) can serve several polls (slave + range).
3. **The table is the hero.** Everything else gets out of its way.
4. **Errors are caught before they happen**: input is validated as you type.
5. **Keyboard-first** for engineers on site: start/stop, jump between fields, edit names inline.

## 3. Proposed layout

```
┌─────────────────────────────────────────────────────────────────────────────────────┐
│ File  Connection  View  Tools  Help                                   (NativeMenu)    │
├───────────────┬─────────────────────────────────────────────────────────────────────┤
│ CONNECTIONS   │ ● Polling · /dev/cu.usbserial-110 · 9600 8E1 · RTU      [■ Stop F5]  │ ← connection bar
│               ├─────────────────────────────────────────────────────────────────────┤
│ ▾ RS485 bus   │ Slave [ 1 ]  FC [03 Holding ▾]  Addr [ 40001 ] Qty [ 20 ]  ⟳ [500] ms │ ← request bar
│   • Meter #1  ├─────────────────────────────────────────────────────────────┬───────┤
│   • Inverter  │ Addr   Name          Raw     Value          Unit  Format    │ ▸ ins │
│ ▸ TCP 10.0.0.5│ 40001  Voltage L1    0x4366  230.50         V     Float32   │ pector│
│               │ 40002  ↳                                                    │ (fold)│
│ [+ Connection]│ 40003  Current L1    0x4120  10.00          A     Float32   │       │
│               │ 40005  kWh Total     …       12 345.6       kWh   UInt32    │       │
│               │ 40007  Status        0x0001  0000 0000 0000 0001    Binary  │       │
├───────────────┴─────────────────────────────────────────────────────────────┴───────┤
│ ● OK 12:03:04.512 · RTT 38 ms · Tx 1 204 · OK 1 198 · Err 6 (Timeout 5, CRC 1) · 2.0 Hz│ ← status bar
└─────────────────────────────────────────────────────────────────────────────────────┘
```

### 3.1 Connections sidebar (new, collapsible, 220 px)
- A tree: **Connection** (serial port or TCP endpoint) → **Poll** (slave ID, function code, range).
- Selecting a poll shows its table. Each poll keeps its own register names and formats (this is the start of multi-window, P8).
- A coloured dot shows each poll's health: green OK, amber with recent errors, red failing, grey stopped.
- `+ Connection` opens the connection dialog (§3.2).

### 3.2 Connection bar + dialog (fixes P1, P2, P3)
- One line: **state dot · endpoint · line settings · protocol · primary action**.
- States: `Disconnected` (grey) → `Connecting…` (spinner) → `Polling` (green, pulses on each response) → `Errors` (amber) → `Failed` (red, with reason and a **Retry** button).
- Line settings are edited in a **dialog**, not inline, since they rarely change after setup:
  - Protocol: RTU · ASCII · TCP · RTU over TCP · RTU over UDP
  - Serial: port (live list, `/dev/cu.*` first on macOS), baud, data bits, parity, stop bits
  - TCP: host, port (default 502)
  - Timeout, retries, delay between polls
  - A **Test** button sends one request and shows the result inline before saving.

### 3.3 Request bar (fixes P4, P7)
- Fields: Slave (1–247), Function (01 Coils, 02 Inputs, 03 Holding, 04 Input regs), Address, Quantity, Interval.
- **Address notation toggle** (a small segmented control): `0-based` · `1-based` · `4xxxx`. It only changes how addresses are shown and typed; what's sent on the wire stays the same. Shown in the table header as well.
- Validation as you type: a red outline plus a tooltip ("Quantity 1–125 for FC03"). Start is disabled while a field is invalid.
- Changing the range while polling applies at the next cycle. There's no need to stop first.

### 3.4 Register table (fixes P5, P6)
- Switch to `DataGrid`, for resizable and sortable columns and row virtualization.
- Columns: Addr · Name · Raw · Value · Unit · Format (Raw and Format can be hidden from the header menu).
- **Inline edit**: double-click Name or Unit, or press F2.
- **Multi-select** (Shift/Cmd-click, drag) + **right-click menu**:
  - Format ▸ UInt16 / Int16 / Hex / Binary / Int32 / UInt32 / Float32 / …
  - Byte order ▸ ABCD / CDAB / BADC / DCBA
  - Scale… · Alarm limits… · Copy value · Copy as CSV
- Continuation rows (the 2nd word of a Float32) are dimmed with a `↳` and can't be selected for editing.
- Alarm rows get a red tint **and** a ⚠ icon in the Value cell, so the alarm doesn't depend on colour alone.
- When a value changes it flashes briefly (150 ms), so live updates are easy to spot.

### 3.5 Inspector (collapsible right panel)
- Collapsed to a 24 px rail by default. It opens when you select a row (and stays open if you pin it).
- It holds the advanced per-row settings: format, byte order, scale/offset, decimals, alarm low/high, description/notes.
- With several rows selected, it edits all of them. Fields with differing values show "— mixed —".

### 3.6 Status bar (fixes P3)
- Last response time, **round-trip time**, Tx / OK / Err counts with the error types broken down, and the actual poll rate in Hz.
- Clicking the error count jumps to the Traffic tab, filtered to errors.

## 4. States

| State | What the user sees |
|-------|--------------------|
| First launch, no ports | Empty table with an illustration: "No serial ports found. Plug in your USB-RS485 adapter, or add a TCP connection." [Refresh] [Add TCP] |
| Configured, stopped | Table shows the last known values, greyed, with "Last update 12:03:04" |
| Polling OK | Green dot pulses once per response; values flash when they change |
| Intermittent errors | Amber dot; the status bar shows the error types; values stay visible but rows that went stale are greyed after 3 missed cycles |
| Fatal (port lost) | Red banner across the table: "Port /dev/cu.usbserial-110 disconnected." [Retry] [Choose port] |

## 5. Keyboard

| Key | Action |
|-----|--------|
| F5 / Shift+F5 | Start / stop polling |
| Ctrl+1..3 | Poll / Graph / Traffic tabs |
| F2 | Rename selected register |
| Ctrl+F | Filter the table by name or address |
| Ctrl+Shift+C | Copy selected rows as CSV |
| Ctrl+, | Connection settings dialog |

## 6. Visual rules

- Fluent2 theme, follows the system light/dark setting. Use theme resources only, with no hard-coded colours except the status palette: OK `#16A34A`, Warn `#D97706`, Error `#E5484D`, Tx `#3B82F6`.
- Monospace (`Cascadia Mono` / `SF Mono` / system fallback) for Raw, Value and hex; Inter for everything else.
- Row height 28 px (compact mode toggle: 22 px). Numbers are right-aligned in Value.
- Values never shift sideways as they update: use fixed-width digits (tabular numbers).

## 7. Implementation plan

| Phase | Work | Depends on |
|-------|------|------------|
| 1 | Status bar redesign, connection state dot, validation as you type, address notation toggle | — |
| 2 | `DataGrid` table, multi-select + context menu, inline rename, value-change flash | `Avalonia.Controls.DataGrid` package |
| 3 | Connection dialog with parity/stop bits + **Test** button; TCP and RTU over TCP transports | Transport abstraction in `ModbusPollingService` |
| 4 | Connections sidebar: several polls, each with its own register map | Workspace model (also needed for saving to .json) |
| 5 | Collapsible inspector, multi-row editing, stale-value greying, empty/fatal states | Phases 1–2 |

## 8. Open questions

1. Should the default address notation be 0-based (protocol) or 1-based/4xxxx (manuals)? This depends on the target devices.
2. Does one connection need to poll several slaves **in parallel**? RS-485 is half-duplex, so polls on the same port must take turns. That needs a per-connection scheduler.
3. Should the sidebar be shown by default, or only once a second poll exists?
