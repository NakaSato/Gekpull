# Gekpull

A desktop Modbus master / poll tool for Windows, macOS and Linux, with a built-in slave simulator, protocol analyzer, bus scanner and scripting.

![Poll window: connection tree, register table with formats and inspector cards](docs/images/poll.png)

## Download

Get the installer for your platform from the [latest release](https://github.com/NakaSato/Gekpull/releases/latest): Windows (x64, ARM64), macOS (Apple Silicon, Intel) or Linux (x64, ARM64 AppImage). Everything is self-contained; no .NET install is needed.

The builds aren't code-signed yet. On Windows, SmartScreen asks you to click **More info → Run anyway**. On macOS, approve the app under System Settings → Privacy & Security.

## Features

- **Master / poll**: Modbus RTU and ASCII over serial, Modbus TCP, and RTU over TCP/UDP (serial-to-Ethernet gateways). Reads FC01/02/03/04 on a background thread, so the UI never freezes.
- **Several connections, several polls**: a connection tree with status lights, and each poll in its own tab. Polls on one connection take turns on the bus.
- **Register formats**: 16/32/64-bit signed, unsigned and float, hex and binary, byte orders ABCD/CDAB/BADC/DCBA, scale and offset, names, units, alarm limits. Toolbar buttons set the format of the selected rows, and inspector cards show each selected register as signed, unsigned, hex and binary.
- **Write values**: double-click a register, type the value in its own units, check the exact request (FC05/06/15/16) and what the device will read back, then write.
- **Bus scanner**: finds which slave IDs answer on a line, then adds a poll for a device in one click.
- **Slave simulator**: act as one or more slaves over TCP or serial RTU, with value generators (ramp, sine, random, easing curves). Point the master at it to test without hardware.
- **Protocol analyzer**: every Tx/Rx frame is decoded into readable text next to the raw hex, with CRC/LRC/MBAP checks and exception names. **Send Packet** builds any request by hand, including deliberately bad checksums.
- **Real-time graph** of the scaled values.
- **Scripts** in JavaScript: read and write devices, use poll values, drive the simulator. Device writes from scripts need an explicit tick.
- **Workspaces**: save everything (connections, polls, register settings, simulator, scripts) to a `.gekpull.json` file. **CSV logging** per poll.
- **MCP server** for AI clients (see below).

![Real-time graph](docs/images/graph.png)

![Traffic: decoded frames from the master and the simulator](docs/images/traffic.png)

## Try it without hardware

1. Open **Simulator**, keep TCP port 1502 and press **Start**. Unit 1 serves 100 registers; give some a value or a generator.
2. Select the connection in the tree, press **Settings**, choose **Modbus TCP**, host `127.0.0.1`, port `1502`, then **Connect**.
3. The poll table fills. Set formats with the toolbar, open **Graph** and **Traffic**, or double-click a row to write a value back to the simulator.

## Scripts

```js
// read a Float32 (2 registers) from slave 1, address 0, five times
for (let i = 1; i <= 5; i++) {
  const words = modbus.read(1, 0, 2);
  log(`#${i}`, decode(words, 'Float32', 'ABCD'));
  sleep(1000);
}
```

The full API (`modbus.*`, `sim.*`, `value()`, `decode()`, `encode()`, ...) is listed under **API** in the Scripts tab.

## MCP (AI access)

While Gekpull runs, it serves an MCP server at `http://127.0.0.1:5020/mcp` (localhost only; set `GEKPULL_MCP_PORT` to change the port; toggle it under **Tools**). AI clients can read values and traffic, start and stop polling, scan the bus, configure registers and drive the simulator. **No MCP tool writes to a real device.**

For Claude Code:

```sh
claude mcp add --transport http gekpull http://127.0.0.1:5020/mcp
```

## Build from source

Needs the .NET 11 SDK.

```sh
dotnet run                     # run the app
scripts/publish.sh osx-arm64   # build one platform's installer into releases/<rid>/ (or: all)
```

Built with [Avalonia](https://github.com/AvaloniaUI/Avalonia), CommunityToolkit.Mvvm, [NModbus](https://github.com/NModbus/NModbus), [ScottPlot](https://scottplot.net), [Jint](https://github.com/sebastienros/jint), the [MCP C# SDK](https://github.com/modelcontextprotocol/csharp-sdk) and [Velopack](https://velopack.io). See [CLAUDE.md](CLAUDE.md) for the architecture.
