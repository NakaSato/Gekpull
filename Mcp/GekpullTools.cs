using System;
using System.ComponentModel;
using System.IO.Ports;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using Gekpull.Models;
using Gekpull.ViewModels;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Gekpull.Mcp;

/// <summary>
/// MCP tools. Every call runs on the UI thread (Dispatcher.UIThread.InvokeAsync) and goes
/// through the same view models as the user, so the screen always shows what the AI did.
/// Control actions are also written to the Traffic log as "[MCP] ..." lines.
/// No tool writes to device registers. Errors meant for the client are thrown as McpException
/// (the SDK hides the message of any other exception type).
/// </summary>
[McpServerToolType]
public sealed class GekpullTools(MainViewModel main)
{
    private ModbusPollViewModel Poll => main.Poll;

    private static Task<T> Ui<T>(Func<T> f) => Dispatcher.UIThread.InvokeAsync(f).GetTask();
    private static Task<T> Ui<T>(Func<Task<T>> f) => Dispatcher.UIThread.InvokeAsync(f);

    // ---------- read ----------

    [McpServerTool(Name = "get_status", ReadOnly = true, Idempotent = true)]
    [Description("Polling state and settings: protocol (rtu, ascii, tcp, rtu-over-tcp, rtu-over-udp), serial port/baud/data bits/parity/stop bits " +
                 "or host/TCP port, function (1-4), slave ID, start address, count, interval, OK/error counters and the last status message.")]
    public Task<StatusDto> GetStatus() => Ui(StatusNow);

