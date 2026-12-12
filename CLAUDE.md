# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

Gekpull is a desktop Modbus master/poll tool with a built-in slave simulator and protocol analyzer: Avalonia 12, CommunityToolkit.Mvvm, NModbus 3 (RTU/ASCII over `System.IO.Ports`, TCP, UDP, RTU over TCP/UDP), ScottPlot 5, Jint (scripts), an in-app MCP server. Target: .NET 11, single project `Gekpull.csproj`.

The product specification (behaviour, Modbus conformance, requirements, roadmap) is in `docs/spec/`, one file per area; keep it in step when behaviour changes.

## Commands

```sh
dotnet build                  # keep it at 0 warnings (Avalonia XAML obsoletes show as AVLN5001)
dotnet run                    # launch the app
dotnet test tests/Gekpull.Tests                                  # all tests (~3 s)
dotnet test tests/Gekpull.Tests --filter "FullyQualifiedName~Scanner"   # some of them
scripts/publish.sh win-x64    # one platform's installer into releases/<rid>/ (Velopack); rids: win-x64 win-arm64 osx-arm64 osx-x64 linux-x64 linux-arm64, or `all`
```

- Tests: `tests/Gekpull.Tests` (xunit v3 + Avalonia.Headless.XUnit; excluded from the app's compilation in `Gekpull.csproj`). Unit tests cover the codecs, frames, workspace files and CSV. `IntegrationTests` use `[AvaloniaFact]` to drive the real view models against the simulator on a free TCP port: polls, writes, exceptions, the scanner, scripts, workspaces, and a slave restart. Tests run one at a time (assembly attribute) because they share the dispatcher and bind ports. xunit v3 doesn't capture `Console`; use `TestContext.Current.TestOutputHelper`. `.github/workflows/ci.yml` builds with `-warnaserror` and runs them on every push and PR. Throwaway checks can still be file-based scripts in the scratchpad (`dotnet run x.cs` with `#:project <path>/Gekpull.csproj`); scripts kept in the repo go in `tools/` (excluded from compilation, since `#:` directives would break the build).
- Updates: `Services/AppUpdater.cs` (Velopack `GithubSource`) checks GitHub Releases 5 s after start in a packaged app, downloads in the background and offers **Restart to update**; otherwise the update applies at the next start. Each release must include `releases.<rid>.json` and `*-full.nupkg` for every rid (CI uploads all of `releases/<rid>/`; upload them by hand when releasing locally). To test without GitHub: build two versions with `scripts/publish.sh osx-arm64 <ver>`, unzip the older Portable zip in the scratchpad and run it with `GEKPULL_UPDATE_SOURCE=<folder of the newer releases/<rid>>` (and `GEKPULL_MCP_PORT` to avoid clashing with a running instance).
- Releases: pushing a `v*` tag runs `.github/workflows/release.yml`. It builds each platform in its own job with `scripts/publish.sh <rid>` (Windows/Linux cross-packed on Ubuntu, macOS on a macOS runner), then publishes one GitHub Release with `docs/releases/<tag>.md` as notes. Each platform is its own Velopack channel (= rid), so file names never collide. Linux packaging needs `mksquashfs` (installed in CI; locally `brew install squashfs`). Building locally is fine, but uploading ~200 MB per platform from a slow link is why CI does it.
- App icon: `cd tools && dotnet run make-icon.cs -- ../Assets/icon && iconutil -c icns ../Assets/icon/AppIcon.iconset -o ../Assets/icon/gekpull.icns`. It's drawn with the SkiaSharp that ships with Avalonia. Only `gekpull.ico` is embedded as an AvaloniaResource; the iconset, `.icns` and PNGs are excluded in the csproj.

## Architecture: how data flows

`MainViewModel` owns the `Connections` tree (`ConnectionViewModel`, each with its own `ModbusPollingService` and one or more `ModbusPollViewModel` polls), `AllPolls`, the open `Documents` (tabs: polls, Graph, Traffic, Slave Simulator, all `IDocument`), one `SimulatorViewModel` and the MCP server host. The toolbar's format buttons and byte-order box act on `ActivePoll` (the selected rows, or all rows when none are selected).

**Master.** One polling loop per connection: `Task.Run` → `ModbusConnection.OpenAsync(ConnectionSettings)`, then a scheduler that runs whichever `PollRequest` is most overdue (`SetPolls` replaces the list at any time and wakes the loop; results and failures carry the poll's `Id`, and `ConnectionViewModel` routes them to the poll). `ModbusConnection` hides the transport: serial RTU/ASCII, TCP, UDP (MBAP frames in datagrams, NModbus IP master over `UdpStreamResource`), or RTU over TCP/UDP. Every transport is an `IStreamResource` wrapped in `TrafficStreamResource`, which captures raw frames; the TCP stream wrappers are in `NetworkStreamResources.cs`. Rx bytes arrive in several small reads, so they are collected and emitted as one frame on `Flush()` after each transaction. Raw frames from **Send Packet** (`SendRawAsync`) are queued and sent by the loop between polls. Only the polling thread touches the connection.

**Simulator** (`Simulator/`). Serves several unit IDs over Modbus TCP/UDP, RTU over TCP/UDP or serial RTU/ASCII with **our own slave engine**, not NModbus (NModbus's slave rejects PDUs without data, so it can't serve FC11/FC17). `ModbusSlaveEngine` is transport-free: request PDU in, response PDU (or null = no answer) out, for FC01-08, 11, 15-17, 20-24 and 43/14; unit 0 is a broadcast; unknown units get no answer. `ModbusSimulatorService` only frames: one task per TCP master (MBAP, or RTU frames split by length or 50 ms quiet), one datagram per request on UDP, or a serial loop that splits RTU frames with `ModbusFrameDecoder.ExpectedRequestLength`, else on silence (≥ 20 ms), and ASCII frames at CRLF. Every request goes through `Answer` (checks with `ModbusFrameDecoder.TryUnwrap`; bad CRC/LRC → comm error counter, no answer). Each slave has a thread-safe `SlaveDataStore` with `Identity` (FC43/FC17 objects and the FC07 status byte, edited under **Identity…** and saved in the workspace), `Counters` (FC08/FC11, listen-only flag) and `FileRecords` (FC20/21, not saved); `MasterWrote` fires only for writes coming from a master. Value generators (`ValueGenerator`: ramp, sine, random, easing) run on a 100 ms `DispatcherTimer` and write words with `RegisterEncoder`, the inverse of `RegisterDecoder`. Adding or removing a slave while running restarts the network. Don't close the serial port from a cancellation callback: on macOS `Close()` blocks while a `Read` is pending, and `Cancel()` would hang with it.

The service publishes events, and each of the three pages takes them onto the UI thread **in a different way, on purpose**:

| Consumer | Event | How it reaches the UI |
|----------|-------|-------------|
| `ModbusPollViewModel` (Poll tab) | `DataReceived`, `PollFailed`, `Stopped` | `Dispatcher.UIThread.Post` per event |
| `ChartViewModel` + `ChartView` (Graph tab) | `DataReceived` | `ConcurrentQueue`, drained by a 50 ms `DispatcherTimer` in the view |
| `TrafficViewModel` (Traffic tab) | `Traffic` (master **and** simulator) | `ConcurrentQueue`, drained by a 100 ms `DispatcherTimer`, capped at 2000 lines |

**Traffic and analyzer.** `ModbusFrameDecoder` is pure static functions: it checks RTU CRC, ASCII LRC and the TCP MBAP header, and decodes the PDU of FC01–06/15/16 requests, responses and exceptions. `ModbusFrameBuilder` builds frames for Send Packet. A `TrafficEntry` carries `Source` (null = master, `"SIM"` = simulator) and `IsRequest`. Requests and responses are paired **per source**, because master and simulator frames interleave when the master polls the simulator. The simulator's Rx frames are requests: `MainViewModel` sets `IsRequest` when it forwards them.

All of these events fire on the polling thread, **except `Started`**, which `Start()` raises synchronously on the UI thread. The chart plots any registers of any polls together: `ChartViewModel` keeps the ticked `SeriesKey`s (poll id + address) in a set apart from the rows, so they survive range changes; `ChartPollGroup` per poll lists its rows for the series panel; `ChartView` adds/removes one `DataLogger` per ticked key on `PlottedChanged` and keeps each key's colour. Until the user ticks something, the first active poll is plotted whole (`PlotAll`). The ticked series are saved in the workspace by connection and poll name.

**Workspace and CSV.** `Models/Workspace.cs` is the saved file (`*.gekpull.json`, System.Text.Json source-generated, enums as strings, `Version` checked on load). Each view model has `ToModel()`/`Apply()`; only registers with non-default settings are saved, including ones outside the current range (from `_rowCache`). Loading closes every connection and starts disconnected; a file that fails to parse leaves the current workspace untouched. `Gekpull <file>` opens a workspace at startup. CSV logging is per poll (`Services/CsvLogger.cs`): it appends one line per successful read, writes a new header when the columns change, and flushes about once a second.

**Writes.** `ModbusPollingService.WriteAsync(WriteRequest)` queues an FC05/06/15/16 write for the loop (the same queue as Send Packet's raw frames), and after a successful write every poll is re-read at once. The write dialog undoes scale/offset and encodes the value with `RegisterEncoder` in the row's format and byte order. `ModbusFrameDecoder.ErrorText` turns NModbus slave exceptions into one line. The workspace also saves the simulator (transport, slaves, register words, formats, generators, coils that are on) and restarts it if it was running.

**Device functions** (FC07/08/11/17/20-24/43). NModbus's master only does FC01-06/15/16, so the rest go as raw PDUs: `Services/ModbusFunctions.cs` builds requests and parses responses (pure); `ModbusPollingService.ExchangePduAsync` queues them on the loop like writes; `ModbusConnection.ExchangePdu` frames them in the connection's framing, sends with `ExchangeRaw` and checks CRC/LRC/MBAP, slave, transaction ID, function and exceptions. `changesDevice` (FC21/22/23, FC08 01/03/04/0A/14) re-reads polls afterwards. The **Device Functions** document (`DeviceFunctionsViewModel`) runs one request at a time; device writes have their own **Write to device** buttons, and state-changing FC08 also needs a confirm box. FC07/08/11/17 are serial-line functions: allowed everywhere, with a note on Modbus TCP/UDP.

**Connection safety and timing** (all in `ModbusPollingService`, the one place every request passes):
- `IsReadOnly` refuses writes, `changesDevice` PDUs and Send Packet before they are queued.
- `ConnectionSettings.IsBroadcast(slave)` is slave 0 on serial framing (not MBAP, where unit 0 is ordinary): writes go out with no wait for a response, followed by a 100 ms turnaround (or the frame gap); reads are refused, and a poll with slave 0 is invalid.
- `InterFrameDelayMs` ("Frame gap") is waited before every transaction.
- `PollResult.Elapsed` feeds the poll's response-time line; `SerialTiming` computes the wire time behind the poll's timeout warning.

**Bus scanner.** `ScannerViewModel` (a document) probes each slave ID with `ModbusPollingService.ProbeAsync`, a one-value read with a short timeout queued on the connection's loop like writes. While it runs, `ConnectionViewModel.IsScanning` makes `PushPolls` send no polls. Outcomes: Response, Exception (both mean a device is there), Garbled, Timeout.

**Scripts.** JavaScript through Jint (`Scripting/ScriptHost.cs`). Each run gets a fresh engine on a background thread. The script API (`modbus.*` including the device functions, `sim.*`, `value()`, `decode()`, …) is a JS prelude over `__`-prefixed C# delegates. Modbus calls block on the connection loop's queue (`ReadOnceAsync`, `WriteAsync`); app state is read with `Dispatcher.UIThread.Invoke`. Stop is a CancellationToken (Jint checks it between statements; `sleep` waits on it). Device writes throw unless **Allow device writes** is ticked; that flag is never saved. Scripts are saved in the workspace. There is deliberately **no MCP tool to run scripts**, because it would let MCP reach device writes.

**Register decoding.** Display settings live on `RegisterItemViewModel`, one per address: alias, unit, `DataFormat`, `ByteOrder`, scale/offset, decimals, alarm limits. Formats: 16-bit (signed, unsigned, hex, binary), 8-bit (`UInt8Hi/Lo`, `Int8Hi/Lo`: one byte of the register; writes keep the other byte via `RegisterEncoder.MergeByte`), `Bcd16/32`, `Float16`, 32-bit, `UnixTime32` (shown as a UTC date), 64-bit, and `String` (ASCII, length in registers per row: `StringLength`; BADC/DCBA swap the bytes of each register). `RegisterDecoder.IsNumeric` decides scaling, alarms and plotting (hex, binary, string and Unix time are not numeric). A row's `WordCount` (from `RegisterDecoder.WordCount(format, stringLength)`, never the format alone) says how many words it takes: it owns the next N-1 rows, which show as `IsContinuation`. Three methods walk the rows left to right with this rule and must stay in sync (the simulator's `SimSlaveViewModel.Relayout` follows the same rule):
- `ModbusPollViewModel.Redecode()` for the table;
- `ModbusPollViewModel.ComputeEngineering()` for the chart, which plots scaled values with the current settings;
- `ModbusPollViewModel.RebuildTableRows()`, which keeps continuation rows with their owner when the table is grouped.

Rows also carry `Group`, `Comment`, `Foreground` and `Background` (colours as `#RRGGBB`/`#AARRGGBB` text, converted by `Views/ColorBrushes`). The table's `ListBox` shows `TableRows` (rows, plus `RegisterGroupHeader`s when **Group rows** is on), never `Registers` directly, so its selection is mirrored by hand in `ModbusPollView.axaml.cs`; headers are never selected.

**Addresses.** `Models/AddressDisplay` holds the app-wide `AddressMode` (protocol 0-based, or PLC 40001 style with the table's prefix digit; saved in the workspace). It is display only: requests, the workspace, MCP and the Traffic decoder always use protocol addresses. Rows expose `AddressText`, and re-read it on an `AddressModeChangedMessage` (`WeakReferenceMessenger`, so rows don't leak). Typed addresses go through `AddressDisplay.TryParse` (e.g. `ModbusPollViewModel.StartAddressText`, which throws on bad input so the text box shows a validation error). Tests that change the mode must reset it to `Protocol`.

`ByteOrder` applies only to multi-word formats; ABCD is big-endian. Rows are cached by address in `_rowCache`, so settings survive range changes. Don't recreate rows.

**Converter** (`ConverterViewModel`, a document): value ⇄ registers with `RegisterEncoder`/`RegisterDecoder`, and CRC16/LRC/sum/XOR with the checksum functions in `ModbusFrameDecoder`. Pure computation.

**Views.** Document tabs get their view from `DocumentViewCache` (an `IDataTemplate` that keeps one view per document, so the chart and tables survive tab switches; add new document types there). Connection settings are edited in `ConnectionDialog`, locked while connected. The template's `ViewLocator` is still registered in `App.axaml`, but nothing relies on it. `AvaPlot` can't be bound, so `ChartView.axaml.cs` drives ScottPlot directly: one `DataLogger` per series with `ManageAxisLimits = false`, and the axes are set centrally in `Render()`. Menus use `NativeMenu` (the macOS system menu bar) plus `NativeMenuBar` (in-window on Windows/Linux). Only add menu items for features that actually work.

## MCP server (Mcp/)

The running app hosts an MCP server (Streamable HTTP, official `ModelContextProtocol.AspNetCore` SDK) at `http://127.0.0.1:5020/mcp`. The port can be overridden with `GEKPULL_MCP_PORT`. It starts with the app and can be toggled under **Tools > MCP Server**. `.mcp.json` registers it for Claude Code.

- `McpServerHost` runs Kestrel inside the app on loopback only, and rejects requests with a non-loopback `Origin` header (403).
- `GekpullTools` runs every tool through `Dispatcher.UIThread.InvokeAsync` and the **same view models and commands the UI uses**, so the screen always shows what the AI did. Control actions are also logged in the Traffic tab as `[MCP] ...`.
- Register names returned by MCP use protocol addresses ("Reg 5"), whatever the UI's address mode.
- Master tools (`GekpullTools`): `get_status`, `list_serial_ports`, `read_registers`, `get_traffic`, `scan_bus` (with each device's identity), `read_device_info` (FC43/14, FC17, FC11 via the Device Functions document) (read-only); `start_polling` (any transport/FC; optional `connection`/`poll` names, created if new), `add_poll`, `stop_polling`, `configure_register` (display settings, group, comment), `save_workspace`, `open_workspace`, `start_csv_log`, `stop_csv_log` (local files, absolute paths only). Tools without names target the active poll and its connection. **No MCP tool writes to a real device.** Keep it that way. Device writes are user actions only: the Device Functions document (FC21, FC22, FC23, state-changing FC08), the Write Value dialog (`WriteValueViewModel`, opened by double-clicking a poll row; it shows the exact request and what the device will read back before **Write to device**) and the Send Packet window.
- Simulator tools (`SimulatorTools`): `sim_get_status`, `sim_start`, `sim_stop`, `sim_add_slave`, `sim_read_registers`, `sim_set_register`, `sim_set_generator`, `sim_set_identity`, `sim_get_counters`. These only change the simulator's own in-memory registers.
- `McpServerHost` replaces the generic host's `IHostLifetime` with `NoSignalLifetime`. The default `ConsoleLifetime` takes over SIGTERM/Ctrl+C, and the app would then stop quitting on signals. Keep that override.
- Throw `McpException` for errors meant for the client. The SDK replaces any other exception's message with "An error occurred invoking ...".
- To test by hand: POST JSON-RPC with `Accept: application/json, text/event-stream`, send `initialize` first and reuse the returned `Mcp-Session-Id` header.

## Conventions

- Workspace: add new members as optional parameters with defaults, so older files still load and older versions ignore them; bump `Workspace.CurrentVersion` only for incompatible changes.
- CommunityToolkit source generators with C# partial properties: `[ObservableProperty] public partial T Name { get; set; }` and `[RelayCommand]`. Compiled bindings (`x:DataType`) are used in every view.
- Master I/O happens only on the polling loop (`ModbusPollingService`), and simulator I/O only on its network task. NModbus reads take no `CancellationToken`, so `StopAsync` can wait up to one read timeout (500 ms).
- `Program.Main` must call `VelopackApp.Build().Run()` before anything else (installer hooks).
- macOS serial ports: use `/dev/cu.*`, not `/dev/tty.*`.

## Roadmap

Done: connection tree + document tabs, inspector cards, toolbar + format buttons, workspace save/load + CSV logging. Also done: simulator in the workspace, writing registers from the poll table. Also done: bus scanner, scripting. Also done (0.4.0 work, phases 1-2 of the feature plan): Modbus UDP, the Converter (value ⇄ registers, CRC/LRC), PLC address mode, register groups, comments and colours; 19 data formats (8-bit, BCD, Float16, Unix time, strings) and charts across polls. Also done (phase 3): FC08/11/17/22/23/43 in master, simulator (own slave engine) and Traffic decoder. Also done (phase 3b): FC07/20/21/24, broadcast, read-only connections, frame gap, timeout warning, response times, scanner identification. Also done (phase 4, part): simulator transports. Next: several simulator networks and Excel import/export; passive serial monitoring.
