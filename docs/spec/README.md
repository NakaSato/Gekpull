# Gekpull specification

Gekpull is a desktop Modbus master (poll tool), slave simulator and protocol analyzer for Windows, macOS and Linux.
This folder is its full specification: what the application does, which Modbus standards it follows, and what is
still planned. Each file covers one area and can be read on its own.

| # | Document | Covers |
|---|----------|--------|
| 01 | [Standards and conformance](01-standards-and-conformance.md) | The Modbus specifications Gekpull follows, function codes, exception codes, PDU limits |
| 02 | [Transports and framing](02-transports-and-framing.md) | RTU, ASCII, TCP, UDP, RTU over TCP/UDP, Modbus/TCP Security, timing |
| 03 | [Master](03-master.md) | Connections, polls, scheduling, writes, device functions, bus scanner, Send Packet |
| 04 | [Slave simulator](04-slave-simulator.md) | Slave engine, transports, data tables, identity, counters, value generators |
| 05 | [Traffic and protocol analyzer](05-traffic-analyzer.md) | Frame capture, checksum checks, decoding, request/response pairing |
| 06 | [Data formats and addressing](06-data-formats-and-addressing.md) | The 27 register formats, byte orders, scaling, protocol vs PLC addresses |
| 07 | [User interface](07-user-interface.md) | Window layout, documents, register table, graph, converter, menus and shortcuts |
| 08 | [Scripting](08-scripting.md) | The JavaScript API, threading, device-write guard |
| 09 | [MCP server](09-mcp-server.md) | The in-app Model Context Protocol server and its tools |
| 10 | [Files: workspace and CSV](10-files-workspace-and-csv.md) | `*.gekpull.json` schema, compatibility rules, CSV logging |
| 11 | [Safety and security](11-safety-and-security.md) | Device-write policy, MCP exposure, Modbus/TCP Security (TLS) |
| 12 | [Quality, build and release](12-quality-build-and-release.md) | Tests, CI, packaging, updates |
| 13 | [Roadmap](13-roadmap.md) | Phases done and planned, open decisions |
| 14 | [Serial line monitoring](14-serial-monitoring.md) | Planned passive monitoring: capture methods, framing, timing, views, filters, sessions, troubleshooting |
| 15 | [Competitive landscape](15-competitive-landscape.md) | Tool categories, Gekpull's position, market lessons turned into requirements |
| 16 | [Design system and window layout](16-design-system.md) | Planned: colour, type and size tokens, components, the Easy/Monitor/Split layouts, the Inspector, ease-of-use rules |

## Conventions used in these documents

- **Status** of each feature or requirement:
  - **Implemented**: in the code today, covered by tests where noted.
  - **Planned (phase N)**: accepted, scheduled in [13-roadmap.md](13-roadmap.md).
  - **Not planned**: deliberately out of scope, with the reason.
- **shall** marks a requirement; **should** marks a recommendation.
- Addresses are **protocol addresses** (0-based) unless written in PLC form (40001).
- Function codes are written `FC03` or `FC43/14` (function 43, MEI type 14). Hex values are written `0x0A`.
- "Master" and "slave" follow the terms of the Modbus serial specification, also known as client and server.

## Product summary

| Area | Summary |
|------|---------|
| Platforms | Windows (x64, arm64), macOS (arm64, x64), Linux (x64, arm64). .NET 11, Avalonia 12. |
| Master transports | RTU and ASCII over serial, Modbus TCP, Modbus UDP, RTU over TCP, RTU over UDP |
| Simulator transports | Modbus TCP, RTU over serial (more planned) |
| Function codes | 01–06, 08, 11, 15, 16, 17, 22, 23, 43/14, plus any code by hand with Send Packet |
| Data formats | 27 formats with 4 byte orders: 8/16/32/48/64-bit integers, BCD, Mod10, Float16/32/64, Unix time, IPv4/MAC, strings |
| Analysis | Live Tx/Rx log with checksum checks and decoded PDUs, for master and simulator |
| Automation | JavaScript scripts (Jint), in-app MCP server for AI clients |
| Files | Workspace (`*.gekpull.json`), CSV logging per poll |

## Source of truth

When this specification and the code disagree, file an issue: either the code has a bug or this document is out
of date. `CLAUDE.md` at the repository root describes the internal architecture for contributors. These documents
describe behaviour and requirements.