    private StatusDto StatusNow()
    {
        var c = Poll.CurrentConnection;
        return new StatusDto(
            Poll.IsPolling, Poll.PortName, Poll.BaudRate, Poll.SlaveId, Poll.StartAddress, Poll.Count,
            Poll.IntervalMs, Poll.OkCount, Poll.ErrorCount, Poll.Status,
            $"{FunctionText(Poll.Function)}, {c.Describe()}",
            ProtocolName(Poll.ConnectionKind), Poll.Host, Poll.TcpPort, Poll.Parity.ToString().ToLowerInvariant(),
            Poll.DataBits, ConnectionSettings.StopBitsText(Poll.StopBits), (int)Poll.Function, Poll.TimeoutMs);
    }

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
        ConnectionKind.RtuOverTcp => "rtu-over-tcp",
        ConnectionKind.RtuOverUdp => "rtu-over-udp",
        _ => "rtu",
    };

    private static ConnectionKind ParseProtocol(string p) => p.Trim().ToLowerInvariant().Replace('_', '-').Replace(' ', '-') switch
    {
        "rtu" or "rtu-serial" or "serial" => ConnectionKind.RtuSerial,
        "ascii" or "ascii-serial" => ConnectionKind.AsciiSerial,
        "tcp" or "modbus-tcp" => ConnectionKind.Tcp,
        "rtu-over-tcp" or "rtutcp" or "rtu-tcp" => ConnectionKind.RtuOverTcp,
        "rtu-over-udp" or "rtuudp" or "rtu-udp" or "udp" => ConnectionKind.RtuOverUdp,
        _ => throw new McpException($"Unknown protocol '{p}'. Use rtu, ascii, tcp, rtu-over-tcp or rtu-over-udp."),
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
    [Description("The live register table from the last successful poll. Each row: address, name, unit, format, byte order, raw 16-bit value, " +
                 "decoded+scaled value, display text and alarm flag. Rows that are the 2nd-4th word of a 32/64-bit value have continuation=true.")]
    public Task<RegisterDto[]> ReadRegisters(
        [Description("Optional: only return rows whose name contains this text (case-insensitive).")] string? nameFilter = null,
        [Description("Include continuation rows (default false).")] bool includeContinuation = false) =>
        Ui(() => Poll.Registers
            .Where(r => includeContinuation || !r.IsContinuation)
            .Where(r => string.IsNullOrEmpty(nameFilter) || r.DisplayName.Contains(nameFilter, StringComparison.OrdinalIgnoreCase))
            .Select(r => new RegisterDto(r.Address, r.DisplayName, r.Unit, r.Format.ToString(), r.ByteOrder.ToString(),
                r.Raw, r.Value, r.Display, r.IsAlarm, r.IsContinuation))
            .ToArray());

    [McpServerTool(Name = "get_traffic", ReadOnly = true)]
    [Description("Recent raw Modbus frames (hex; ASCII frames as text) from the Traffic log. Note holds the checksum/header check (CRC, LRC or MBAP) " +
                 "and the decoded request/response (function, slave, address, quantity, values, exception), plus timeouts and connection messages.")]
    public Task<TrafficDto[]> GetTraffic(
        [Description("How many of the newest lines to return (1-2000, default 50).")] int last = 50,
        [Description("Only lines that are errors, CRC failures or exception responses.")] bool problemsOnly = false) =>
        Ui(() => main.Traffic.Snapshot(last, problemsOnly)
            .Select(l => new TrafficDto(l.Time, l.KindText, l.Text, l.Note, l.IsProblem))
            .ToArray());

    // ---------- control ----------

    [McpServerTool(Name = "start_polling", Destructive = false)]
    [Description("Start polling (read only: FC01 coils, FC02 discrete inputs, FC03 holding registers or FC04 input registers) over " +
                 "Modbus RTU or ASCII on a serial port, Modbus TCP, or RTU over TCP/UDP. Omitted arguments keep their current values. " +
                 "If already polling, polling is restarted with the new settings.")]
    public Task<StatusDto> StartPolling(
        [Description("Serial port, e.g. /dev/cu.usbserial-110 or COM3. See list_serial_ports. Serial protocols only.")] string? port = null,
        [Description("Baud rate, e.g. 9600, 19200, 38400, 57600, 115200.")] int? baudRate = null,
        [Description("Slave ID 1-247 (0 = broadcast; Modbus TCP unit ID 0-255).")] int? slaveId = null,
        [Description("First address (0-based protocol address).")] int? startAddress = null,
        [Description("Number of registers (1-125) or of coils/inputs (1-2000).")] int? count = null,
        [Description("Poll interval in ms, 100-60000.")] int? intervalMs = null,
        [Description("rtu (serial), ascii (serial), tcp (Modbus TCP), rtu-over-tcp (serial-to-Ethernet gateway) or rtu-over-udp.")] string? protocol = null,
        [Description("Host name or IP address, for tcp / rtu-over-tcp / rtu-over-udp.")] string? host = null,
        [Description("TCP/UDP port (default 502).")] int? tcpPort = null,
        [Description("Serial parity: none, even, odd, mark or space.")] string? parity = null,
        [Description("Serial data bits: 7 or 8.")] int? dataBits = null,
        [Description("Serial stop bits: 1, 1.5 or 2.")] double? stopBits = null,
        [Description("Read function: 1/coils, 2/discrete, 3/holding (default), 4/input.")] string? function = null,
        [Description("Response timeout in ms, 50-30000.")] int? timeoutMs = null) =>
        Ui(async () =>
        {
            if (startAddress is < 0 or > 65535) throw new McpException("startAddress must be 0-65535");
            if (tcpPort is < 1 or > 65535) throw new McpException("tcpPort must be 1-65535");
            if (dataBits is not (null or 7 or 8)) throw new McpException("dataBits must be 7 or 8");
            if (timeoutMs is < 50 or > 30000) throw new McpException("timeoutMs must be 50-30000");
            ConnectionKind? kind = protocol is null ? null : ParseProtocol(protocol);
            int maxSlave = (kind ?? Poll.ConnectionKind) == ConnectionKind.Tcp ? 255 : 247; // TCP unit IDs may be 255
            if (slaveId is { } sid && (sid < 0 || sid > maxSlave)) throw new McpException($"slaveId must be 0-{maxSlave}");
            Parity? par = parity is null ? null : ParseParity(parity);
            StopBits? sb = stopBits is { } sbv ? ParseStopBits(sbv) : null;
            PollFunction fn = function is null ? Poll.Function : ParseFunction(function);
            int max = PollSettings.MaxCount(fn);
            if (count is { } cnt && (cnt < 1 || cnt > max)) throw new McpException($"count must be 1-{max} for {FunctionText(fn)}");

            if (Poll.IsPolling)
                await Poll.StopCommand.ExecuteAsync(null);

            // protocol first: switching to ASCII may preset 7E1, explicit serial options below override it
            if (kind is { } k) Poll.ConnectionKind = k;
            if (par is { } pv) Poll.Parity = pv;
            if (dataBits is { } db) Poll.DataBits = db;
            if (sb is { } sbs) Poll.StopBits = sbs;
            if (host is not null) Poll.Host = host;
            if (tcpPort is { } tp) Poll.TcpPort = tp;
            if (timeoutMs is { } to) Poll.TimeoutMs = to;
            Poll.Function = fn;

            if (port is not null && Poll.IsSerial)
            {
                Poll.RefreshPortsCommand.Execute(null);
                if (!Poll.Ports.Contains(port))
                    throw new McpException($"Serial port '{port}' not found. Available: {string.Join(", ", Poll.Ports)}");
                Poll.PortName = port;
            }
            if (baudRate is { } b) Poll.BaudRate = b;
            if (slaveId is { } s) Poll.SlaveId = (byte)s;
            if (startAddress is { } a) Poll.StartAddress = (ushort)a;
            if (count is { } c) Poll.Count = (ushort)c;
            if (intervalMs is { } i) Poll.IntervalMs = i;

            main.Traffic.Note($"[MCP] start_polling {Poll.CurrentConnection.Describe()} slave {Poll.SlaveId} FC{(int)Poll.Function:D2} @{Poll.StartAddress} x{Poll.Count} / {Poll.IntervalMs} ms");
            Poll.StartCommand.Execute(null);
            if (!Poll.IsPolling)
                throw new McpException($"Polling did not start: {Poll.Status}");
            return StatusNow();
        });

    [McpServerTool(Name = "stop_polling", Idempotent = true)]
    [Description("Stop polling and close the serial port.")]
    public Task<StatusDto> StopPolling() => Ui(async () =>
    {
        main.Traffic.Note("[MCP] stop_polling");
        if (Poll.IsPolling)
            await Poll.StopCommand.ExecuteAsync(null);
        return StatusNow();
    });

    [McpServerTool(Name = "configure_register", Idempotent = true)]
    [Description("Set how a register in the current range is shown: name, unit, data format, byte order, scaling, decimals and alarm limits. " +
                 "Display only; nothing is written to the device. A 32-bit format makes the next register its continuation, a 64-bit format the next three.")]
    public Task<RegisterDto> ConfigureRegister(
        [Description("Register address (must be inside the current polled range).")] int address,
        [Description("Display name, e.g. 'Voltage L1'.")] string? name = null,
        [Description("Unit, e.g. V, A, kWh.")] string? unit = null,
        [Description("UInt16, Int16, Hex16, Binary16, Int32, UInt32, Float32, Int64, UInt64 or Float64.")] string? format = null,
        [Description("ABCD (big-endian, Modbus default), CDAB (word swap), BADC (byte swap) or DCBA (little-endian). Only affects 32/64-bit formats.")] string? byteOrder = null,
        [Description("Multiplier applied to the raw value, e.g. 0.1.")] double? scale = null,
        [Description("Added after scaling.")] double? offset = null,
        [Description("Decimal places to show (0-6), or -1 for automatic.")] int? decimals = null,
        [Description("Alarm when the value is below this. Use NaN to clear.")] double? alarmLow = null,
        [Description("Alarm when the value is above this. Use NaN to clear.")] double? alarmHigh = null) =>
        Ui(() =>
        {
            var row = Poll.Registers.FirstOrDefault(r => r.Address == address)
                ?? throw new McpException($"Address {address} is not in the polled range {Poll.StartAddress}-{Poll.StartAddress + Poll.Count - 1}.");

            if (format is not null)
                row.Format = Enum.TryParse<DataFormat>(format, true, out var f) ? f : throw new McpException($"Unknown format '{format}'.");
            if (byteOrder is not null)
                row.ByteOrder = Enum.TryParse<ByteOrder>(byteOrder, true, out var o) ? o : throw new McpException($"Unknown byte order '{byteOrder}'.");
            if (name is not null) row.Alias = name;
            if (unit is not null) row.Unit = unit;
            if (scale is { } sc) row.Scale = sc;
            if (offset is { } of) row.Offset = of;
            if (decimals is { } d) row.DecimalsIndex = Math.Clamp(d, -1, 6) + 1;
            if (alarmLow is { } lo) row.AlarmLow = double.IsNaN(lo) ? null : lo;
            if (alarmHigh is { } hi) row.AlarmHigh = double.IsNaN(hi) ? null : hi;

            main.Traffic.Note($"[MCP] configure_register {address}: {row.DisplayName} {row.Format} {row.ByteOrder} ×{row.Scale}+{row.Offset}");
            return new RegisterDto(row.Address, row.DisplayName, row.Unit, row.Format.ToString(), row.ByteOrder.ToString(),
                row.Raw, row.Value, row.Display, row.IsAlarm, row.IsContinuation);
        });
}

public sealed record StatusDto(bool Polling, string? Port, int BaudRate, int SlaveId, int StartAddress, int Count,
    int IntervalMs, long OkCount, long ErrorCount, string Status, string Mode,
    string Protocol, string Host, int TcpPort, string Parity, int DataBits, string StopBits, int Function, int TimeoutMs);

public sealed record RegisterDto(int Address, string Name, string? Unit, string Format, string ByteOrder,
    int Raw, double? Value, string Display, bool Alarm, bool Continuation);

public sealed record TrafficDto(string Time, string Kind, string Text, string? Note, bool Problem);
