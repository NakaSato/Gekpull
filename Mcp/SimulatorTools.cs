using System.IO;
using System;
using System.ComponentModel;
using System.IO.Ports;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using Gekpull.Models;
using Gekpull.Simulator;
using Gekpull.ViewModels;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Gekpull.Mcp;

/// <summary>
/// MCP tools for the Slave Simulator tab. Like <see cref="GekpullTools"/>, every call runs on the UI thread
/// and goes through <see cref="SimulatorViewModel"/>, so the user sees each change. These tools write only the
/// simulator's own registers (a local test device), never a real device's. Errors are thrown as McpException.
/// </summary>
[McpServerToolType]
public sealed class SimulatorTools(MainViewModel main)
{
    private static Task<T> Ui<T>(Func<T> f) => Dispatcher.UIThread.InvokeAsync(f).GetTask();
    private static Task<T> Ui<T>(Func<Task<T>> f) => Dispatcher.UIThread.InvokeAsync(f);

    [McpServerTool(Name = "sim_get_status", ReadOnly = true, Idempotent = true)]
    [Description("Slave simulator state: running/listening, transport and endpoint (TCP bind:port or serial settings), status message, " +
                 "and the simulated slaves (unit ID, register count, active generators).")]
    public Task<SimStatusDto> GetStatus([Description("Simulator network name (default: the first network).")] string? network = null) => Ui(() => Status(Net(network)));

    [McpServerTool(Name = "sim_start")]
    [Description("Start the slave simulator so a Modbus master can connect to it. Omitted arguments keep their current values " +
                 "(defaults: TCP on 127.0.0.1:1502). If it's already running it is restarted with the new settings.")]
    public Task<SimStatusDto> Start(
        [Description("tcp, udp, rtu (serial), ascii (serial), rtu-over-tcp or rtu-over-udp.")] string? transport = null,
        [Description("TCP/UDP port to listen on, 1-65535.")] int? port = null,
        [Description("TCP/UDP bind address: 127.0.0.1 (this computer only) or 0.0.0.0 (all interfaces).")] string? bindAddress = null,
        [Description("RTU: serial port, e.g. /dev/cu.usbserial-110 or COM3.")] string? serialPort = null,
        [Description("RTU: baud rate, e.g. 9600, 19200, 115200.")] int? baudRate = null,
        [Description("RTU: None, Even or Odd.")] string? parity = null,
        [Description("RTU: 7 or 8.")] int? dataBits = null,
        [Description("RTU: 1 or 2.")] int? stopBits = null,
        [Description("Serial RS-485 direction control by RTS: off, high (RTS high while sending) or low (inverted).")] string? rts = null,
        [Description("Simulator network name (default: the first network).")] string? network = null) =>
        Ui(async () =>
        {
            var sim = Net(network);
            if (sim.IsRunning)
                await sim.StopCommand.ExecuteAsync(null);

            if (transport is not null)
                sim.Transport = transport.Trim().ToLowerInvariant() switch
                {
                    "tcp" => SimTransport.Tcp,
                    "udp" => SimTransport.Udp,
                    "rtu" or "serial" => SimTransport.Rtu,
                    "ascii" => SimTransport.Ascii,
                    "rtu-over-tcp" or "rtuovertcp" => SimTransport.RtuOverTcp,
                    "rtu-over-udp" or "rtuoverudp" => SimTransport.RtuOverUdp,
                    _ => throw new McpException($"Unknown transport '{transport}': use tcp, udp, rtu, ascii, rtu-over-tcp or rtu-over-udp."),
                };
            if (port is { } p)
                sim.TcpPort = p is > 0 and < 65536 ? p : throw new McpException("port must be 1-65535");
            if (bindAddress is not null) sim.BindAddress = bindAddress;
            if (serialPort is not null)
            {
                sim.RefreshPortsCommand.Execute(null);
                if (!sim.Ports.Contains(serialPort))
                    throw new McpException($"Serial port '{serialPort}' not found. Available: {string.Join(", ", sim.Ports)}");
                sim.PortName = serialPort;
            }
            if (baudRate is { } b) sim.BaudRate = b;
            if (parity is not null)
                sim.Parity = Enum.TryParse<Parity>(parity, true, out var par) && par is Parity.None or Parity.Even or Parity.Odd
                    ? par : throw new McpException($"Unknown parity '{parity}'.");
            if (dataBits is { } db)
                sim.DataBits = db is 7 or 8 ? db : throw new McpException("dataBits must be 7 or 8");
            if (stopBits is { } sb)
                sim.StopBits = sb switch { 1 => StopBits.One, 2 => StopBits.Two, _ => throw new McpException("stopBits must be 1 or 2") };
            if (rts is not null) sim.Rts = GekpullTools.ParseRts(rts);

            sim.Start();
            if (!sim.IsRunning)
                throw new McpException($"Simulator did not start: {sim.Status}");

            // Binding happens on the background task; give it a moment so the status says Running or why not.
            for (int i = 0; i < 20 && sim.IsRunning && !sim.IsListening; i++)
                await Task.Delay(50);
            if (!sim.IsRunning)
                throw new McpException($"Simulator stopped: {sim.Status}");
            return Status(sim);
        });

