using System;
using System.ComponentModel;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using Gekpull.Models;
using Gekpull.Services;
using Gekpull.ViewModels;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Gekpull.Mcp;

/// <summary>
/// MCP tools for the master side: connections (serial port or TCP/UDP endpoint), each with one or more polls.
/// Every call runs on the UI thread (Dispatcher.UIThread.InvokeAsync) and goes through the same view models as
/// the user, so the screen always shows what the AI did. Control actions are also written to the Traffic log
/// as "[MCP] ..." lines. No tool writes to device registers. Errors meant for the client are thrown as
/// McpException (the SDK hides the message of any other exception type).
/// Tools that take `connection` / `poll` names default to the active poll and its connection.
/// </summary>
[McpServerToolType]
public sealed class GekpullTools(MainViewModel main)
{
    private static Task<T> Ui<T>(Func<T> f) => Dispatcher.UIThread.InvokeAsync(f).GetTask();
    private static Task<T> Ui<T>(Func<Task<T>> f) => Dispatcher.UIThread.InvokeAsync(f);

    // ---------- lookup ----------

    private ConnectionViewModel FindConnection(string? name)
    {
        if (name is not null)
            return main.Connections.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new McpException($"No connection named '{name}'. Connections: {string.Join(", ", main.Connections.Select(c => c.Name))}");
        return main.ActivePoll?.Connection ?? main.SelectedConnection ?? main.Connections.FirstOrDefault()
            ?? throw new McpException("There are no connections. Call start_polling to create one.");
    }

    private ModbusPollViewModel FindPoll(string? poll, string? connection)
    {
        var polls = connection is null ? main.AllPolls.ToList() : FindConnection(connection).Polls.ToList();
        if (poll is not null)
            return polls.FirstOrDefault(p => string.Equals(p.Name, poll, StringComparison.OrdinalIgnoreCase))
                ?? throw new McpException($"No poll named '{poll}'. Polls: {string.Join(", ", polls.Select(p => $"{p.Connection.Name}/{p.Name}"))}");
        if (main.ActivePoll is { } active && polls.Contains(active))
            return active;
        return polls.FirstOrDefault() ?? throw new McpException("There are no polls. Call add_poll or start_polling.");
    }

    // ---------- read ----------

    [McpServerTool(Name = "get_status", ReadOnly = true, Idempotent = true)]
    [Description("All master connections and their polls: protocol, serial port/baud/parity or host/port, open or closed, health, " +
                 "and per poll the slave ID, function (1-4), start address, count, interval, OK/error counters and last status. " +
                 "The active poll (open tab) is marked active=true.")]
    public Task<StatusDto> GetStatus() => Ui(StatusNow);

    private StatusDto StatusNow() => new(main.AppVersion,
        main.Connections.Select(c => new ConnectionDto(
            c.Name, c.IsOpen, c.Health.ToString().ToLowerInvariant(), c.Status, c.Description,
            ProtocolName(c.ConnectionKind), c.PortName, c.BaudRate, c.Parity.ToString().ToLowerInvariant(), c.DataBits,
            ConnectionSettings.StopBitsText(c.StopBits), c.Host, c.TcpPort, c.TimeoutMs,
            c.Polls.Select(p => new PollDto(p.Name, p == main.ActivePoll, p.IsActive, p.SlaveId, (int)p.Function,
                FunctionText(p.Function), p.StartAddress, p.Count, p.IntervalMs, p.OkCount, p.ErrorCount,
                p.Health.ToString().ToLowerInvariant(), p.Status)).ToArray())).ToArray());

    private static string FunctionText(PollFunction f) => f switch
    {
        PollFunction.Coils => "Coils (FC01)",
        PollFunction.DiscreteInputs => "Discrete inputs (FC02)",
        PollFunction.InputRegisters => "Input registers (FC04)",
        _ => "Holding registers (FC03)",
    };

    private static string ProtocolName(ConnectionKind k) => k switch
    {
        ConnectionKind.AsciiSerial => "ascii",
        ConnectionKind.Tcp => "tcp",
        ConnectionKind.Udp => "udp",
        ConnectionKind.RtuOverTcp => "rtu-over-tcp",
        ConnectionKind.RtuOverUdp => "rtu-over-udp",
        _ => "rtu",
    };

    private static ConnectionKind ParseProtocol(string p) => p.Trim().ToLowerInvariant().Replace('_', '-').Replace(' ', '-') switch
    {
        "rtu" or "rtu-serial" or "serial" => ConnectionKind.RtuSerial,
        "ascii" or "ascii-serial" => ConnectionKind.AsciiSerial,
        "tcp" or "modbus-tcp" => ConnectionKind.Tcp,
        "udp" or "modbus-udp" => ConnectionKind.Udp,
        "rtu-over-tcp" or "rtutcp" or "rtu-tcp" => ConnectionKind.RtuOverTcp,
        "rtu-over-udp" or "rtuudp" or "rtu-udp" => ConnectionKind.RtuOverUdp,
        _ => throw new McpException($"Unknown protocol '{p}'. Use rtu, ascii, tcp, udp, rtu-over-tcp or rtu-over-udp."),
    };

