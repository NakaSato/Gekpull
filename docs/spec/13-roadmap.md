# 13 · Roadmap

## 1. Done

| Phase | Release | Content |
|-------|---------|---------|
| — | 0.1–0.3 | Connections tree and document tabs; polls; RTU/ASCII/TCP/RTU over TCP/UDP; register inspector; toolbar and format bar; workspace and CSV; simulator in the workspace; writes from the poll table; bus scanner; JavaScript scripts; MCP server; in-app updates |
| 1 | next (branch `spec-features`) | Modbus UDP; Converter (value ⇄ registers, CRC/LRC/sum/XOR); PLC address mode; register groups, comments and colours |
| 2 | next | 19 data formats (8-bit, BCD, Float16, Unix time, strings, 64-bit); charts across polls and connections |
| 3 | next (uncommitted) | FC08, 11, 17, 22, 23, 43/14 in the master (Device Functions), the simulator (its own slave engine) and the analyzer; simulator identity; MCP `read_device_info`; script device functions |

## 2. Planned

### Phase 3b: protocol completion (small)

- FC07 Read Exception Status, FC24 Read FIFO Queue, FC20/21 File Record: master, simulator, decoder.
- Master broadcast: writes to slave 0 without waiting, with a turnaround delay; reads to 0 refused.
- Scanner probing by FC43/14 or FC17, showing each device's identity.
- Per-connection read-only mode (W-8).
- Field builders in Send Packet for the phase-3 codes; `modbus.diagnostics()` in scripts.
- MCP `sim_set_identity`, `sim_get_counters`.
- Master timing: minimum wire-time warning (MT-1), inter-frame delay (MT-2), response-time statistics (MT-5).

### Phase 4: simulator and data

- Simulator transports: ASCII, UDP, RTU over TCP, RTU over UDP.
- Several simulator networks running at once.
- Excel (.xlsx) import/export of register maps, for simulator slaves and poll settings.
- Comments and colours on simulator registers; coil and discrete-input bit grid.
- Script-driven simulator values; scripts on timers and poll events.
- Fault injection: delays, forced exceptions, dropped requests, corrupt CRC.
- More formats: Int48/UInt48, Mod10 formats, IP/MAC display.
- Graph: second Y axis, cursors, PNG/CSV export.
- Write audit log; window layout in the workspace; accessibility pass.
- RS-485 direction control by RTS (MT-4).

### Phase 5: monitoring

Specified in [14](14-serial-monitoring.md):
- Capture: bus tap, two-port tap, serial pass-through through a virtual pair, TCP pass-through (CAP-1 to CAP-4).
- Content-based RTU/ASCII framing with resync; approximate-timing labels and a latency hint.
- Views: Modbus, hex dump, terminal, control lines, statistics.
- Filters (direction, slave, function, problems) and saved presets; search.
- Capture files, continuous logging with rotation, CSV/TXT/HTML/PCAP export, compare, guarded replay.
- Troubleshooting assistant; baud/format auto-detect.

### Phase 6: security and distribution

- Modbus/TCP Security: TLS master and simulator, certificates, roles, test-certificate generator (SEC-1 to SEC-8).
- Optional MCP bearer token.
- Code signing (Windows) and notarization (macOS).

## 3. Open decisions

| # | Question | Options | Recommendation |
|---|----------|---------|----------------|
| A | Scripting language | keep JavaScript (Jint) / add C# (Roslyn) | Keep JavaScript: it can be stopped safely, it's small, and it already exists |
| B | "28 formats" | count format × byte order (done) / add the remaining named variants | Done as 19 formats × 4 byte orders; add the Mod10/48-bit/IP variants in phase 4 |
| C | Ethernet monitoring | TCP proxy / packet capture (pcap, needs drivers and admin rights) | TCP proxy first; pcap only if users need to watch traffic they can't route through Gekpull |
| D | TLS certificate storage | files only / files + OS certificate store | Files plus the OS store on Windows and macOS, keys never in the workspace |
| E | Order of phases 4–6 | as listed / security first | As listed, unless a user needs Modbus/TCP Security sooner |
| F | Monitoring before simulator work | phase 4 then 5 / swap them | As listed. Swap if passive monitoring is the main reason users choose Gekpull; [15](15-competitive-landscape.md) shows it's where competitors are strongest |

## 4. Not planned

| Item | Reason |
|------|--------|
| MCP tools that write to devices or run scripts | Safety policy W-5 |
| FC12 Get Comm Event Log, FC43/13 CANopen | Rarely implemented by devices; Send Packet covers them |
| Modbus Plus | Proprietary physical layer; needs special hardware |
| Kernel-driver port hooking (attach to a COM port held by another program, no restart) | Windows-only, needs signed drivers and admin rights, can destabilise the host; serial pass-through covers the need ([14](14-serial-monitoring.md) CAP-5) |
| Formal IEC 61158 / 61784 conformance certification | Out of scope for a desktop tool; the conformance tables in [01](01-standards-and-conformance.md) state what is implemented |
