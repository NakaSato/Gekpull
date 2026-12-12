# 09 · MCP server

Gekpull hosts a Model Context Protocol server, so that AI clients (Claude Code, Claude Desktop, others) can see and
control the app. Everything the AI does goes through the same view models and commands as the UI, so **the screen
always shows what the AI did**.

## 1. Endpoint

| Property | Value |
|----------|-------|
| Transport | Streamable HTTP (official `ModelContextProtocol.AspNetCore` SDK) |
| URL | `http://127.0.0.1:5020/mcp` |
| Port override | environment variable `GEKPULL_MCP_PORT` |
| Binding | loopback only |
| Origin check | a request with a non-loopback `Origin` header gets 403 (protection against DNS rebinding) |
| On/off | starts with the app; **Tools > MCP Server** toggles it; the status bar shows its state |
| Registration | `.mcp.json` in the repository registers it for Claude Code |

## 2. Tool rules

1. **No MCP tool writes to a real device.** Writing is a user action only. This rule shall not be relaxed.
2. There is no MCP tool that runs scripts (scripts can write to devices).
3. Simulator tools only change the simulator's own memory.
4. Every control action is logged in Traffic as `[MCP] …`.
5. Errors meant for the client are returned as `McpException` with a one-line message.
6. Register names use protocol addresses ("Reg 5") whatever the UI's address mode.
7. Tools without a connection or poll name act on the active poll and its connection.
8. File tools take absolute paths only.

## 3. Master tools

| Tool | Kind | Purpose |
|------|------|---------|
| `get_status` | read | connections, polls, states, counts, last errors |
| `list_serial_ports` | read | the OS serial ports |
| `read_registers` | read | a poll's rows: name, format, value, raw, alarms, group, comment; filter by name |
| `get_traffic` | read | newest Traffic lines (1–2000), optionally errors only |
| `scan_bus` | read | run the bus scanner, return the IDs that answered, with their identity (FC43/14 or FC17) |
| `read_device_info` | read | FC43/14 identification, plus FC17 and FC11 if wanted; shown in Device Functions |
| `start_polling` | control | create or update a connection and poll (any transport/FC01–04), and connect |
| `add_poll` | control | add a poll to a connection |
| `stop_polling` | control | disconnect one or all connections |
| `configure_register` | display | alias, unit, group, comment, format, string length, byte order, scale, offset, decimals, alarms |
| `save_workspace` / `open_workspace` | file | local workspace files |
| `start_csv_log` / `stop_csv_log` | file | CSV logging of a poll |
| `export_register_map` / `import_register_map` | file | a poll's register settings as an Excel sheet (display settings only) |
| `monitor_start` / `monitor_stop` | control | start (with port, serial settings, RTU/ASCII) or stop the Bus Monitor; it only listens, never transmits |
| `monitor_auto_detect` | control | find the bus's baud rate and format by listening with the common settings in turn |
| `get_monitor` | read | the Bus Monitor's state, per-slave statistics and its newest frames (0–500), optionally problems only |

## 4. Simulator tools

Every simulator tool takes an optional `network` argument (a network's name, case ignored); without it, the tool
uses the first network.

| Tool | Purpose |
|------|---------|
| `sim_get_status` | running state, transport, endpoint, slaves, and the names of all networks |
| `sim_add_network` / `sim_remove_network` | add a network (own tab, next free port, unit 1) or stop and remove one; the last one stays |
| `sim_start` / `sim_stop` | start (with transport and settings) or stop the simulator |
| `sim_add_slave` | add a unit with N registers |
| `sim_read_registers` | rows of the simulator table |
| `sim_set_register` | set a value, optionally with format, string length, byte order, name |
| `sim_set_generator` | attach a ramp, sine, random or easing generator (not Script: MCP runs no JavaScript) |
| `sim_set_identity` | FC43/14 objects, FC17 server ID and run indicator, FC07 status byte |
| `sim_export_excel` / `sim_import_excel` | a slave's map as an Excel sheet |
| `sim_set_bits` | switch coils or discrete inputs on or off |
| `sim_set_faults` | response delay, drop 1 in N, forced exception (optionally for an address range), corrupt checksum |
| `sim_get_counters` | identity, FC08/FC11 counters, listen-only flag, files written (read-only) |

## 5. Planned

| Tool | Phase |
|------|-------|
| Optional bearer-token authentication for the MCP endpoint | 6 |

Device writes will never be added to MCP. Neither will FC08 sub-functions that change the device.
