using System;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using Gekpull.Models;
using Gekpull.ViewModels;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Gekpull.Mcp;

/// <summary>
/// MCP tools for the TCP Pass-through document (spec 14 CAP-4). Like <see cref="GekpullTools"/>, every call runs on the
/// UI thread through <see cref="PassThroughViewModel"/>, so the user sees what the AI did, and control actions are noted
/// in the Traffic log as "[MCP] ...". The pass-through only relays the bytes the user's own application sends and never
/// originates any, so these tools are within the rule that no MCP tool writes to a real device. There is deliberately
/// no tool that sends bytes through it.
/// </summary>
[McpServerToolType]
public sealed class PassThroughTools(MainViewModel main)
{
    private static Task<T> Ui<T>(Func<T> f) => Dispatcher.UIThread.InvokeAsync(f).GetTask();
    private static Task<T> Ui<T>(Func<Task<T>> f) => Dispatcher.UIThread.InvokeAsync(f);

    [McpServerTool(Name = "passthrough_start")]
    [Description("Start the TCP Pass-through: listen on listenPort and relay every byte unchanged, both ways, between each " +
                 "application that connects there (SCADA, HMI, another master) and the device at targetHost:targetPort, " +
                 "decoding the frames on the way. It never originates bytes of its own: it only forwards what the user's " +
                 "application sends, so it doesn't write to the device by itself. Restarts the pass-through if it is running.")]
    public Task<PassThroughDto> Start(
        [Description("Port to listen on, 1-65535; point the application here instead of at the device.")] int listenPort,
        [Description("Host name or IP address of the device or gateway.")] string targetHost,
        [Description("Port of the device, 1-65535 (default 502).")] int targetPort = 502,
        [Description("Loopback address to listen on: 127.0.0.1 (default) or ::1. Listening for other computers is a user action in the document, never an MCP one.")] string bindAddress = "127.0.0.1",
        [Description("tcp (Modbus TCP, MBAP; default) or rtu (RTU frames inside TCP, serial gateways in transparent mode).")] string framing = "tcp") =>
        Ui(async () =>
        {
            var fp = framing.Trim().ToLowerInvariant().Replace('_', '-') switch
            {
                "tcp" or "modbus-tcp" => FrameProtocol.Tcp,
                "rtu" or "rtu-over-tcp" => FrameProtocol.Rtu,
                _ => throw new McpException("framing must be tcp or rtu"),
            };
            if (listenPort is < 1 or > 65535) throw new McpException("listenPort must be 1-65535");
            if (targetPort is < 1 or > 65535) throw new McpException("targetPort must be 1-65535");
            if (string.IsNullOrWhiteSpace(targetHost)) throw new McpException("targetHost is required");
            // only this computer: a relay other computers could reach would let them write to the device
            if (!System.Net.IPAddress.TryParse(bindAddress.Trim(), out var bind) || !System.Net.IPAddress.IsLoopback(bind))
                throw new McpException("bindAddress must be a loopback address (127.0.0.1 or ::1). To let other computers connect, the user sets the listen address in the TCP Pass-through document.");
            var p = main.PassThrough;
            if (p.IsRunning)
            {
                await p.StopAsync();
                await WaitStopped(p);
            }
            p.BindAddress = bindAddress;
            p.ListenPort = listenPort;
            p.TargetHost = targetHost;
            p.TargetPort = targetPort;
            p.Framing = fp;
            main.Open(p);
            p.Start();
            if (!p.IsRunning)
                throw new McpException(p.Status);
            main.Traffic.Note($"[MCP] passthrough_start {p.Settings.Describe()} {fp}");
            return ToDto(p, 0, null, false);
        });

    [McpServerTool(Name = "passthrough_stop")]
    [Description("Stop the TCP Pass-through: closes the listening port and every application and device connection. " +
                 "The relayed frames and the recording stay in the document.")]
    public Task<PassThroughDto> Stop() =>
        Ui(async () =>
        {
            var p = main.PassThrough;
            await p.StopAsync();
            await WaitStopped(p);
            main.Traffic.Note("[MCP] passthrough_stop");
            return ToDto(p, 0, null, false);
        });

    [McpServerTool(Name = "get_passthrough", ReadOnly = true, Idempotent = true)]
    [Description("The TCP Pass-through's state: running, settings, connected applications and open device links, per-unit " +
                 "statistics (requests, responses, exceptions, bad frames, response time min/avg/max), the connection log and " +
                 "its most recent frames (decoded, REQ/RSP/ERR, with the application connection #n and the device's response time). " +
                 "Read-only.")]
    public Task<PassThroughDto> Get(
        [Description("How many recent frames to return (0-500, default 50).")] int count = 50,
        [Description("Only frames after this time in seconds (the time of the last frame you saw), to poll for new ones.")] double? since = null,
        [Description("Only bad checksums, exceptions and bytes that are no frame.")] bool problemsOnly = false) =>
        Ui(() =>
        {
            main.PassThrough.Drain();
            return ToDto(main.PassThrough, Math.Clamp(count, 0, 500), since, problemsOnly);
        });

    private static async Task WaitStopped(PassThroughViewModel p)
    {
        for (int i = 0; i < 100 && p.IsRunning; i++)
            await Task.Delay(20);
    }

    private static PassThroughDto ToDto(PassThroughViewModel p, int count, double? since, bool problemsOnly)
    {
        var inv = CultureInfo.InvariantCulture;
        var lines = p.Lines
            .Where(l => !problemsOnly || l.IsProblem)
            .Where(l => since is not { } s || double.Parse(l.Time, inv) > s)
            .TakeLast(count)
            .Select(l => new PassFrameDto(l.Time, p.ClientOf(l), l.Dir, l.Hex, l.Decoded,
                l.Frame.ResponseMs is { } ms ? Math.Round(ms, 1) : null, l.IsProblem))
            .ToArray();
        var units = p.UnitStats.Select(s => new PassUnitDto(s.Slave, s.Requests, s.Responses, s.Exceptions, s.BadFrames,
            s.Timing.Length == 0 ? null : s.Timing)).ToArray();
        return new PassThroughDto(p.IsRunning, p.Status, p.Settings.Describe(), p.Framing == FrameProtocol.Tcp ? "tcp" : "rtu",
            p.Applications, p.DeviceLinks, p.Frames, p.Problems, p.CaptureName, units, [.. p.Log.TakeLast(20)], lines);
    }
}

public sealed record PassThroughDto(bool Running, string Status, string Settings, string Framing, int Applications, int DeviceLinks,
    long Frames, long Problems, string? CaptureFile, PassUnitDto[] Units, string[] Log, PassFrameDto[] Recent);

public sealed record PassUnitDto(int Unit, int Requests, int Responses, int Exceptions, int BadFrames, string? ResponseMinAvgMax);

public sealed record PassFrameDto(string Time, int Connection, string Dir, string Hex, string Decoded, double? ResponseMs, bool Problem);