    private static Parity ParseParity(string p) => p.Trim().ToLowerInvariant() switch
    {
        "none" or "n" => Parity.None,
        "even" or "e" => Parity.Even,
        "odd" or "o" => Parity.Odd,
        "mark" or "m" => Parity.Mark,
        "space" or "s" => Parity.Space,
        _ => throw new McpException($"Unknown parity '{p}'. Use none, even, odd, mark or space."),
    };

    private static StopBits ParseStopBits(double v) => v switch
    {
        1 => StopBits.One,
        1.5 => StopBits.OnePointFive,
        2 => StopBits.Two,
        _ => throw new McpException("stopBits must be 1, 1.5 or 2"),
    };

    internal static RtsControl ParseRts(string r) => r.Trim().ToLowerInvariant() switch
    {
        "off" or "none" => RtsControl.Off,
        "high" or "on" => RtsControl.HighWhileSending,
        "low" or "inverted" => RtsControl.LowWhileSending,
        _ => throw new McpException($"Unknown rts '{r}'. Use off, high or low."),
    };

    private static PollFunction ParseFunction(string f) => f.Trim().ToLowerInvariant() switch
    {
        "1" or "01" or "fc01" or "coils" or "coil" => PollFunction.Coils,
        "2" or "02" or "fc02" or "discrete" or "discrete-inputs" or "discreteinputs" or "inputs" => PollFunction.DiscreteInputs,
        "3" or "03" or "fc03" or "holding" or "holding-registers" or "holdingregisters" => PollFunction.HoldingRegisters,
        "4" or "04" or "fc04" or "input" or "input-registers" or "inputregisters" => PollFunction.InputRegisters,
        _ => throw new McpException($"Unknown function '{f}'. Use 1-4 or coils, discrete, holding, input."),
    };

    [McpServerTool(Name = "list_serial_ports", ReadOnly = true, Idempotent = true)]
    [Description("Serial ports available on this machine. On macOS use the /dev/cu.* ports.")]
    public string[] ListSerialPorts() => SerialPort.GetPortNames();

    [McpServerTool(Name = "read_registers", ReadOnly = true, Idempotent = true)]
    [Description("The live register table of a poll from its last successful read. Each row: address, name, unit, format, byte order, raw 16-bit value, " +
                 "decoded+scaled value, display text and alarm flag. Rows that are the 2nd-4th word of a 32/64-bit value have continuation=true.")]
    public Task<RegisterDto[]> ReadRegisters(
        [Description("Poll name (default: the active poll).")] string? poll = null,
        [Description("Connection name, to pick a poll by name within it.")] string? connection = null,
        [Description("Optional: only return rows whose name contains this text (case-insensitive).")] string? nameFilter = null,
        [Description("Include continuation rows (default false).")] bool includeContinuation = false) =>
        Ui(() => FindPoll(poll, connection).Registers
            .Where(r => includeContinuation || !r.IsContinuation)
            .Where(r => string.IsNullOrEmpty(nameFilter) || r.DisplayName.Contains(nameFilter, StringComparison.OrdinalIgnoreCase))
            .Select(ToDto)
            .ToArray());

    // names use protocol addresses ("Reg 5"), whatever the UI's address mode
    private static RegisterDto ToDto(RegisterItemViewModel r) => new(r.Address,
        string.IsNullOrWhiteSpace(r.Alias) ? $"Reg {r.Address}" : r.Alias, r.Unit, r.Format.ToString(),
        r.ByteOrder.ToString(), r.Raw, r.Value, r.Display, r.IsAlarm, r.IsContinuation, r.Group, r.Comment);

    [McpServerTool(Name = "get_traffic", ReadOnly = true)]
    [Description("Recent raw Modbus frames (hex; ASCII frames as text) from the Traffic log of all connections and the simulator. Kind is prefixed " +
                 "with the connection name (or SIM). Note holds the checksum/header check (CRC, LRC or MBAP) and the decoded request/response " +
                 "(function, slave, address, quantity, values, exception), plus timeouts and connection messages.")]
    public Task<TrafficDto[]> GetTraffic(
        [Description("How many of the newest lines to return (1-2000, default 50).")] int last = 50,
        [Description("Only lines that are errors, CRC failures or exception responses.")] bool problemsOnly = false) =>
        Ui(() => main.Traffic.Snapshot(last, problemsOnly)
            .Select(l => new TrafficDto(l.Time, l.KindText, l.Text, l.Note, l.IsProblem))
            .ToArray());

    // ---------- control ----------

