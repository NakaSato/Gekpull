# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

Gekpull is a desktop Modbus master/poll tool (in the spirit of Modbus Poll / QModMaster): Avalonia 12, CommunityToolkit.Mvvm, NModbus (RTU over `System.IO.Ports`), ScottPlot 5. Target: .NET 11, single project `Gekpull.csproj`.

## Commands

```sh
dotnet build                  # keep it at 0 warnings (Avalonia XAML obsoletes show as AVLN5001)
dotnet run                    # launch the app
dotnet run some-test.cs       # file-based script; first line `#:project <path-to>/Gekpull.csproj`
```

- There's no test project. Logic is checked with file-based C# scripts that reference the project (that's how `RegisterDecoder` byte orders were verified: 0x4366 0x8000 = 230.5f in ABCD). Put throwaway scripts in the scratchpad. Scripts kept in the repo go in `tools/`, which is excluded from compilation (`<Compile Remove="tools/**" />`). Otherwise `#:` directives break the build.
- App icon: `cd tools && dotnet run make-icon.cs -- ../Assets/icon && iconutil -c icns ../Assets/icon/AppIcon.iconset -o ../Assets/icon/gekpull.icns`. It's drawn with the SkiaSharp that ships with Avalonia. Only `gekpull.ico` is embedded as an AvaloniaResource; the iconset, `.icns` and PNGs are excluded in the csproj.

## Architecture: how data flows

One `ModbusPollingService` (owned by `MainViewModel`, together with the MCP server host) runs the only polling loop: `Task.Run` → open `SerialPort` → NModbus RTU master → `ReadHoldingRegistersAsync` (FC03) on a `PeriodicTimer`. The serial stream is wrapped in `TrafficStreamResource` (an NModbus `IStreamResource` decorator) to capture raw frames. Rx bytes arrive in several small reads, so they are collected and emitted as one frame on `Flush()` after each transaction.

The service publishes events, and each of the three pages takes them onto the UI thread **in a different way, on purpose**:

| Consumer | Event | How it reaches the UI |
|----------|-------|-------------|
| `ModbusPollViewModel` (Poll tab) | `DataReceived`, `PollFailed`, `Stopped` | `Dispatcher.UIThread.Post` per event |
| `ChartViewModel` + `ChartView` (Graph tab) | `DataReceived` | `ConcurrentQueue`, drained by a 50 ms `DispatcherTimer` in the view |
| `TrafficViewModel` (Traffic tab) | `Traffic` | `ConcurrentQueue`, drained by a 100 ms `DispatcherTimer`, capped at 2000 lines |

All of these events fire on the polling thread, **except `Started`**, which `Start()` raises synchronously on the UI thread. The chart depends on this: on `Started` it rebuilds its series from `ModbusPollViewModel.Registers`.

**Register decoding.** Display settings live on `RegisterItemViewModel`, one per address: alias, unit, `DataFormat`, `ByteOrder`, scale/offset, decimals, alarm limits. A row whose format takes N words (32-bit = 2, 64-bit = 4) owns the next N-1 rows, which show as `IsContinuation`. Two methods walk the rows left to right with this rule and must stay in sync:
- `ModbusPollViewModel.Redecode()` for the table;
- `ModbusPollViewModel.ComputeEngineering()` for the chart, which plots scaled values with the current settings.

`ByteOrder` applies only to multi-word formats; ABCD is big-endian. Rows are cached by address in `_rowCache`, so settings survive range changes. Don't recreate rows.

**Views.** `MainWindow` wires each page explicitly (`<views:ChartView DataContext="{Binding Chart}"/>`). The template's `ViewLocator` is still registered in `App.axaml`, but nothing relies on it. `AvaPlot` can't be bound, so `ChartView.axaml.cs` drives ScottPlot directly: one `DataLogger` per series with `ManageAxisLimits = false`, and the axes are set centrally in `Render()`. Menus use `NativeMenu` (the macOS system menu bar) plus `NativeMenuBar` (in-window on Windows/Linux). Only add menu items for features that actually work.

## MCP server (Mcp/)

The running app hosts an MCP server (Streamable HTTP, official `ModelContextProtocol.AspNetCore` SDK) at `http://127.0.0.1:5020/mcp`. The port can be overridden with `GEKPULL_MCP_PORT`. It starts with the app and can be toggled under **Tools > MCP Server**. `.mcp.json` registers it for Claude Code.

- `McpServerHost` runs Kestrel inside the app on loopback only, and rejects requests with a non-loopback `Origin` header (403).
- `GekpullTools` runs every tool through `Dispatcher.UIThread.InvokeAsync` and the **same view models and commands the UI uses**, so the screen always shows what the AI did. Control actions are also logged in the Traffic tab as `[MCP] ...`.
- Tools: `get_status`, `list_serial_ports`, `read_registers`, `get_traffic` (read-only); `start_polling`, `stop_polling`, `configure_register` (control and display settings). **No tool writes to device registers.** Keep it that way unless a write feature with user confirmation is designed.
- Throw `McpException` for errors meant for the client. The SDK replaces any other exception's message with "An error occurred invoking ...".
- To test by hand: POST JSON-RPC with `Accept: application/json, text/event-stream`, send `initialize` first and reuse the returned `Mcp-Session-Id` header.

## Conventions

- CommunityToolkit source generators with C# partial properties: `[ObservableProperty] public partial T Name { get; set; }` and `[RelayCommand]`. Compiled bindings (`x:DataType`) are used in every view.
- No serial/Modbus I/O outside `ModbusPollingService.RunAsync`. NModbus reads take no `CancellationToken`, so `StopAsync` can wait up to one read timeout (500 ms).
- macOS serial ports: use `/dev/cu.*`, not `/dev/tty.*`.

## Roadmap

Next, in order: Modbus TCP and RTU over TCP/UDP (needs a transport abstraction in the service) → workspace save/load (.json) + CSV logging → write registers (FC05/06/15/16), bus scanner, slave simulator. The entry-screen redesign direction is in `docs/ui-ux-entry-redesign.md`.