    [McpServerTool(Name = "sim_stop", Idempotent = true)]
    [Description("Stop the slave simulator (closes the TCP listener or serial port; register values are kept).")]
    public Task<SimStatusDto> Stop([Description("Simulator network name (default: the first network).")] string? network = null) => Ui(async () =>
    {
        var sim = Net(network);
        if (sim.IsRunning)
            await sim.StopCommand.ExecuteAsync(null);
        return Status(sim);
    });

    [McpServerTool(Name = "sim_add_slave")]
    [Description("Add a simulated slave with its own holding (4x) and input (3x) registers, addresses 0..registerCount-1, all 0. " +
                 "If the simulator is running it restarts (connected masters must reconnect).")]
    public Task<SimStatusDto> AddSlave(
        [Description("Unit ID 1-247, unique.")] int unitId,
        [Description("Number of registers per table, 1-10000 (default 100).")] int registerCount = 100,
        [Description("Simulator network name (default: the first network).")] string? network = null) =>
        Ui(async () =>
        {
            var sim = Net(network);
            try
            {
                var slave = await sim.AddSlaveAsync(unitId, registerCount);
                sim.SelectedSlave = slave;
            }
            catch (InvalidOperationException ex)
            {
                throw new McpException(ex.Message);
            }
            sim.Status = $"[MCP] added unit {unitId} ({registerCount} registers)";
            return Status(sim);
        });

    [McpServerTool(Name = "sim_read_registers", ReadOnly = true, Idempotent = true)]
    [Description("Read the simulator's own registers as shown in its table: address, name, format, decoded value, raw word and generator. " +
                 "Continuation rows (2nd-4th word of a 32/64-bit value) are left out unless includeContinuation is true.")]
    public Task<SimRegisterDto[]> ReadRegisters(
        [Description("Unit ID of the simulated slave.")] int unitId,
        [Description("holding (4x, default) or input (3x).")] string table = "holding",
        [Description("First address (default 0).")] int start = 0,
        [Description("Number of rows, 1-500 (default 20).")] int count = 20,
        [Description("Include continuation rows.")] bool includeContinuation = false,
        [Description("Simulator network name (default: the first network).")] string? network = null) =>
        Ui(() =>
        {
            var sim = Net(network);
            var slave = Slave(sim, unitId);
            var t = ParseTable(table);
            if (count is < 1 or > 500) throw new McpException("count must be 1-500");
            return slave.RowsOf(t).Skip(Math.Max(start, 0)).Take(count)
                .Where(r => includeContinuation || !r.IsContinuation)
                .Select(r => Dto(slave, r)).ToArray();
        });

