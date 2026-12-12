# 08 · Scripting

The Scripts document (Ctrl+6) runs JavaScript to automate tests, read and compute values, and drive the simulator.

## 1. Language decision

| Option | Status |
|--------|--------|
| **JavaScript (Jint, modern ECMAScript)** | Implemented. It runs in-process with no compiler, starts fast and can be stopped between statements. |
| C# scripts (Roslyn) | Not planned unless decision A in [13](13-roadmap.md) changes. Roslyn adds about 30 MB, compiles slowly the first time, and a running C# script can't be stopped safely. |

## 2. Execution model

- Each run gets a **fresh engine** on a background thread. No state carries over between runs.
- Modbus calls are queued on the connection's polling loop and block the script until they are served. The UI
  never blocks.
- App state (polls, simulator) is read on the UI thread.
- **Stop** is immediate: the engine checks cancellation between statements, and `sleep` waits on it.
- Limits:
  - recursion depth 512;
  - output kept to the newest 2000 lines.
- Errors are shown as one line with the script's line number, e.g. `Error: line 2: Cannot read property 'foo' of null`.
- Scripts are named and saved in the workspace. Several can be kept; one runs at a time.

## 3. API

| Call | Returns | Notes |
|------|---------|-------|
| `modbus.read(slave, address, count = 1, { fn: 3, connection })` | `[words]` | fn 1–4; also `readHolding`, `readInput` |
| `modbus.readCoils(slave, address, count)` / `readDiscrete(...)` | `[bool]` | |
| `modbus.write(slave, address, word \| [words], { multiple })` | — | FC06/FC16 · **write** |
| `modbus.writeValue(slave, address, value, format, order)` | — | encodes, then FC16 · **write** |
| `modbus.writeCoil(slave, address, on)` | — | FC05 · **write** |
| `modbus.maskWrite(slave, address, andMask, orMask)` | — | FC22 · **write** |
| `modbus.readWrite(slave, readAddr, readCount, writeAddr, [words])` | `[words]` | FC23 · **write** |
| `modbus.deviceInfo(slave, { code: 2 })` | `{ VendorName, ProductCode, … }` | FC43/14, first page |
| `modbus.serverId(slave)` | `[bytes]` | FC17 |
| `modbus.eventCounter(slave)` | number | FC11 |
| `modbus.exceptionStatus(slave)` | number | FC07 |
| `modbus.readFifo(slave, pointer)` | `[words]` | FC24 |
| `modbus.readFile(slave, file, record, length)` | `[words]` | FC20 |
| `modbus.writeFile(slave, file, record, [words])` | — | FC21 · **write** |
| `modbus.diagnostics(slave, sub, data = 0)` | number | FC08; sub-functions 01/03/04/0A/14 are **writes** |
| `value(poll, address)` / `raw(poll, address)` | number or null | a poll's last engineering / raw value |
| `sim.get(unit, address, count = 1, 'holding' \| 'input')` | `[words]` | simulator store |
| `sim.set(unit, address, value, table)` | — | in the row's format |
| `sim.setRaw(unit, address, [words], table)` | — | |
| `decode([words], format, order)` / `encode(value, format, order)` | value / `[words]` | any of the 19 formats |
| `sleep(ms)`, `log(...)`, `now()` | | `log` prints objects as JSON |

Without `{ connection: 'name' }`, Modbus calls use the active poll's connection, or else the first open one.

## 4. Device-write guard

- Every call marked **write** throws `Device writes are off` unless **Allow device writes** is ticked.
- A connection set to read-only refuses writes even when the box is ticked.
- The box is **never saved**: it starts unticked every session and after loading a workspace.
- Simulator calls (`sim.*`) change only the simulator's memory and need no permission. They use the first simulator network.
- There is deliberately **no MCP tool that runs scripts**, because it would give an AI client a way to write to devices.

## 5. Planned

| Item | Phase |
|------|-------|
| **Script-driven simulator values**: a register's generator can be a JS function `(t, unit, address) => value`, evaluated each tick in a sandboxed engine with no `modbus.*` access | 4 |
| Run a script on a timer, or when a poll updates (`on('poll', name, fn)`) | 4 |
| Write a CSV file from a script, limited to a folder the user picks | 4 |
