using System;
using System.ComponentModel;
using System.Globalization;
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
/// MCP tools for the Serial Pass-through document (spec 14 CAP-3). Every call runs on the UI thread through
/// <see cref="SerialPassThroughViewModel"/>, so the user sees what the AI did, and control actions are noted in the
/// Traffic log as "[MCP] ...". The pass-through only forwards the bytes the user's own application sends to the device
/// (and the device's answers back) and never originates any, so these tools are within the rule that no MCP tool writes
/// to a real device. There is deliberately no tool that sends bytes through it.
/// </summary>
[McpServerToolType]
public sealed class SerialPassThroughTools(MainViewModel main)
{
    private static Task<T> Ui<T>(Func<T> f) => Dispatcher.UIThread.InvokeAsync(f).GetTask();
    private static Task<T> Ui<T>(Func<Task<T>> f) => Dispatcher.UIThread.InvokeAsync(f);

    [McpServerTool(Name = "serial_passthrough_start")]
    [Description("Start the Serial Pass-through: open the device's real serial port and a virtual serial port for the " +
                 "application (on macOS/Linux a pseudo-terminal Gekpull creates; its path is returned as applicationPath and " +
                 "the user points the SCADA/HMI/master at it; on Windows Gekpull's end of a com0com pair given as applicationPort). " +
                 "Every byte is forwarded unchanged both ways and decoded, with direction known for certain. It never " +
                 "originates bytes of its own: it only forwards what the user's application sends, so it doesn't write to the " +
                 "device by itself. Restarts the pass-through if it is running.")]
    public Task<SerialPassThroughDto> Start(
        [Description("The device's serial port, e.g. COM3, /dev/ttyUSB0 or /dev/cu.usbserial-1410 (see list_serial_ports).")] string devicePort,
        [Description("Baud rate (default 9600).")] int baudRate = 9600,
        [Description("none (default), even or odd.")] string parity = "none",
        [Description("7 or 8 (default 8).")] int dataBits = 8,
        [Description("1 (default) or 2.")] int stopBits = 1,
        [Description("rtu (default) or ascii: how the frames are split and decoded (the bytes are relayed unchanged either way).")] string framing = "rtu",
        [Description("RS-485 direction control on the device port: off (default), high (RTS high while sending) or low (inverted).")] string rts = "off",
        [Description("Only for an existing virtual pair (required on Windows): Gekpull's end of it, e.g. COM20 of com0com's COM20 ↔ COM21. Leave out on macOS/Linux to have Gekpull create a virtual port.")] string? applicationPort = null) =>
        Ui(async () =>
        {
            if (string.IsNullOrWhiteSpace(devicePort)) throw new McpException("devicePort is required");
            if (baudRate is < 50 or > 4_000_000) throw new McpException("baudRate is out of range");
            if (dataBits is not (7 or 8)) throw new McpException("dataBits must be 7 or 8");
            var par = parity.Trim().ToLowerInvariant() switch
            {
                "none" or "n" => Parity.None,
                "even" or "e" => Parity.Even,
                "odd" or "o" => Parity.Odd,
                _ => throw new McpException("parity must be none, even or odd"),
            };
            var stop = stopBits switch { 1 => StopBits.One, 2 => StopBits.Two, _ => throw new McpException("stopBits must be 1 or 2") };
            var fp = framing.Trim().ToLowerInvariant() switch
            {
                "rtu" => FrameProtocol.Rtu,
                "ascii" => FrameProtocol.Ascii,
                _ => throw new McpException("framing must be rtu or ascii"),
            };
            var rtsMode = rts.Trim().ToLowerInvariant() switch
            {
                "off" or "" => RtsControl.Off,
                "high" or "highwhilesending" => RtsControl.HighWhileSending,
                "low" or "lowwhilesending" or "inverted" => RtsControl.LowWhileSending,
                _ => throw new McpException("rts must be off, high or low"),
            };
            if (applicationPort is null && !SerialPassThroughViewModel.CanCreatePty)
                throw new McpException("On this system Gekpull can't create a virtual port: install com0com and pass Gekpull's end of the pair as applicationPort.");
            var p = main.SerialPassThrough;
            if (p.IsRunning)
            {
                await p.StopAsync();
                await WaitStopped(p);
            }
            p.DevicePort = devicePort.Trim();
            if (!p.Ports.Contains(p.DevicePort))
                p.Ports.Add(p.DevicePort);
            p.BaudRate = baudRate;
            p.Parity = par;
            p.DataBits = dataBits;
            p.StopBits = stop;
            p.Framing = fp;
            p.Rts = rtsMode;
            p.UsePty = applicationPort is null;
            p.ApplicationPort = applicationPort?.Trim();
            main.Open(p);
            p.Start();
            if (!p.IsRunning)
                throw new McpException(p.Status);
            main.Traffic.Note($"[MCP] serial_passthrough_start {p.Settings.Describe()} app={p.ApplicationPath}");
            return ToDto(p, 0, null, false);
        });