    [McpServerTool(Name = "sim_set_register", Idempotent = true)]
    [Description("Set a simulator register's value, optionally changing its format first (a 32-bit format also uses the next register, " +
                 "a 64-bit one the next three). This writes only the simulator's local test data. A generator on that register is cleared.")]
    public Task<SimRegisterDto> SetRegister(
        [Description("Unit ID of the simulated slave.")] int unitId,
        [Description("Register address (0-based).")] int address,
        [Description("Value as text: a decimal number, or 0x1A2B for hex (64-bit integers are exact); the text itself for String; seconds or 'yyyy-MM-dd HH:mm:ss' (UTC) for UnixTime32.")] string value,
        [Description("UInt16, Int16, Hex16, Binary16, UInt8Hi, UInt8Lo, Int8Hi, Int8Lo, Bcd16, Float16, Int32, UInt32, Float32, Bcd32, UnixTime32, Int64, UInt64, Float64, Int48, UInt48, UInt32M10, Int32M10, UInt48M10, UInt64M10 (Modicon Mod10: 4 decimal digits per register), Ipv4, Mac or String. Omit to keep the current format.")] string? format = null,
        [Description("Length in registers for the String format (1-64).")] int? stringLength = null,
        [Description("ABCD (big-endian, default), CDAB, BADC or DCBA. Only for 32/64-bit formats.")] string? byteOrder = null,
        [Description("holding (4x, default) or input (3x).")] string table = "holding",
        [Description("Optional display name for the register.")] string? name = null,
        [Description("Simulator network name (default: the first network).")] string? network = null) =>
        Ui(() =>
        {
            var sim = Net(network);
            var slave = Slave(sim, unitId);
            var row = Row(slave, table, address);
            if (stringLength is { } sl)
                row.StringLength = sl is >= 1 and <= RegisterDecoder.MaxStringLength ? sl : throw new McpException("stringLength must be 1-64.");
            if (format is not null)
                row.Format = Enum.TryParse<DataFormat>(format, true, out var f) ? f : throw new McpException($"Unknown format '{format}'.");
            if (byteOrder is not null)
                row.ByteOrder = Enum.TryParse<ByteOrder>(byteOrder, true, out var o) ? o : throw new McpException($"Unknown byte order '{byteOrder}'.");
            if (name is not null)
                row.Name = name;
            if (row.IsContinuation)
                throw new McpException($"Address {address} is part of a multi-register value that starts earlier; set that register, or change its format first.");
            if (row.HasGenerator)
                slave.SetGenerator(row, GeneratorSettings.None);
            if (!slave.TrySetValue(row, value, out var error))
                throw new McpException(error);
            sim.SelectedSlave = slave;
            sim.Status = $"[MCP] unit {unitId} {row.Table} {address} = {row.ValueText} ({row.Format})";
            return Dto(slave, row);
        });

    [McpServerTool(Name = "sim_set_generator", Idempotent = true)]
    [Description("Attach a value generator to a simulator register; it updates every 100 ms in the register's format. " +
                 "kind: None (stop), Ramp (Min→Max over duration), Sine (offset + amplitude·sin(2πt/duration)), Random (uniform Min..Max), " +
                 "Easing (Min→Max along an easing function over duration). Omitted parameters use the register's current generator values, else defaults.")]
    public Task<SimRegisterDto> SetGenerator(
        [Description("Unit ID of the simulated slave.")] int unitId,
        [Description("Register address (0-based); must be the first register of its value.")] int address,
        [Description("None, Ramp, Sine, Random or Easing.")] string kind,
        [Description("holding (4x, default) or input (3x).")] string table = "holding",
        [Description("Ramp/Random/Easing: lowest value.")] double? min = null,
        [Description("Ramp/Random/Easing: highest value.")] double? max = null,
        [Description("Seconds: ramp/easing duration or sine period (default 10).")] double? duration = null,
        [Description("Sine: amplitude.")] double? amplitude = null,
        [Description("Sine: offset (centre value).")] double? offset = null,
        [Description("Ramp/Easing: Increment (Min→Max) or Decrement (Max→Min).")] string? direction = null,
        [Description("Ramp/Easing: Stay (hold last value), Repeat or PingPong.")] string? end = null,
        [Description("Easing: Linear, EaseIn/EaseOut/EaseInOut + Quad, Cubic, Sine, Back, Bounce or Elastic (e.g. EaseOutElastic).")] string? function = null,
        [Description("Simulator network name (default: the first network).")] string? network = null) =>
        Ui(() =>
        {
            var sim = Net(network);
            var slave = Slave(sim, unitId);
            var row = Row(slave, table, address);
            if (row.IsContinuation)
                throw new McpException($"Address {address} is part of a multi-register value that starts earlier.");

            var g = row.Generator with
            {
                Kind = Parse<GeneratorKind>(kind, nameof(kind)),
            };
            if (g.Kind == GeneratorKind.Script)
                throw new McpException("Script generators can only be set in the app (MCP doesn't run JavaScript).");
            if (min is { } mn) g = g with { Min = mn };
            if (max is { } mx) g = g with { Max = mx };
            if (duration is { } d) g = g with { Duration = d is > 0 and <= 86400 ? d : throw new McpException("duration must be > 0 and <= 86400 s") };
            if (amplitude is { } a) g = g with { Amplitude = a };
            if (offset is { } of) g = g with { Offset = of };
            if (direction is not null) g = g with { Direction = Parse<EasingDirection>(direction, nameof(direction)) };
            if (end is not null) g = g with { End = Parse<EndBehavior>(end.Replace("-", ""), nameof(end)) };
            if (function is not null) g = g with { Function = Parse<EasingFunction>(function, nameof(function)) };

            slave.SetGenerator(row, g);
            sim.SelectedSlave = slave;
            sim.Status = $"[MCP] unit {unitId} {row.Table} {address}: {(g.IsActive ? g.Summary : "generator cleared")}";
            return Dto(slave, row);
        });