    [McpServerTool(Name = "start_polling", Destructive = false)]
    [Description("Configure a connection and one of its polls, then connect (read only: FC01 coils, FC02 discrete inputs, FC03 holding registers " +
                 "or FC04 input registers) over Modbus RTU or ASCII on a serial port, Modbus TCP, or RTU over TCP/UDP. Omitted arguments keep " +
                 "their current values. Targets the named connection/poll (created if the name is new), else the active poll and its connection. " +
                 "If the connection is open and its settings change, it is reconnected; poll changes apply at the next cycle.")]
    public Task<StatusDto> StartPolling(
        [Description("Connection name (created if new). Default: the active poll's connection.")] string? connection = null,
        [Description("Poll name within the connection (created if new). Default: the active poll, else the connection's first poll.")] string? poll = null,
        [Description("Serial port, e.g. /dev/cu.usbserial-110 or COM3. See list_serial_ports. Serial protocols only.")] string? port = null,
        [Description("Baud rate, e.g. 9600, 19200, 38400, 57600, 115200.")] int? baudRate = null,
        [Description("Slave ID 1-247 (0 = broadcast; Modbus TCP unit ID 0-255).")] int? slaveId = null,
        [Description("First address (0-based protocol address).")] int? startAddress = null,
        [Description("Number of registers (1-125) or of coils/inputs (1-2000).")] int? count = null,
        [Description("Poll interval in ms, 50-60000.")] int? intervalMs = null,
        [Description("rtu (serial), ascii (serial), tcp (Modbus TCP), udp (Modbus UDP, MBAP header), rtu-over-tcp (serial-to-Ethernet gateway) or rtu-over-udp.")] string? protocol = null,
        [Description("Host name or IP address, for tcp / udp / rtu-over-tcp / rtu-over-udp.")] string? host = null,
        [Description("TCP/UDP port (default 502).")] int? tcpPort = null,
        [Description("Serial parity: none, even, odd, mark or space.")] string? parity = null,
        [Description("Serial data bits: 7 or 8.")] int? dataBits = null,
        [Description("Serial stop bits: 1, 1.5 or 2.")] double? stopBits = null,
        [Description("Read function: 1/coils, 2/discrete, 3/holding (default), 4/input.")] string? function = null,
        [Description("Response timeout in ms, 50-30000.")] int? timeoutMs = null,
        [Description("Serial RS-485 direction control by RTS: off (adapter switches itself), high (RTS high while sending) or low (inverted).")] string? rts = null) =>
        Ui(async () =>
        {
            if (startAddress is < 0 or > 65535) throw new McpException("startAddress must be 0-65535");
            if (tcpPort is < 1 or > 65535) throw new McpException("tcpPort must be 1-65535");
            if (dataBits is not (null or 7 or 8)) throw new McpException("dataBits must be 7 or 8");
            if (timeoutMs is < 50 or > 30000) throw new McpException("timeoutMs must be 50-30000");
            if (intervalMs is < 50 or > 60000) throw new McpException("intervalMs must be 50-60000");

            // connection: named (create if new) or the default one (create if there are none)
            ConnectionViewModel conn = connection is not null
                ? main.Connections.FirstOrDefault(c => string.Equals(c.Name, connection, StringComparison.OrdinalIgnoreCase)) ?? main.AddConnection(connection)
                : main.ActivePoll?.Connection ?? main.SelectedConnection ?? main.Connections.FirstOrDefault() ?? main.AddConnection();

            ConnectionKind? kind = protocol is null ? null : ParseProtocol(protocol);
            int maxSlave = (kind ?? conn.ConnectionKind) is ConnectionKind.Tcp or ConnectionKind.Udp ? 255 : 247; // TCP/UDP unit IDs may be 255
            if (slaveId is { } sid && (sid < 0 || sid > maxSlave)) throw new McpException($"slaveId must be 0-{maxSlave}");
            Parity? par = parity is null ? null : ParseParity(parity);
            StopBits? sb = stopBits is { } sbv ? ParseStopBits(sbv) : null;
            RtsControl? rtsMode = rts is null ? null : ParseRts(rts);

            // poll: named (create if new), else the active poll if it belongs here, else the first, else a new one
            ModbusPollViewModel target = poll is not null
                ? conn.Polls.FirstOrDefault(p => string.Equals(p.Name, poll, StringComparison.OrdinalIgnoreCase)) ?? conn.AddPoll(poll)
                : main.ActivePoll is { } ap && ap.Connection == conn ? ap : conn.Polls.FirstOrDefault() ?? conn.AddPoll();

            PollFunction fn = function is null ? target.Function : ParseFunction(function);
            int max = PollRequest.MaxCount(fn);
            if (count is { } cnt && (cnt < 1 || cnt > max)) throw new McpException($"count must be 1-{max} for {FunctionText(fn)}");

            if (port is not null && (kind ?? conn.ConnectionKind) is ConnectionKind.RtuSerial or ConnectionKind.AsciiSerial)
            {
                conn.RefreshPortsCommand.Execute(null);
                if (!conn.Ports.Contains(port))
                    throw new McpException($"Serial port '{port}' not found. Available: {string.Join(", ", conn.Ports)}");
            }

            // connection settings: reconnect only if they actually change
            var before = conn.CurrentSettings with { };
            int beforeTimeout = conn.TimeoutMs;
            // protocol first: switching to ASCII may preset 7E1, explicit serial options below override it
            if (kind is { } k) conn.ConnectionKind = k;
            if (par is { } pv) conn.Parity = pv;
            if (dataBits is { } db) conn.DataBits = db;
            if (sb is { } sbs) conn.StopBits = sbs;
            if (rtsMode is { } rm) conn.Rts = rm;
            if (host is not null) conn.Host = host;
            if (tcpPort is { } tp) conn.TcpPort = tp;
            if (timeoutMs is { } to) conn.TimeoutMs = to;
            if (port is not null) conn.PortName = port;
            if (baudRate is { } b) conn.BaudRate = b;
            bool connectionChanged = conn.CurrentSettings != before || conn.TimeoutMs != beforeTimeout;

            target.Function = fn;
            if (slaveId is { } s) target.SlaveId = (byte)s;
            if (startAddress is { } a) target.StartAddress = (ushort)a;
            if (count is { } c) target.Count = (ushort)c;
            if (intervalMs is { } i) target.IntervalMs = i;
            target.IsActive = true;

            main.Open(target);
            main.Traffic.Note($"[MCP] start_polling {conn.Name}/{target.Name}: {conn.Description} slave {target.SlaveId} " +
                              $"FC{(int)target.Function:D2} @{target.StartAddress} x{target.Count} / {target.IntervalMs} ms");

            if (conn.IsOpen && connectionChanged)
                await conn.DisconnectCommand.ExecuteAsync(null);
            if (!conn.IsOpen)
            {
                conn.ConnectCommand.Execute(null);
                if (!conn.IsOpen)
                    throw new McpException($"Could not connect '{conn.Name}': {conn.Status}");
            }
            return StatusNow();
        });

