# 10 · Files: workspace and CSV

## 1. Workspace (`*.gekpull.json`)

A workspace holds everything the user set up:
- connections and polls;
- register display settings;
- the simulator;
- scripts;
- the graph's series;
- the address mode.

It never contains live values from devices, passwords or private keys.

### 1.1 Format

- UTF-8 JSON, indented, camelCase property names, enums as strings, null members left out.
- `version`: currently **1**. A file with a higher version is refused with "Saved by a newer Gekpull".
- **Saving is atomic:** the file is written to `<path>.tmp` first and then moved over the old file, so a failed save
  never damages it.
- **Loading** closes every connection, and the workspace always starts disconnected. A file that fails to parse leaves
  the current workspace untouched and shows the error.
- `Gekpull <file>` on the command line opens a workspace at startup.

### 1.2 Compatibility rules

1. New members are **optional with a default**, so files from older versions still load, and older versions
   ignore what they don't know.
2. `version` is bumped only for changes that older versions can't read correctly. That would be a member renamed,
   removed or given a new meaning.
3. Register settings are stored **only when they differ from the defaults**, including addresses outside the current
   range.

### 1.3 Schema (version 1)

```text
Workspace
  version: int
  connections: WorkspaceConnection[]
  simulator?: WorkspaceSimulator            (the first simulator network; absent in files before 0.3)
  moreSimulators?: WorkspaceSimulator[]     (the other networks; older versions ignore them)
  scripts?: WorkspaceScript[]
  addressMode: Protocol | Plc               (default Protocol)
  chart?: WorkspaceChartSeries[]            (absent = plot the first active poll)
  layout?: WorkspaceLayout                  (absent = keep open tabs and open the first poll, as before)

WorkspaceConnection
  name, kind (RtuSerial|AsciiSerial|Tcp|Udp|RtuOverTcp|RtuOverUdp),
  portName?, baudRate, parity, dataBits, stopBits, host, tcpPort, timeoutMs,
  polls: WorkspacePoll[], interFrameDelayMs (default 0), readOnly (default false)

WorkspacePoll
  name, slaveId, function (Coils|DiscreteInputs|HoldingRegisters|InputRegisters),
  startAddress, count, intervalMs, isActive, registers: WorkspaceRegister[], groupRows (default false)

WorkspaceRegister                           (only non-default settings)
  address, alias?, unit?, format (default UInt16), byteOrder (default ABCD), scale (1), offset (0),
  decimals?, alarmLow?, alarmHigh?, comment?, foreground?, background?, group?, length? (String only)

WorkspaceSimulator
  transport (Tcp|Udp|RtuOverTcp|RtuOverUdp|Rtu|Ascii), bindAddress, tcpPort, portName?, baudRate, parity,
  dataBits, stopBits, running, slaves: WorkspaceSimSlave[], name? (absent = "Slave Simulator")

WorkspaceSimSlave
  unitId, registerCount, holding: WorkspaceSimRegister[], input: WorkspaceSimRegister[],
  coils?: int[] (addresses that are on), discreteInputs?: int[], identity?: SlaveIdentity,
  faults?: { delayMs, dropEvery, exceptionCode, exceptionFrom?, exceptionTo?, corruptChecksum }

SlaveIdentity
  vendorName, productCode, revision, vendorUrl, productName, modelName, userApplicationName,
  serverId? (null = unit ID), runIndicator, exceptionStatus (default 0)

WorkspaceSimRegister
  address, raw, name?, format, byteOrder, generator?: GeneratorSettings, length?, comment?, foreground?, background?

WorkspaceChartSeries
  connection, poll, address                 (matched by names on load)
  rightAxis?                                (plotted against the right Y axis)

WorkspaceScript
  name, code

WorkspaceLayout
  documents: WorkspaceDocument[]            (open tabs, in order)
  active: int                               (index into documents)
  window?: WorkspaceWindow

WorkspaceDocument
  kind: Poll | Simulator | Graph | Traffic | Scripts | Converter | DeviceFunctions | Scanner
  connection?                               (Poll, DeviceFunctions, Scanner)
  name?                                     (Poll, Simulator)

WorkspaceWindow
  width, height                             (device-independent pixels; the size it has when not maximized)
  x?, y?, maximized (default false)
  treeWidth?                                (the connection tree's width)
```

**Layout on load.** Every open tab is closed, then the saved tabs are opened in order and the saved one is made
active (a poll is also selected in the tree). A tab whose poll or network no longer exists, or whose kind a newer
version added, is skipped; if none is left, the first poll opens. The window takes the saved size, but never more
than the screen it is on; a size under 400 × 300 is ignored; the position is used only if the window's corner lands
on one of the current screens; then it is maximized if it was.

**Not saved, on purpose:**
- **Allow device writes** (scripts);
- live values and counters;
- the Traffic log;
- cursors on the Graph, the selected rows of a table, and scroll positions.

## 2. CSV logging

Each poll can log to a CSV file, started with the poll's **Log to CSV…** button or by MCP `start_csv_log`.