    // ---------- helpers (UI thread) ----------

    private SimStatusDto Status(SimulatorViewModel sim) => new(
        sim.IsRunning, sim.IsListening, sim.StateText, sim.Status, sim.Transport.ToString(),
        sim.IsNetwork
            ? $"{sim.BindAddress}:{sim.TcpPort}"
            : $"{sim.PortName} {sim.BaudRate} {sim.DataBits}{sim.Parity.ToString()[0]}{(sim.StopBits == StopBits.Two ? 2 : 1)}",
        sim.Slaves.Select(s => new SimSlaveDto(s.UnitId, s.RegisterCount,
            s.HoldingRows.Concat(s.InputRows).Count(r => r.HasGenerator && !r.IsContinuation))).ToArray(),
        sim.Name, [.. main.Simulators.Select(n => n.Name)]);

    private SimulatorViewModel Net(string? network) => main.FindSimulator(network)
        ?? throw new McpException($"No simulator network named '{network}'. Networks: {string.Join(", ", main.Simulators.Select(n => n.Name))}");

    [McpServerTool(Name = "sim_add_network")]
    [Description("Add another simulator network: its own tab, transport, port and slaves (unit 1 with 100 registers), stopped. " +
                 "Give it a name to address it with the other sim_* tools' network argument; the next free TCP port is chosen.")]
    public Task<SimStatusDto> AddNetwork([Description("Name for the network (default: Simulator N).")] string? name = null) => Ui(() =>
    {
        if (name is not null && main.FindSimulator(name) is not null)
            throw new McpException($"There is already a network named '{name}'.");
        var sim = main.AddSimulatorNetwork(open: true);
        if (!string.IsNullOrWhiteSpace(name))
            sim.Name = name.Trim();
        sim.Status = $"[MCP] network {sim.Name} added";
        return Status(sim);
    });

    [McpServerTool(Name = "sim_remove_network")]
    [Description("Stop and remove a simulator network and its slaves. The last network can't be removed.")]
    public Task<string> RemoveNetwork([Description("Name of the network.")] string network) => Ui(async () =>
    {
        var sim = Net(network);
        if (main.Simulators.Count <= 1)
            throw new McpException("The last simulator network can't be removed.");
        await main.RemoveSimulatorNetworkAsync(sim);
        return $"Removed {sim.Name}. Networks: {string.Join(", ", main.Simulators.Select(n => n.Name))}";
    });