    [McpServerTool(Name = "serial_passthrough_stop")]
    [Description("Stop the Serial Pass-through: closes the device port and the virtual port. The relayed frames and the " +
                 "recording stay in the document.")]
    public Task<SerialPassThroughDto> Stop() =>
        Ui(async () =>
        {
            var p = main.SerialPassThrough;
            await p.StopAsync();
            await WaitStopped(p);
            main.Traffic.Note("[MCP] serial_passthrough_stop");
            return ToDto(p, 0, null, false);
        });

    [McpServerTool(Name = "get_serial_passthrough", ReadOnly = true, Idempotent = true)]
    [Description("The Serial Pass-through's state: running, settings, the path the application must open, whether the " +
                 "application has it open and whether the device port is open, per-slave statistics (requests, responses, " +
                 "exceptions, bad frames, no response, response time min/avg/max), the connection log and its most recent " +
                 "frames (decoded, REQ/RSP/ERR, with the device's response time). Read-only.")]
    public Task<SerialPassThroughDto> Get(
        [Description("How many recent frames to return (0-500, default 50).")] int count = 50,
        [Description("Only frames after this time in seconds (the time of the last frame you saw), to poll for new ones.")] double? since = null,
        [Description("Only bad checksums, exceptions and bytes that are no frame.")] bool problemsOnly = false) =>
        Ui(() =>
        {
            main.SerialPassThrough.Drain();
            return ToDto(main.SerialPassThrough, Math.Clamp(count, 0, 500), since, problemsOnly);
        });

    private static async Task WaitStopped(SerialPassThroughViewModel p)
    {
        for (int i = 0; i < 150 && p.IsRunning; i++)
            await Task.Delay(20);
    }

    private static SerialPassThroughDto ToDto(SerialPassThroughViewModel p, int count, double? since, bool problemsOnly)
    {
        var inv = CultureInfo.InvariantCulture;
        var lines = p.Lines
            .Where(l => !problemsOnly || l.IsProblem)
            .Where(l => since is not { } s || double.Parse(l.Time, inv) > s)
            .TakeLast(count)
            .Select(l => new SerialPassFrameDto(l.Time, l.Dir, l.Hex, l.Decoded,
                l.Frame.ResponseMs is { } ms ? Math.Round(ms, 1) : null, l.IsProblem))
            .ToArray();
        var units = p.UnitStats.Select(s => new SerialPassSlaveDto(s.Slave, s.Requests, s.Responses, s.Exceptions, s.BadFrames, s.NoResponse,
            s.Timing.Length == 0 ? null : s.Timing)).ToArray();
        return new SerialPassThroughDto(p.IsRunning, p.Status, p.Settings.Describe(), p.Framing == FrameProtocol.Ascii ? "ascii" : "rtu",
            p.ApplicationPath, p.ApplicationConnected, p.DeviceOpen, p.Frames, p.Problems, p.CaptureName, units, [.. p.Log.TakeLast(20)], lines);
    }
}

public sealed record SerialPassThroughDto(bool Running, string Status, string Settings, string Framing, string? ApplicationPath,
    bool? ApplicationConnected, bool DeviceOpen, long Frames, long Problems, string? CaptureFile, SerialPassSlaveDto[] Slaves,
    string[] Log, SerialPassFrameDto[] Recent);

public sealed record SerialPassSlaveDto(int Slave, int Requests, int Responses, int Exceptions, int BadFrames, int NoResponse, string? ResponseMinAvgMax);

public sealed record SerialPassFrameDto(string Time, string Dir, string Hex, string Decoded, double? ResponseMs, bool Problem);