    [McpServerTool(Name = "add_poll")]
    [Description("Add another poll (another slave or address range) to an existing connection. It starts polling at once if the connection is open; " +
                 "polls on one connection take turns.")]
    public Task<PollDto> AddPoll(
        [Description("Connection name (default: the active poll's connection).")] string? connection = null,
        [Description("Name for the new poll (default 'Poll N').")] string? name = null,
        [Description("Slave ID (default 1).")] int slaveId = 1,
        [Description("Read function: 1/coils, 2/discrete, 3/holding (default), 4/input.")] string function = "3",
        [Description("First address (0-based).")] int startAddress = 0,
        [Description("Number of registers (1-125) or coils/inputs (1-2000).")] int count = 10,
        [Description("Poll interval in ms, 50-60000.")] int intervalMs = 1000) =>
        Ui(() =>
        {
            var conn = FindConnection(connection);
            var fn = ParseFunction(function);
            int max = PollRequest.MaxCount(fn);
            if (slaveId is < 0 or > 255) throw new McpException("slaveId must be 0-255");
            if (startAddress is < 0 or > 65535) throw new McpException("startAddress must be 0-65535");
            if (count < 1 || count > max) throw new McpException($"count must be 1-{max} for {FunctionText(fn)}");
            if (intervalMs is < 50 or > 60000) throw new McpException("intervalMs must be 50-60000");
            if (name is not null && conn.Polls.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new McpException($"'{conn.Name}' already has a poll named '{name}'.");

            var p = conn.AddPoll(name);
            p.Function = fn;
            p.SlaveId = (byte)slaveId;
            p.StartAddress = (ushort)startAddress;
            p.Count = (ushort)count;
            p.IntervalMs = intervalMs;
            main.Open(p);
            main.Traffic.Note($"[MCP] add_poll {conn.Name}/{p.Name}: {p.Summary}");
            return StatusNow().Connections.First(c => c.Name == conn.Name).Polls.First(x => x.Name == p.Name);
        });

    [McpServerTool(Name = "stop_polling", Idempotent = true)]
    [Description("Disconnect a connection (closes the serial port or socket; all its polls stop). Without a name, disconnects every connection.")]
    public Task<StatusDto> StopPolling(
        [Description("Connection name (default: all connections).")] string? connection = null) => Ui(async () =>
    {
        var targets = connection is null ? main.Connections.ToList() : [FindConnection(connection)];
        main.Traffic.Note($"[MCP] stop_polling {(connection ?? "all")}");
        foreach (var c in targets.Where(c => c.IsOpen))
            await c.DisconnectCommand.ExecuteAsync(null);
        return StatusNow();
    });

    [McpServerTool(Name = "scan_bus", ReadOnly = true)]
    [Description("Find which slave IDs answer on a connection: reads one value (FC01-04) from every ID in a range with a short timeout. " +
                 "Connects if needed; the connection's polls pause during the scan. Result per answering ID: Response (device found), " +
                 "Exception (device found, but it refused this function/address) or Garbled (bytes but no valid frame: wrong serial settings, " +
                 "duplicate IDs or noise). Takes about (to-from+1) x timeoutMs on a silent bus.")]
    public Task<ScanDto> ScanBus(
        [Description("Connection name (default: the active poll's connection).")] string? connection = null,
        [Description("First slave ID (default 1).")] int from = 1,
        [Description("Last slave ID (default 247; up to 255 on Modbus TCP).")] int to = 247,
        [Description("Read function used to probe: 1/coils, 2/discrete, 3/holding (default), 4/input.")] string function = "3",
        [Description("Address to read (default 0).")] int address = 0,
        [Description("Timeout per ID in ms, 20-5000 (default 150).")] int timeoutMs = 150) => Ui(async () =>
    {
        var sc = main.Scanner;
        if (sc.IsScanning)
            throw new McpException("A scan is already running.");
        if (address is < 0 or > 65535) throw new McpException("address must be 0-65535");
        if (timeoutMs is < 20 or > 5000) throw new McpException("timeoutMs must be 20-5000");
        sc.Connection = FindConnection(connection);
        sc.Function = ParseFunction(function);
        sc.Address = (ushort)address;
        sc.FromId = from;
        sc.ToId = to;
        sc.TimeoutMs = timeoutMs;
        main.Open(sc);
        main.Traffic.Note($"[MCP] scan_bus {sc.Connection.Name} IDs {from}-{to}");
        ProbeResult[] results;
        try
        {
            results = await sc.ScanAsync();
        }
        catch (InvalidOperationException ex)
        {
            throw new McpException(ex.Message);
        }
        return new ScanDto(sc.Status, [.. results.Select(r => new ProbeDto(r.SlaveId, r.Outcome.ToString(), r.Detail, (int)r.Elapsed.TotalMilliseconds, r.Identity))]);
    });

    [McpServerTool(Name = "read_device_info", ReadOnly = true, Idempotent = true)]
    [Description("Ask a device who it is: FC43/14 Read Device Identification (vendor, product code, revision…), " +
                 "and optionally FC17 Report Server ID and FC11 Get Comm Event Counter (serial-line functions; Modbus TCP " +
                 "devices often answer exception 01). Read-only. Shows the results in the Device Functions tab.")]
    public Task<DeviceInfoDto> ReadDeviceInfo(
        [Description("Slave/unit ID, 1-255.")] int slave,
        [Description("Connection name (default: the active poll's connection). Must be connected.")] string? connection = null,
        [Description("FC43/14 read code: 1 basic (objects 0-2), 2 regular (0-6, default), 3 extended.")] int code = 2,
        [Description("Also send FC17 and FC11 (default true).")] bool serialFunctions = true) => Ui(async () =>
    {
        if (slave is < 1 or > 255) throw new McpException("slave must be 1-255");
        if (code is < 1 or > 3) throw new McpException("code must be 1, 2 or 3");
        var conn = FindConnection(connection);
        if (!conn.IsOpen) throw new McpException($"'{conn.Name}' is not connected. Call start_polling first.");
        var df = main.DeviceFunctions;
        df.Connection = conn;
        df.SlaveId = (byte)slave;
        df.DeviceIdCode = df.DeviceIdCodes.First(c => c.Code == code);
        main.Open(df);
        main.Traffic.Note($"[MCP] read_device_info {conn.Name} slave {slave}");
        await df.ReadDeviceIdCommand.ExecuteAsync(null);
        string? serverId = null, events = null;
        if (serialFunctions)
        {
            await df.ReadServerIdCommand.ExecuteAsync(null);
            await df.ReadEventCounterCommand.ExecuteAsync(null);
            serverId = df.ServerIdText;
            events = df.EventCounterText;
        }
        return new DeviceInfoDto(df.DeviceIdObjects.ToDictionary(o => o.Name, o => o.Value), df.DeviceIdStatus, serverId, events);
    });

    // ---------- workspace & logging (local files only) ----------

    [McpServerTool(Name = "save_workspace")]
    [Description("Save all connections, polls and register display settings to a workspace file (*.gekpull.json). " +
                 "Without a path, saves to the file the workspace came from.")]
    public Task<string> SaveWorkspace(
        [Description("Absolute path of the file to write. Default: the current workspace file.")] string? path = null) => Ui(async () =>
    {
        path ??= main.WorkspacePath ?? throw new McpException("This workspace has never been saved; pass a path.");
        path = FullPath(path);
        if (!await main.SaveWorkspaceAsync(path))
            throw new McpException(main.Notice ?? "Save failed");
        main.Traffic.Note($"[MCP] save_workspace {path}");
        return path;
    });

    [McpServerTool(Name = "open_workspace")]
    [Description("Replace all connections and polls with the ones in a workspace file. Every current connection is closed first; " +
                 "the loaded connections start disconnected (use start_polling to connect).")]
    public Task<StatusDto> OpenWorkspace(
        [Description("Absolute path of a *.gekpull.json file.")] string path) => Ui(async () =>
    {
        path = FullPath(path);
        main.Traffic.Note($"[MCP] open_workspace {path}");
        if (!await main.LoadWorkspaceAsync(path))
            throw new McpException(main.Notice ?? "Open failed");
        return StatusNow();
    });

    [McpServerTool(Name = "start_csv_log")]
    [Description("Append every successful read of a poll to a CSV file: a Time column, then one column per value (continuation rows skipped), " +
                 "engineering values with the current display settings. An existing file is appended to.")]
    public Task<string> StartCsvLog(
        [Description("Absolute path of the .csv file.")] string path,
        [Description("Poll name (default: the active poll).")] string? poll = null,
        [Description("Connection name, to pick a poll by name within it.")] string? connection = null) => Ui(() =>
    {
        var p = FindPoll(poll, connection);
        path = FullPath(path);
        p.StartCsvLog(path);
        if (!p.IsLogging)
            throw new McpException(p.LogStatus ?? "Could not start logging");
        main.Traffic.Note($"[MCP] start_csv_log {p.Name} → {path}");
        return p.LogStatus!;
    });

    [McpServerTool(Name = "stop_csv_log", Idempotent = true)]
    [Description("Stop CSV logging of a poll (default: every poll that is logging) and close the file.")]
    public Task<string[]> StopCsvLog(
        [Description("Poll name (default: all polls).")] string? poll = null,
        [Description("Connection name, to pick a poll by name within it.")] string? connection = null) => Ui(() =>
    {
        var polls = poll is null ? main.AllPolls.Where(x => x.IsLogging).ToList() : [FindPoll(poll, connection)];
        foreach (var p in polls)
            p.StopCsvLog();
        main.Traffic.Note($"[MCP] stop_csv_log {poll ?? "all"}");
        return polls.Select(p => $"{p.Name}: {p.LogStatus}").ToArray();
    });

    [McpServerTool(Name = "export_register_map")]
    [Description("Write a poll's register settings (name, unit, format, byte order, length, scale, offset, decimals, alarms, " +
                 "group, comment, colours) for every register in its range to an Excel .xlsx file. Addresses are protocol addresses.")]
    public Task<string> ExportRegisterMap(
        [Description("Absolute path of the .xlsx file to write.")] string path,
        [Description("Poll name (default: the active poll).")] string? poll = null,
        [Description("Connection name, to pick a poll by name within it.")] string? connection = null) => Ui(() =>
    {
        var p = FindPoll(poll, connection);
        path = FullPath(path);
        try
        {
            var msg = p.ExportMap(path);
            main.Traffic.Note($"[MCP] export_register_map {p.Name} → {path}");
            return msg;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new McpException($"Can't write {path}: {ex.Message}");
        }
    });

    [McpServerTool(Name = "import_register_map")]
    [Description("Read register display settings for a poll from an Excel .xlsx file (columns as export_register_map writes, " +
                 "found by header; Address is required). Listed registers get the file's settings; others keep theirs. " +
                 "If any row is invalid nothing changes and every problem is returned. Changes only how values are shown.")]
    public Task<string> ImportRegisterMap(
        [Description("Absolute path of the .xlsx file.")] string path,
        [Description("Poll name (default: the active poll).")] string? poll = null,
        [Description("Connection name, to pick a poll by name within it.")] string? connection = null) => Ui(() =>
    {
        var p = FindPoll(poll, connection);
        var r = p.ImportMap(FullPath(path));
        main.Traffic.Note($"[MCP] import_register_map {p.Name} ← {path}: {r.Summary}");
        return r.Ok ? r.Summary : throw new McpException(string.Join("\n", [r.Summary, .. r.Errors]));
    });

    private static string FullPath(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new McpException($"Use an absolute path, not '{path}'.");
        return Path.GetFullPath(path);
    }

    [McpServerTool(Name = "configure_register", Idempotent = true)]
    [Description("Set how a register in a poll's range is shown: name, unit, group, comment, data format, byte order, scaling, decimals and alarm limits. " +
                 "Display only; nothing is written to the device. A 32-bit format makes the next register its continuation, a 64-bit format the next three, a String the next stringLength-1.")]
    public Task<RegisterDto> ConfigureRegister(
        [Description("Register address (must be inside the poll's range).")] int address,
        [Description("Poll name (default: the active poll).")] string? poll = null,
        [Description("Connection name, to pick a poll by name within it.")] string? connection = null,
        [Description("Display name, e.g. 'Voltage L1'.")] string? name = null,
        [Description("Unit, e.g. V, A, kWh.")] string? unit = null,
        [Description("Group (business category), e.g. 'Energy'. Empty string clears it.")] string? group = null,
        [Description("Free-text comment. Empty string clears it.")] string? comment = null,
        [Description("UInt16, Int16, Hex16, Binary16, UInt8Hi, UInt8Lo, Int8Hi, Int8Lo, Bcd16, Float16, Int32, UInt32, Float32, Bcd32, UnixTime32, Int64, UInt64, Float64, Int48, UInt48, UInt32M10, Int32M10, UInt48M10, UInt64M10 (Modicon Mod10: 4 decimal digits per register), Ipv4, Mac or String. 8-bit formats show one byte (Hi = first on the wire); String is ASCII text of stringLength registers.")] string? format = null,
        [Description("Length in registers for the String format (1-64, 2 characters each).")] int? stringLength = null,
        [Description("ABCD (big-endian, Modbus default), CDAB (word swap), BADC (byte swap) or DCBA (little-endian). Only affects 32/64-bit formats.")] string? byteOrder = null,
        [Description("Multiplier applied to the raw value, e.g. 0.1.")] double? scale = null,
        [Description("Added after scaling.")] double? offset = null,
        [Description("Decimal places to show (0-6), or -1 for automatic.")] int? decimals = null,
        [Description("Alarm when the value is below this. Use NaN to clear.")] double? alarmLow = null,
        [Description("Alarm when the value is above this. Use NaN to clear.")] double? alarmHigh = null) =>
        Ui(() =>
        {
            var p = FindPoll(poll, connection);
            var row = p.Registers.FirstOrDefault(r => r.Address == address)
                ?? throw new McpException($"Address {address} is not in {p.Name}'s range {p.StartAddress}-{p.StartAddress + p.Count - 1}.");

            if (stringLength is { } sl)
                row.StringLength = sl is >= 1 and <= RegisterDecoder.MaxStringLength ? sl : throw new McpException("stringLength must be 1-64.");
            if (format is not null)
                row.Format = Enum.TryParse<DataFormat>(format, true, out var f) ? f : throw new McpException($"Unknown format '{format}'.");
            if (byteOrder is not null)
                row.ByteOrder = Enum.TryParse<ByteOrder>(byteOrder, true, out var o) ? o : throw new McpException($"Unknown byte order '{byteOrder}'.");
            if (name is not null) row.Alias = name;
            if (unit is not null) row.Unit = unit;
            if (group is not null) row.Group = group.Length == 0 ? null : group;
            if (comment is not null) row.Comment = comment.Length == 0 ? null : comment;
            if (scale is { } sc) row.Scale = sc;
            if (offset is { } of) row.Offset = of;
            if (decimals is { } d) row.DecimalsIndex = Math.Clamp(d, -1, 6) + 1;
            if (alarmLow is { } lo) row.AlarmLow = double.IsNaN(lo) ? null : lo;
            if (alarmHigh is { } hi) row.AlarmHigh = double.IsNaN(hi) ? null : hi;

            main.Traffic.Note($"[MCP] configure_register {p.Name} {address}: {row.DisplayName} {row.Format} {row.ByteOrder} ×{row.Scale}+{row.Offset}");
            return ToDto(row);
        });

    // ---------- bus monitor (listen-only: it never transmits) ----------

    [McpServerTool(Name = "monitor_start")]
    [Description("Start the Bus Monitor: listen on a serial port wired in parallel to an RS-485 bus and decode every frame on it " +
                 "(both directions, also traffic between other devices). Receive-only: it never sends on that port. With portB " +
                 "it is a two-port tap: port is the master's line (requests), portB the slaves' line (responses), both " +
                 "receive-only. Omitted arguments keep their current values. Restarts the monitor if it is running.")]
    public Task<MonitorDto> MonitorStart(
        [Description("Serial port of the listening adapter, e.g. /dev/cu.usbserial-110 or COM4.")] string? port = null,
        [Description("Baud rate, e.g. 9600, 19200.")] int? baudRate = null,
        [Description("Parity: none, even or odd.")] string? parity = null,
        [Description("Data bits: 7 or 8.")] int? dataBits = null,
        [Description("Stop bits: 1 or 2.")] double? stopBits = null,
        [Description("rtu (default) or ascii.")] string? framing = null,
        [Description("Two-port tap: the serial port on the slaves' line (slave → master). An empty string goes back to one bus port.")] string? portB = null) =>
        Ui(async () =>
        {
            var m = main.Monitor;
            if (m.IsRunning)
            {
                await m.StopAsync();
                await WaitStopped(m);
            }
            if (port is not null)
            {
                m.RefreshPortsCommand.Execute(null);
                if (!m.Ports.Contains(port))
                    throw new McpException($"Serial port '{port}' not found. Available: {string.Join(", ", m.Ports)}");
                m.PortName = port;
            }
            if (portB is not null)
            {
                if (portB.Length == 0)
                    m.Mode = Gekpull.Services.BusTapMode.Bus;
                else
                {
                    m.RefreshPortsCommand.Execute(null);
                    if (!m.Ports.Contains(portB))
                        throw new McpException($"Serial port '{portB}' not found. Available: {string.Join(", ", m.Ports)}");
                    m.PortNameB = portB;
                    m.Mode = Gekpull.Services.BusTapMode.TwoPort;
                }
            }
            if (baudRate is { } b) m.BaudRate = b is >= 300 and <= 1_000_000 ? b : throw new McpException("baudRate must be 300-1000000");
            if (parity is not null) m.Parity = ParseParity(parity);
            if (dataBits is { } db) m.DataBits = db is 7 or 8 ? db : throw new McpException("dataBits must be 7 or 8");
            if (stopBits is { } sb) m.StopBits = ParseStopBits(sb);
            if (framing is not null)
                m.Framing = framing.Trim().ToLowerInvariant() switch
                {
                    "rtu" => FrameProtocol.Rtu,
                    "ascii" => FrameProtocol.Ascii,
                    _ => throw new McpException("framing must be rtu or ascii"),
                };
            if (string.IsNullOrWhiteSpace(m.PortName))
                throw new McpException($"No port chosen. Available: {string.Join(", ", m.Ports)}");
            if (m.IsDetecting)
                throw new McpException("Auto-detect is using the port: wait for it to finish (get_monitor) and try again.");
            main.Open(m);
            m.Start();
            if (!m.IsRunning)
                throw new McpException(m.Status); // refused before opening (e.g. the same port twice)
            // the port opens on the monitor's task: give it a moment so the status says Listening or why not
            for (int i = 0; i < 25 && m.IsRunning && !m.Status.StartsWith("Listening", StringComparison.Ordinal); i++)
                await Task.Delay(20);
            main.Traffic.Note($"[MCP] monitor_start {m.Settings.Describe()}");
            return MonitorToDto(m, 0, false);
        });

    [McpServerTool(Name = "monitor_auto_detect")]
    [Description("Find the bus's baud rate and format: the Bus Monitor listens with the common settings in turn (9600-115200 × " +
                 "8N1/8E1/8N2 for RTU, 7E1 for ASCII; about 2 s each, so up to ~40 s) and keeps the one that decodes the most " +
                 "valid frames. Receive-only. Needs a master polling on the bus. Stops a running monitor first.")]
    public Task<MonitorDto> MonitorAutoDetect(
        [Description("Serial port of the listening adapter (default: the monitor's current port).")] string? port = null) =>
        Ui(async () =>
        {
            var m = main.Monitor;
            if (m.IsRunning)
            {
                await m.StopAsync();
                await WaitStopped(m);
            }
            if (port is not null)
            {
                m.RefreshPortsCommand.Execute(null);
                if (!m.Ports.Contains(port))
                    throw new McpException($"Serial port '{port}' not found. Available: {string.Join(", ", m.Ports)}");
                m.PortName = port;
            }
            if (m.IsDetecting)
                throw new McpException("Auto-detect is already running.");
            main.Open(m);
            main.Traffic.Note($"[MCP] monitor_auto_detect {m.PortName}");
            await m.AutoDetectAsync();
            return MonitorToDto(m, 0, false);
        });

    [McpServerTool(Name = "monitor_stop")]
    [Description("Stop the Bus Monitor. The captured frames stay in its list.")]
    public Task<MonitorDto> MonitorStop() =>
        Ui(async () =>
        {
            var m = main.Monitor;
            await m.StopAsync();
            await WaitStopped(m);
            main.Traffic.Note("[MCP] monitor_stop");
            return MonitorToDto(m, 0, false);
        });

    [McpServerTool(Name = "get_monitor")]
    [Description("The Bus Monitor's state, per-slave statistics (requests, responses, exceptions, bad frames, requests with no " +
                 "response, response time min/avg/max) and its most recent frames as shown (decoded, with REQ/RSP/?/ERR). " +
                 "Times are approximate: they come from the OS and the USB adapter's buffering.")]
    public Task<MonitorDto> GetMonitor(
        [Description("How many recent frames to return (0-500, default 50).")] int count = 50,
        [Description("Only bad checksums, exceptions and garbage.")] bool problemsOnly = false) =>
        Ui(() =>
        {
            main.Monitor.Drain();
            return MonitorToDto(main.Monitor, Math.Clamp(count, 0, 500), problemsOnly);
        });

    private static async Task WaitStopped(BusMonitorViewModel m)
    {
        for (int i = 0; i < 50 && m.IsRunning; i++)
            await Task.Delay(20);
    }

    private static MonitorDto MonitorToDto(BusMonitorViewModel m, int count, bool problemsOnly)
    {
        var lines = m.Lines.Where(l => !problemsOnly || l.IsProblem).TakeLast(count)
            .Select(l => new MonitorFrameDto(l.Time, l.Dir, l.Hex, l.Decoded, l.Frame.ResponseMs is { } ms ? Math.Round(ms, 1) : null, l.IsProblem))
            .ToArray();
        var slaves = m.SlaveStats.Select(s => new MonitorSlaveDto(s.Slave, s.Requests, s.Responses, s.Exceptions, s.BadFrames, s.NoResponse,
            s.Timing.Length == 0 ? null : s.Timing)).ToArray();
        bool? State(ControlLinePort p, ControlLine l) => p.Lines.First(i => i.Line == l).State;
        var ports = m.ControlLinePorts.Select(p => new ControlLinePortDto(p.Port == BusPort.Bus ? "bus" : p.Port.ToString(),
            State(p, ControlLine.Cts), State(p, ControlLine.Dsr), State(p, ControlLine.Dcd), State(p, ControlLine.Ri))).ToArray();
        var changes = m.ControlLineLog.TakeLast(Math.Max(count, 20))
            .Select(e => new ControlLineChangeDto(e.Time, e.Port == BusPort.Bus ? "bus" : e.Port.ToString(), ControlLineLogEntry.LineName(e.Line), e.State))
            .ToArray();
        return new MonitorDto(m.IsRunning, m.Status, m.Settings.Describe(), m.Frames, m.BadFrames, m.NoResponses, m.GarbageBytes,
            m.FilterText.Length == 0 ? null : m.FilterText, slaves, lines, ports, changes);
    }
}

public sealed record MonitorDto(bool Running, string Status, string Settings, long Frames, long BadFrames, long NoResponses, long GarbageBytes,
    string? Filter, MonitorSlaveDto[] Slaves, MonitorFrameDto[] Recent, ControlLinePortDto[] ControlLines, ControlLineChangeDto[] LineChanges);

/// <summary>Input control lines of one capture port (spec 14 V-4): null = not reported by the port.</summary>
public sealed record ControlLinePortDto(string Port, bool? Cts, bool? Dsr, bool? Dcd, bool? Ri);

public sealed record ControlLineChangeDto(string Time, string Port, string Line, bool State);

public sealed record MonitorSlaveDto(int Slave, int Requests, int Responses, int Exceptions, int BadFrames, int NoResponse, string? ResponseMinAvgMax);

public sealed record MonitorFrameDto(string Time, string Dir, string Hex, string Decoded, double? ResponseMs, bool Problem);

public sealed record StatusDto(string Version, ConnectionDto[] Connections);

public sealed record ConnectionDto(string Name, bool Open, string Health, string Status, string Description,
    string Protocol, string? Port, int BaudRate, string Parity, int DataBits, string StopBits, string Host, int TcpPort, int TimeoutMs,
    PollDto[] Polls);

public sealed record PollDto(string Name, bool Active, bool Enabled, int SlaveId, int Function, string FunctionName,
    int StartAddress, int Count, int IntervalMs, long OkCount, long ErrorCount, string Health, string Status);

public sealed record RegisterDto(int Address, string Name, string? Unit, string Format, string ByteOrder,
    int Raw, double? Value, string Display, bool Alarm, bool Continuation, string? Group, string? Comment);

public sealed record ScanDto(string Summary, ProbeDto[] Answered);

public sealed record DeviceInfoDto(System.Collections.Generic.Dictionary<string, string> Identification, string? IdentificationStatus, string? ServerId, string? EventCounter);

public sealed record ProbeDto(int SlaveId, string Result, string Detail, int Ms, string? Identity = null);

public sealed record TrafficDto(string Time, string Kind, string Text, string? Note, bool Problem);