    [McpServerTool(Name = "sim_set_identity")]
    [Description("Set what a simulated slave reports for FC43/14 Read Device Identification, FC17 Report Server ID and " +
                 "FC07 Read Exception Status. Omitted arguments keep their current values. Changes only the simulator.")]
    public Task<SimIdentityDto> SetIdentity(
        [Description("Unit ID of the simulated slave.")] int unitId,
        [Description("Object 0, VendorName.")] string? vendorName = null,
        [Description("Object 1, ProductCode.")] string? productCode = null,
        [Description("Object 2, MajorMinorRevision.")] string? revision = null,
        [Description("Object 3, VendorUrl (empty = not reported).")] string? vendorUrl = null,
        [Description("Object 4, ProductName.")] string? productName = null,
        [Description("Object 5, ModelName.")] string? modelName = null,
        [Description("Object 6, UserApplicationName (empty = not reported).")] string? userApplicationName = null,
        [Description("FC17 server ID 0-255, or -1 to report the unit ID.")] int? serverId = null,
        [Description("FC17 run indicator: true = ON.")] bool? running = null,
        [Description("FC07 exception status byte, 0-255.")] int? exceptionStatus = null,
        [Description("Simulator network name (default: the first network).")] string? network = null) => Ui(() =>
    {
        var sim = Net(network);
        var s = Slave(sim, unitId);
        foreach (var v in new[] { vendorName, productCode, revision, vendorUrl, productName, modelName, userApplicationName })
            if (v is { Length: > 245 })
                throw new McpException("Identity texts are at most 245 characters.");
        if (serverId is < -1 or > 255) throw new McpException("serverId must be -1 or 0-255");
        if (exceptionStatus is < 0 or > 255) throw new McpException("exceptionStatus must be 0-255");
        if (vendorName is not null) s.VendorName = vendorName;
        if (productCode is not null) s.ProductCode = productCode;
        if (revision is not null) s.Revision = revision;
        if (vendorUrl is not null) s.VendorUrl = vendorUrl;
        if (productName is not null) s.ProductName = productName;
        if (modelName is not null) s.ModelName = modelName;
        if (userApplicationName is not null) s.UserApplicationName = userApplicationName;
        if (serverId is { } id) s.ServerId = id < 0 ? null : (byte)id;
        if (running is { } r) s.RunIndicator = r;
        if (exceptionStatus is { } es) s.ExceptionStatus = (byte)es;
        sim.SelectedSlave = s;
        sim.Status = $"[MCP] identity of unit {unitId} set";
        return Identity(s);
    });

