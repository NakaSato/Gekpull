# Gekpull

A Modbus master/poll tool for the desktop (in the spirit of Modbus Poll / QModMaster), built with Avalonia 12 + CommunityToolkit.Mvvm on .NET 11.

## Commands

```sh
dotnet build                 # build (keep it at 0 warnings)
dotnet run                   # launch the app
dotnet run test.cs           # file-based scratch tests: start the file with `#:project <path>/Gekpull.csproj`
```

There's no test project yet. To check logic quickly, use a file-based script in the scratchpad that references the project (see above). That's how `RegisterDecoder` byte orders were verified.

## Architecture

```
Services/ModbusPollingService   one polling loop: Task.Run + PeriodicTimer, NModbus RTU over SerialPort
Services/TrafficStreamResource  IStreamResource decorator that captures raw Tx/Rx frames
Models/                         PollSettings, PollResult, DataFormat/ByteOrder + RegisterDecoder, TrafficEntry
ViewModels/MainViewModel        shell: owns the single ModbusPollingService, page VMs, menu commands
ViewModels/ModbusPollViewModel  Poll tab: connection/request settings, register rows, decoding
ViewModels/RegisterItemViewModel one row: raw value + display settings (alias, unit, format, byte order, scale, alarm)
ViewModels/ChartViewModel       Graph tab: queue of samples, decoded via ModbusPollViewModel.ComputeEngineering
ViewModels/TrafficViewModel     Traffic tab: hex dump with CRC / exception analysis
Views/                          MainWindow (NativeMenu + TabControl), ModbusPollView, ChartView (ScottPlot), TrafficView
docs/ui-ux-entry-redesign.md    accepted direction for the entry screen redesign
```

## Rules that matter

- **Threading.** Service events (`DataReceived`, `PollFailed`, `Traffic`, `Stopped`) fire on the **polling thread**. Never touch view-model state or controls there:
  - for low-rate events, use `Dispatcher.UIThread.Post(...)`;
  - for high-rate data, enqueue into a `ConcurrentQueue` and drain it on a `DispatcherTimer` (the chart at 50 ms, traffic at 100 ms).
  - `Started` is the exception: it's raised synchronously by `Start()`, on the UI thread.
- **No blocking I/O on the UI thread.** All serial/Modbus calls stay inside `ModbusPollingService.RunAsync`. NModbus reads take no CancellationToken, so stopping waits up to one timeout.
- **Row settings survive range changes.** `ModbusPollViewModel._rowCache` keeps rows by address. Don't recreate `RegisterItemViewModel`s when StartAddress/Count change.
- **Multi-register values.** A row whose format takes N words "owns" the next N-1 rows (`IsContinuation`). Decoding walks the rows left to right (`Redecode`, `ComputeEngineering`). Keep those two in sync.
- **Byte order** applies only to 32/64-bit formats. ABCD = big-endian (Modbus default).
- **ScottPlot**: `AvaPlot` isn't bindable, so `ChartView.axaml.cs` drives it. Axes are controlled centrally (`ManageAxisLimits = false` on each DataLogger).
- **MVVM**: CommunityToolkit source generators with `[ObservableProperty] public partial ...` (C# 14 partial properties) and `[RelayCommand]`. Compiled bindings (`x:DataType`) are on everywhere.
- **Menus** use `NativeMenu` (the macOS system menu bar) plus `NativeMenuBar` (in-window on Windows/Linux). Only add menu items for features that work.
- macOS serial ports: use `/dev/cu.*` (not `/dev/tty.*`).

## Roadmap (agreed order)

1. ~~Data formatting: formats, byte order, scaling, alias, alarm~~ (done)
2. ~~Raw Tx/Rx traffic log with CRC/exception analysis~~ (done)
3. Modbus TCP, and RTU over TCP/UDP (transport abstraction in the service)
4. Workspace save/load (.json) + CSV data logging
5. Write registers (FC05/06/15/16), bus scanner, slave simulator