| Rule | Value |
|------|-------|
| Lines | one per successful read |
| Columns | `Time`, then one per value (rows that own a value; continuation rows left out) |
| Column names | `Name (address)`, or `Name [unit] (address)`; the name is the alias, else "Reg N" |
| Time | local time, `yyyy-MM-dd HH:mm:ss.fff` |
| Values | engineering values, invariant culture (`.` decimal point), with the row's decimals or up to 15 significant digits; non-numeric formats as displayed |
| Separator / quoting | comma; fields with commas, quotes or line breaks are quoted |
| Header | written at the start, and again when the columns change (the range or formats changed), so the file reads as consecutive blocks |
| Appending | an existing file is appended to; a new file starts with a UTF-8 BOM (for Excel) |
| Flushing | at most once a second, and when logging stops (a crash loses at most about 1 s) |

## 3. Register maps (Excel .xlsx)

A poll's register settings and a simulated slave's map can be exported to and imported from one-sheet `.xlsx`
files: the **Map ▾** button on a poll and on a simulator slave, or MCP `export_register_map`/`import_register_map`
and `sim_export_excel`/`sim_import_excel`.

| | Poll map | Simulator map |
|--|----------|---------------|
| Columns | Address, Name, Unit, Format, ByteOrder, Length, Scale, Offset, Decimals, AlarmLow, AlarmHigh, Group, Comment, Foreground, Background | Table, Address, Name, Format, ByteOrder, Length, Value, Comment, Foreground, Background |
| Required | Address | Table (Holding, Input, Coil, Discrete; also 4x/3x/0x/1x), Address |
| Export | every row in the poll's range, continuation rows skipped | every holding and input register (continuation rows skipped), and the coils and discrete inputs that are on |
| Import | listed registers get the file's settings (empty cells are defaults); others keep theirs, including registers outside the current range | listed registers get the file's name, format, colours and value; listed bits are switched (no value = on); others are kept, and so are generators |

Rules:
- Row 1 is the header. Columns are found by name, in any order, ignoring case, spaces and `_`; other columns are ignored.
- Addresses are protocol addresses (0-based), whatever the address mode.
- Formats and byte orders use the app's names (`Float32`, `CDAB`); numbers use a dot for decimals; colours are
  `#RRGGBB` or `#AARRGGBB`; simulator values are typed as in the value cell, and out-of-range numbers are clamped.
- Import checks every row first. If any row is invalid, nothing changes and up to 50 problems are listed, each as
  `Row N, Column: problem` (unknown format, a duplicate address, overlapping multi-word values, a value past the
  slave's register count, a bad colour, …).
- The reader takes the first sheet of files saved by Excel, LibreOffice or Numbers (shared and inline strings,
  numbers, booleans, formula results); formatting is ignored. Gekpull writes plain numbers as numbers, everything
  else (hex, leading zeros) as text, with a bold, frozen header row.

## 4. Write audit log (CSV)

Turned on with **Tools > Log Device Writes to File…** (safety W-9). Lines are appended to the chosen file; a new or
empty file gets the header first, so turning the log off and on again keeps one header.

```
Time,Connection,Endpoint,Origin,Slave,Function,Request,Result
2026-12-13T09:30:00.125+07:00,Conn 1,TCP 10.0.0.5:502,Write Value dialog,1,FC06,10: 42,OK
2026-12-13T09:30:04.002+07:00,Conn 1,TCP 10.0.0.5:502,Script 'Mine',1,FC22,16 00 0A 00 F0 00 01,OK
2026-12-13T09:31:10.540+07:00,Conn 1,TCP 10.0.0.5:502,Send Packet,,raw frame,00 01 00 00 00 06 01 06 00 0B 00 07,OK (response 00 01 …)
2026-12-13T09:32:00.001+07:00,Conn 1,TCP 10.0.0.5:502,Write Value dialog,1,FC06,10: 1,This connection is read-only: …
```

- **Time:** local time with its UTC offset, in milliseconds, when the write finished or was refused.
- **Request:** `address: values` for FC05/06/15/16 (a single coil as ON/OFF; at most 16 values, then the count); the
  request PDU in hex for FC08/21/22/23; the whole frame in hex for Send Packet (Slave empty).
- **Result:** `OK`, `OK (broadcast, no response)`, `OK (no response expected)`, `OK (response …)` for raw frames, or
  the error text.
- Cells are CSV-quoted when needed, and text that a spreadsheet would treat as a formula starts with `'`.
- Every line is flushed at once and the file stays readable by other programs. If a line can't be written, the log
  turns itself off and the status bar says why.
- The file chosen is remembered in the app's `settings.json` (in the user's application-data folder, `Gekpull/`), not
  in the workspace, so opening another workspace doesn't stop it.

## 5. Planned file formats

| Format | Use | Phase |
|--------|-----|-------|
| Traffic log `.txt` / `.csv` | Save the analyzer log | 5 |
| Certificates | Paths to PEM/PFX files or OS store references, never key material | 6 |
