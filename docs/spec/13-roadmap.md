# 13 · Roadmap

## 1. Done

| Phase | Release | Content |
|-------|---------|---------|
| — | 0.1–0.3 | Connections tree and document tabs; polls; RTU/ASCII/TCP/RTU over TCP/UDP; register inspector; toolbar and format bar; workspace and CSV; simulator in the workspace; writes from the poll table; bus scanner; JavaScript scripts; MCP server; in-app updates |
| 1 | next (branch `spec-features`) | Modbus UDP; Converter (value ⇄ registers, CRC/LRC/sum/XOR); PLC address mode; register groups, comments and colours |
| 2 | next | 19 data formats (8-bit, BCD, Float16, Unix time, strings, 64-bit); charts across polls and connections |
| 3 | next | FC08, 11, 17, 22, 23, 43/14 in the master (Device Functions), the simulator (its own slave engine) and the analyzer; simulator identity; MCP `read_device_info`; script device functions |
| 3b | next | FC07, FC20/21, FC24 everywhere; broadcast writes on serial lines; read-only connections; frame gap, timeout warning, response times; scanner identification; Send Packet builders for every supported code; MCP `sim_set_identity`, `sim_get_counters` |
| 4 | next | simulator transports (Modbus UDP, RTU over TCP/UDP, serial ASCII); fault injection per slave; comments and colours on simulator registers; coil and discrete-input grid; Excel register maps for polls and simulator slaves; several simulator networks at once; Int48/UInt48, Mod10, IPv4 and MAC formats (27 in all); graph right axis, cursors and PNG/CSV export; script generators and script event handlers (timers, poll reads); write audit log; window layout (open tabs, window size) in the workspace; accessibility pass (screen-reader names, spoken status, keyboard tab switching and row writes, contrast, a test that checks names); RS-485 direction control by RTS (master and simulator); MCP `sim_set_faults`, `sim_set_bits`, map import/export |

## 2. Planned

### Phase 5: monitoring

Specified in [14](14-serial-monitoring.md). **Done:** the Bus Monitor (bus tap, CAP-1) with content-based framing, per-slave statistics, filters, the two-port tap (CAP-2), control-line indicators (V-4), baud/format auto-detect, capture files, CSV/PCAP export, troubleshooting hints (§7) with the USB latency-timer hint (TM-3), the TCP (CAP-4) and serial (CAP-3) pass-throughs with their capture files and MCP `monitor_start`/`monitor_stop`/`monitor_auto_detect`/`get_monitor`/`passthrough_start`/`passthrough_stop`/`get_passthrough`/`serial_passthrough_start`/`serial_passthrough_stop`/`get_serial_passthrough` (see 14 §9). Still to do:
- Views: hex dump, terminal, control lines; bus utilisation in the statistics.
- Function-code filters and saved presets; search.
- Continuous logging with rotation, TXT/HTML export, compare, guarded replay.
- Troubleshooting assistant.

### Phase 6: security and distribution

- Modbus/TCP Security: TLS master and simulator, certificates, roles, test-certificate generator (SEC-1 to SEC-8).
- Optional MCP bearer token.
- Code signing (Windows) and notarization (macOS).

### Phase 7: design system and layout

Specified in [16](16-design-system.md): theme tokens in `Styles/Tokens.axaml` from `docs/design/tokens.json`; run-state button, state card, toolbar groups, Show as column; the new Inspector; the Easy layout (labelled rail, Ctrl+K, bottom dock) as default; first run; Monitor and Split layouts.

## 3. Open decisions

| # | Question | Options | Recommendation |
|---|----------|---------|----------------|
| A | Scripting language | keep JavaScript (Jint) / add C# (Roslyn) | Keep JavaScript: it can be stopped safely, it's small, and it already exists |
| B | "28 formats" | count format × byte order (done) / add the remaining named variants | Done: 27 formats × 4 byte orders, including Mod10, 48-bit and IP/MAC |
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