    [McpServerTool(Name = "sim_export_excel")]
    [Description("Write a simulated slave's map to an Excel .xlsx file: every holding and input register (table, address, " +
                 "name, format, byte order, length, value, comment, colours) and the coils/discrete inputs that are on.")]
    public Task<string> ExportExcel(
        [Description("Unit ID of the simulated slave.")] int unitId,
        [Description("Absolute path of the .xlsx file to write.")] string path,
        [Description("Simulator network name (default: the first network).")] string? network = null) => Ui(() =>
    {
        var sim = Net(network);
        var s = Slave(sim, unitId);
        try
        {
            return s.ExportMap(FullPath(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new McpException($"Can't write {path}: {ex.Message}");
        }
    });

    [McpServerTool(Name = "sim_import_excel")]
    [Description("Load a simulated slave's map from an Excel .xlsx file (columns as sim_export_excel writes, found by header; " +
                 "Table and Address are required). Listed registers get the file's settings and value, listed coils/inputs are " +
                 "switched; the rest is kept. If any row is invalid nothing changes and every problem is returned. Changes only the simulator.")]
    public Task<string> ImportExcel(
        [Description("Unit ID of the simulated slave.")] int unitId,
        [Description("Absolute path of the .xlsx file.")] string path,
        [Description("Simulator network name (default: the first network).")] string? network = null) => Ui(() =>
    {
        var sim = Net(network);
        var s = Slave(sim, unitId);
        var r = s.ImportMap(FullPath(path));
        sim.SelectedSlave = s;
        sim.Status = "[MCP] " + r.Summary;
        return r.Ok ? r.Summary : throw new McpException(string.Join("\n", [r.Summary, .. r.Errors]));
    });

    private static string FullPath(string path) =>
        Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : throw new McpException($"Use an absolute path, not '{path}'.");

    [McpServerTool(Name = "sim_set_bits")]
    [Description("Switch coils (0x) or discrete inputs (1x) of a simulated slave on or off, starting at an address, and " +
                 "return which bits of the table are on. Changes only the simulator.")]
    public Task<string> SetBits(
        [Description("Unit ID of the simulated slave.")] int unitId,
        [Description("coils or discrete.")] string table,
        [Description("First address (0-based).")] int address,
        [Description("Values from that address on, e.g. [true, false, true].")] bool[] values,
        [Description("Simulator network name (default: the first network).")] string? network = null) => Ui(() =>
    {
        var sim = Net(network);
        var s = Slave(sim, unitId);
        var bits = table.Trim().ToLowerInvariant() switch
        {
            "coils" or "coil" or "0x" => s.Store.Coils,
            "discrete" or "discreteinputs" or "discrete_inputs" or "inputs" or "1x" => s.Store.DiscreteInputs,
            _ => throw new McpException($"Unknown table '{table}': use coils or discrete."),
        };
        if (values.Length == 0 || address < 0 || address + values.Length > bits.Count)
            throw new McpException($"Addresses {address}..{address + values.Length - 1} are outside 0..{bits.Count - 1}.");
        bits.Set(address, values);
        s.RefreshBits();
        sim.SelectedSlave = s;
        var on = bits.Snapshot(0, bits.Count).Select((b, i) => b ? i : -1).Where(i => i >= 0).ToArray();
        sim.Status = $"[MCP] unit {unitId} {bits.Table}: {values.Length} bit(s) set from {address}";
        return on.Length == 0 ? $"Unit {unitId} {bits.Table}: all off" : $"Unit {unitId} {bits.Table} on: {string.Join(", ", on)}";
    });

    [McpServerTool(Name = "sim_set_faults")]
    [Description("Make a simulated slave misbehave, to test how a master copes: delay its answers, drop 1 request in N, " +
                 "answer with a forced exception (for an address range, or every request), or corrupt the CRC/LRC of its " +
                 "answers. Omitted arguments keep their current values; clear=true removes every fault first. Changes only the simulator.")]
    public Task<string> SetFaults(
        [Description("Unit ID of the simulated slave.")] int unitId,
        [Description("Remove all faults before applying the other arguments.")] bool clear = false,
        [Description("Response delay in ms, 0-10000.")] int? delayMs = null,
        [Description("Drop every Nth request: 0 = never, 1 = all.")] int? dropEvery = null,
        [Description("Forced exception code (1-4, 5, 6, 8, 10, 11); 0 = off.")] int? exceptionCode = null,
        [Description("First address that gets the exception; -1 = no lower limit. With both limits unset, every request gets it.")] int? exceptionFrom = null,
        [Description("Last address that gets the exception; -1 = no upper limit.")] int? exceptionTo = null,
        [Description("Corrupt the checksum of answers (MBAP framing: a wrong length field).")] bool? corruptChecksum = null,
        [Description("Simulator network name (default: the first network).")] string? network = null) => Ui(() =>
    {
        var sim = Net(network);
        var s = Slave(sim, unitId);
        if (delayMs is < 0 or > SlaveFaults.MaxDelayMs) throw new McpException("delayMs must be 0-10000");
        if (dropEvery is < 0) throw new McpException("dropEvery must be 0 or more");
        if (exceptionCode is < 0 or > 255) throw new McpException("exceptionCode must be 0-255");
        if (exceptionFrom is < -1 or > 65535 || exceptionTo is < -1 or > 65535) throw new McpException("addresses must be -1 or 0-65535");
        if (clear)
            s.ApplyFaults(new SlaveFaults());
        var f = s.CurrentFaults;
        if (delayMs is { } d) f = f with { DelayMs = d };
        if (dropEvery is { } n) f = f with { DropEvery = n };
        if (exceptionCode is { } c) f = f with { ExceptionCode = (byte)c };
        if (exceptionFrom is { } a) f = f with { ExceptionFrom = a < 0 ? null : (ushort)a };
        if (exceptionTo is { } b) f = f with { ExceptionTo = b < 0 ? null : (ushort)b };
        if (corruptChecksum is { } cc) f = f with { CorruptChecksum = cc };
        s.ApplyFaults(f);
        sim.SelectedSlave = s;
        sim.Status = $"[MCP] unit {unitId}: {f.Summary}";
        return $"Unit {unitId}: {f.Summary}";
    });

    [McpServerTool(Name = "sim_get_counters", ReadOnly = true)]
    [Description("A simulated slave's identity and its FC08/FC11 counters: bus messages, comm errors (bad CRC), exceptions, " +
                 "slave messages, no-response count, comm events, and whether it is in listen-only mode (after FC08/04).")]
    public Task<SimIdentityDto> GetCounters([Description("Unit ID of the simulated slave.")] int unitId,
        [Description("Simulator network name (default: the first network).")] string? network = null) =>
        Ui(() => Identity(Slave(Net(network), unitId)));

    private static SimIdentityDto Identity(SimSlaveViewModel s)
    {
        var c = s.Store.Counters;
        var id = s.Store.Identity;
        return new SimIdentityDto(s.UnitId, id.VendorName, id.ProductCode, id.Revision, id.VendorUrl, id.ProductName, id.ModelName,
            id.UserApplicationName, id.ServerId ?? s.UnitId, id.RunIndicator, id.ExceptionStatus,
            new SimCountersDto(c.BusMessages, c.CommErrors, c.Exceptions, c.SlaveMessages, c.NoResponse, c.Events, c.ListenOnly),
            [.. s.Store.FileRecords.Files().Select(f => (int)f)]);
    }

    private static SimSlaveViewModel Slave(SimulatorViewModel sim, int unitId) => sim.FindSlave(unitId)
        ?? throw new McpException($"No simulated slave with unit ID {unitId}. Slaves: {string.Join(", ", sim.Slaves.Select(s => s.UnitId))}");

    private static SimRegisterViewModel Row(SimSlaveViewModel slave, string table, int address) =>
        slave.Row(ParseTable(table), address)
        ?? throw new McpException($"Address {address} is outside 0..{slave.RegisterCount - 1} for unit {slave.UnitId}.");

    private static SimTable ParseTable(string table) => table.Trim().ToLowerInvariant() switch
    {
        "holding" or "4x" or "hr" or "holdingregisters" => SimTable.HoldingRegisters,
        "input" or "3x" or "ir" or "inputregisters" => SimTable.InputRegisters,
        _ => throw new McpException($"Unknown table '{table}': use holding or input."),
    };

    private static T Parse<T>(string text, string what) where T : struct, Enum =>
        Enum.TryParse<T>(text.Trim(), true, out var v) && Enum.IsDefined(v)
            ? v
            : throw new McpException($"Unknown {what} '{text}'. Use one of: {string.Join(", ", Enum.GetNames<T>())}.");

    private static SimRegisterDto Dto(SimSlaveViewModel slave, SimRegisterViewModel r)
    {
        int n = r.IsContinuation ? 1 : r.WordCount;
        var words = slave.Store.Registers(r.Table).Snapshot(r.Address, n);
        return new SimRegisterDto(slave.UnitId, r.Table == SimTable.InputRegisters ? "input" : "holding", r.Address,
            string.IsNullOrWhiteSpace(r.Name) ? $"Reg {r.Address}" : r.Name,
            r.Format.ToString(), r.ByteOrder.ToString(), r.ValueText, words.Select(w => (int)w).ToArray(),
            r.HasGenerator ? r.Generator.Summary : null, r.IsContinuation);
    }
}

public sealed record SimSlaveDto(int UnitId, int RegisterCount, int ActiveGenerators);

public sealed record SimCountersDto(long BusMessages, long CommErrors, long Exceptions, long SlaveMessages, long NoResponse,
    long CommEvents, bool ListenOnly);

public sealed record SimIdentityDto(int UnitId, string VendorName, string ProductCode, string Revision, string VendorUrl,
    string ProductName, string ModelName, string UserApplicationName, int ServerId, bool Running, int ExceptionStatus,
    SimCountersDto Counters, int[] FilesWritten);

public sealed record SimStatusDto(bool Running, bool Listening, string State, string Status, string Transport, string Endpoint, SimSlaveDto[] Slaves,
    string Network, string[] Networks);

public sealed record SimRegisterDto(int UnitId, string Table, int Address, string Name, string Format, string ByteOrder,
    string Value, int[] Words, string? Generator, bool Continuation);
