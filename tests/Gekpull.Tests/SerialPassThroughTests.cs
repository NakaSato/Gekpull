using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Ports;
using Avalonia.Headless.XUnit;
using Gekpull.Models;
using Gekpull.Services;
using Gekpull.Simulator;
using Gekpull.ViewModels;

namespace Gekpull.Tests;

/// <summary>
/// A fake serial device on a pseudo-terminal: the pass-through opens <see cref="Path"/> as the device's "real" port, and
/// this answers RTU requests on the pty's master with the simulator's slave engine (slave 1). Records every byte it got.
/// </summary>
internal sealed class PtyDevice : IAsyncDisposable
{
    private readonly PseudoTerminal _pty = PseudoTerminal.Create();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly ConcurrentQueue<byte> _received = new();

    public SlaveDataStore Store { get; } = new(100);
    public string Path => _pty.Path;
    /// <summary>The pass-through has the device port open (the pty reports no hang-up).</summary>
    public volatile bool PortOpen;
    public volatile int Answered;
    public byte[] Received => [.. _received];

    public PtyDevice() => _loop = Task.Factory.StartNew(Run, TaskCreationOptions.LongRunning);

    private void Run()
    {
        var buf = new byte[1024];
        var rx = new List<byte>();
        while (!_cts.IsCancellationRequested)
        {
            int n = _pty.Read(buf, 20);
            if (n < 0)
            {
                PortOpen = false;
                rx.Clear();
                Thread.Sleep(20);
                continue;
            }
            PortOpen = true;
            for (int i = 0; i < n; i++)
            {
                rx.Add(buf[i]);
                _received.Enqueue(buf[i]);
            }
            while (ModbusFrameDecoder.ExpectedRequestLength([.. rx]) is { } len && rx.Count >= len)
            {
                var frame = rx.GetRange(0, len).ToArray();
                rx.RemoveRange(0, len);
                if (!ModbusFrameDecoder.TryUnwrap(FrameProtocol.Rtu, frame, out byte slave, out byte[] pdu, out _, out bool bad, out _) || bad || slave != 1)
                    continue;
                if (ModbusSlaveEngine.Handle(Store, slave, pdu) is { } reply)
                {
                    _pty.Write(ModbusFrameBuilder.Frame(FrameProtocol.Rtu, slave, reply));
                    Answered++;
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        await _loop;
        _pty.Dispose();
    }
}

/// <summary>
/// The serial pass-through (spec 14 CAP-3, MON-4) with real pseudo-terminals on both sides: the "application" opens the
/// pty the pass-through creates, the "device" is another pty answered by the slave engine. macOS and Linux only.
/// </summary>
public sealed class SerialPassThroughTests : IAsyncDisposable
{
    private readonly MainViewModel _vm = new();

    public async ValueTask DisposeAsync() => await _vm.DisposeAsync();

    private static async Task Until(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                Assert.Fail($"Timed out waiting for: {what}");
            await Task.Delay(20);
        }
    }

    private static byte[] Rtu(params byte[] body)
    {
        ushort c = ModbusFrameDecoder.Crc16(body);
        return [.. body, (byte)c, (byte)(c >> 8)];
    }

    /// <summary>Starts the relay and waits until the device port is open: before that a request is dropped by design.</summary>
    private async Task<SerialPassThroughViewModel> StartPassAsync(PtyDevice device)
    {
        var pass = _vm.SerialPassThrough;
        pass.DevicePort = device.Path;
        pass.BaudRate = 19200;
        pass.UsePty = true;
        pass.Framing = FrameProtocol.Rtu;
        pass.Start();
        Assert.True(pass.IsRunning, pass.Status);
        Assert.NotNull(pass.ApplicationPath);
        await Until(() => device.PortOpen && pass.DeviceOpen, "device port open");
        return pass;
    }

    /// <summary>The "application": opens the pass-through's pty with System.IO.Ports, as a real program would.</summary>
    private static SerialPort OpenApp(string path)
    {
        var port = new SerialPort(path, 19200) { ReadTimeout = 2000, WriteTimeout = 2000 };
        port.Open();
        return port;
    }

    private static byte[] ReadExactly(SerialPort port, int count)
    {
        var buf = new byte[count];
        int got = 0;
        while (got < count)
            got += port.Read(buf, got, count - got);
        return buf;
    }

    [AvaloniaFact]
    public async Task Bytes_are_relayed_unchanged_both_ways_and_shown_with_response_times()
    {
        if (!PseudoTerminal.IsSupported)
            Assert.Skip("Needs pseudo-terminals (macOS, Linux)");
        await using var device = new PtyDevice();
        device.Store.Holding.Set(2, [1234, 5678]);
        var pass = await StartPassAsync(device);
        Assert.StartsWith(OperatingSystem.IsMacOS() ? "/dev/ttys" : "/dev/pts/", pass.ApplicationPath);
        await Until(() => device.PortOpen, "device port opened");
        await Until(() => pass.DeviceOpen, "device state shown");
        await Until(() => pass.ApplicationConnected == false, "waiting for the application");

        using (var app = OpenApp(pass.ApplicationPath!))
        {
            await Until(() => pass.ApplicationConnected == true, "application connected");
            var request = Rtu(1, 3, 0, 2, 0, 2);
            app.Write(request, 0, request.Length);
            var response = ReadExactly(app, 9);
            Assert.Equal(Rtu(1, 3, 4, 0x04, 0xD2, 0x16, 0x2E), response); // the device's answer, unchanged
            Assert.Equal(request, device.Received); // the request reached the device unchanged, and nothing else

            // an exception reply and a second request
            var bad = Rtu(1, 3, 0, 200, 0, 1);
            app.Write(bad, 0, bad.Length);
            Assert.Equal(Rtu(1, 0x83, 2), ReadExactly(app, 5));
        }

        await Until(() => { pass.Drain(); return pass.Lines.Count >= 4; }, "four lines");
        Assert.Equal(["REQ", "RSP", "REQ", "RSP"], pass.Lines.Select(l => l.Dir));
        Assert.Contains("Read Holding Registers", pass.Lines[0].Decoded);
        Assert.NotNull(pass.Lines[1].Frame.ResponseMs);
        Assert.NotNull(pass.Lines[1].ResponseText);
        Assert.True(pass.Lines[3].IsProblem); // exception
        var st = Assert.Single(pass.UnitStats);
        Assert.Equal((2, 2, 1), (st.Requests, st.Responses, st.Exceptions));
        Assert.NotEmpty(st.Timing);

        // MON-4: the application closed its port; the device port stays open
        await Until(() => pass.ApplicationConnected == false, "application disconnected");
        Assert.True(pass.DeviceOpen);
        Assert.True(device.PortOpen);
        await Until(() => { pass.Drain(); return pass.Log.Any(l => l.Contains("closed") && l.Contains("device port stays open")); }, "logged");

        // ... and it opens again and goes on through the same device port
        using (var app = OpenApp(pass.ApplicationPath!))
        {
            await Until(() => pass.ApplicationConnected == true, "application reconnected");
            var request = Rtu(1, 3, 0, 3, 0, 1);
            app.Write(request, 0, request.Length);
            Assert.Equal(Rtu(1, 3, 2, 0x16, 0x2E), ReadExactly(app, 7));
        }
        Assert.Equal(3, device.Answered);
        Assert.Single(pass.Log, l => l.Contains("Device port") && l.Contains("open"));

        var appPath = pass.ApplicationPath!;
        await pass.StopAsync();
        await Until(() => !pass.IsRunning, "stopped");
        await Until(() => !device.PortOpen, "device port closed");
        Assert.Null(pass.ApplicationPath);
        Assert.False(pass.DeviceOpen);
        Assert.Equal(6, pass.Frames);
        Assert.Equal(0, pass.UnitStats[0].BadFrames);
        // the virtual port is gone with it
        Assert.ThrowsAny<Exception>(() => OpenApp(appPath).Dispose());
    }

    [AvaloniaFact]
    public async Task Gekpulls_own_master_polls_the_device_through_the_virtual_port()
    {
        if (!PseudoTerminal.IsSupported)
            Assert.Skip("Needs pseudo-terminals (macOS, Linux)");
        await using var device = new PtyDevice();
        device.Store.Holding.Set(0, [11, 22, 33]);
        var pass = await StartPassAsync(device);

        var conn = _vm.Connections[0];
        conn.ConnectionKind = ConnectionKind.RtuSerial;
        conn.PortName = pass.ApplicationPath;
        conn.BaudRate = 19200;
        var poll = conn.Polls[0];
        poll.IntervalMs = 50;
        poll.Count = 3;
        conn.ConnectCommand.Execute(null);
        await Until(() => poll.OkCount >= 3, "polls through the serial pass-through");
        Assert.Equal(33, poll.Registers[2].Value);
        await Until(() => { pass.Drain(); return pass.UnitStats.FirstOrDefault()?.Responses >= 3; }, "frames shown");
        Assert.True(pass.ApplicationConnected);
        Assert.All(pass.Lines.Where(l => l.IsResponse), l => Assert.NotNull(l.Frame.ResponseMs));
        Assert.Equal(0, pass.Problems);

        await conn.Service.StopAsync();
        await Until(() => pass.ApplicationConnected == false, "master disconnected");
        long ok = poll.OkCount;
        conn.ConnectCommand.Execute(null);
        await Until(() => poll.OkCount >= ok + 2, "polls after reconnecting");
        await conn.Service.StopAsync();
        await pass.StopAsync();
        await Until(() => !pass.IsRunning, "stopped");
    }

    [AvaloniaFact]
    public async Task A_device_port_that_cant_be_opened_keeps_the_application_side_open()
    {
        if (!PseudoTerminal.IsSupported)
            Assert.Skip("Needs pseudo-terminals (macOS, Linux)");
        var pass = _vm.SerialPassThrough;
        pass.DevicePort = "/dev/gekpull-no-such-port";
        pass.UsePty = true;
        pass.Start();
        Assert.True(pass.IsRunning, pass.Status);
        await Until(() => { pass.Drain(); return pass.Log.Any(l => l.Contains("Can't open the device port")); }, "device error logged");
        // the log is drained here at once, the state arrives by a posted update: wait for it too
        await Until(() => pass.DeviceState.StartsWith("not open", StringComparison.Ordinal), "device state shown");
        Assert.False(pass.DeviceOpen);
        using (var app = OpenApp(pass.ApplicationPath!))
        {
            await Until(() => pass.ApplicationConnected == true, "application connected");
            var request = Rtu(1, 3, 0, 0, 0, 1);
            app.Write(request, 0, request.Length);
            await Until(() => { pass.Drain(); return pass.Log.Any(l => l.Contains("Request lost")); }, "request lost");
        }
        // frames are held briefly for adapter skew (BusTapMerger.SkewMs), so the line can follow the log
        await Until(() => { pass.Drain(); return pass.Lines.Count > 0; }, "request shown");
        Assert.Equal("REQ", Assert.Single(pass.Lines).Dir);
        Assert.True(pass.IsRunning);
        await pass.StopAsync();
        await Until(() => !pass.IsRunning, "stopped");
    }

    [AvaloniaFact]
    public async Task Captures_save_reopen_decode_again_and_export()
    {
        if (!PseudoTerminal.IsSupported)
            Assert.Skip("Needs pseudo-terminals (macOS, Linux)");
        await using var device = new PtyDevice();
        device.Store.Holding.Set(0, [7, 8]);
        var pass = await StartPassAsync(device);
        using (var app = OpenApp(pass.ApplicationPath!))
        {
            for (int i = 0; i < 3; i++)
            {
                var request = Rtu(1, 3, 0, 0, 0, 2);
                app.Write(request, 0, request.Length);
                ReadExactly(app, 9);
            }
        }
        await pass.StopAsync();
        await Until(() => !pass.IsRunning, "stopped");
        var live = pass.Lines.Select(l => (l.Dir, l.Hex, l.Decoded, l.Time, l.ResponseText)).ToList();
        Assert.Equal(6, live.Count);

        var dir = Path.Combine(Path.GetTempPath(), $"gekpull-serialpass-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "relay" + SerialPassCaptureFile.Extension);
            await pass.SaveCaptureAsync(path);
            Assert.Contains("\"kind\":\"serial-pass-through\"", await File.ReadAllTextAsync(path));
            pass.ClearCommand.Execute(null);
            Assert.False(pass.HasCapture);
            pass.DevicePort = "elsewhere";
            pass.Framing = FrameProtocol.Ascii;

            await pass.OpenCaptureAsync(path);
            Assert.Equal(device.Path, pass.DevicePort);
            Assert.Equal(FrameProtocol.Rtu, pass.Framing);
            Assert.Equal(19200, pass.BaudRate);
            Assert.Equal(live, pass.Lines.Select(l => (l.Dir, l.Hex, l.Decoded, l.Time, l.ResponseText)).ToList());

            pass.Framing = FrameProtocol.Ascii;
            pass.RedecodeCommand.Execute(null);
            Assert.All(pass.Lines, l => Assert.True(l.IsProblem));
            pass.Framing = FrameProtocol.Rtu;
            pass.RedecodeCommand.Execute(null);
            Assert.Equal(live, pass.Lines.Select(l => (l.Dir, l.Hex, l.Decoded, l.Time, l.ResponseText)).ToList());

            var csv = Path.Combine(dir, "relay.csv");
            pass.ExportCsv(csv);
            Assert.Equal(7, File.ReadAllLines(csv).Length);
            var pcap = Path.Combine(dir, "relay.pcap");
            pass.ExportPcap(pcap);
            Assert.Equal(147u, BitConverter.ToUInt32(File.ReadAllBytes(pcap), 20));

            // other kinds of capture are refused and change nothing
            var tcp = Path.Combine(dir, "tcp" + PassCaptureFile.Extension);
            await new PassCaptureFile(PassCaptureFile.CurrentVersion, DateTimeOffset.Now,
                new PassCaptureSettings("127.0.0.1", 1503, "10.0.0.5", 502, FrameProtocol.Rtu), []).SaveAsync(tcp);
            await Assert.ThrowsAsync<InvalidDataException>(() => pass.OpenCaptureAsync(tcp));
            await Assert.ThrowsAsync<InvalidDataException>(() => _vm.PassThrough.OpenCaptureAsync(path));
            Assert.Equal("relay" + SerialPassCaptureFile.Extension, pass.CaptureName);
            Assert.Equal(6, pass.Lines.Count);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [AvaloniaFact]
    public async Task A_replayed_capture_pairs_requests_and_responses_with_their_times()
    {
        var req = Rtu(1, 3, 0, 0, 0, 1);
        var rsp = Rtu(1, 3, 2, 0, 7);
        var file = new SerialPassCaptureFile(SerialPassCaptureFile.CurrentVersion, DateTimeOffset.Now,
            new SerialPassCaptureSettings("COM7", 9600, Parity.Even, 8, StopBits.One, FrameProtocol.Rtu, RtsControl.HighWhileSending, "COM20"),
            [
                new CaptureChunk(1_000, BusCapture.Hex(req[..4]), BusPort.A), new CaptureChunk(1_500, BusCapture.Hex(req[4..]), BusPort.A),
                new CaptureChunk(16_500, BusCapture.Hex(rsp), BusPort.B), // 15 ms after the request ended
                new CaptureChunk(500_000, BusCapture.Hex(req), BusPort.A), // never answered
                new CaptureChunk(900_000, BusCapture.Hex(req), BusPort.A),
            ]);
        var path = Path.Combine(Path.GetTempPath(), $"gekpull-serialpass-{Guid.NewGuid():N}{SerialPassCaptureFile.Extension}");
        try
        {
            await file.SaveAsync(path);
            var pass = _vm.SerialPassThrough;
            await pass.OpenCaptureAsync(path);
            Assert.Equal("COM7", pass.DevicePort);
            Assert.Equal(Parity.Even, pass.Parity);
            Assert.Equal(RtsControl.HighWhileSending, pass.Rts);
            Assert.Equal(["REQ", "RSP", "REQ", "REQ"], pass.Lines.Select(l => l.Dir));
            Assert.Equal(15.0, pass.Lines[1].Frame.ResponseMs!.Value, 1);
            Assert.Equal("0.0010", pass.Lines[0].Time);
            Assert.Equal(1, pass.UnitStats[0].NoResponse);

            // a damaged file is refused
            var bad = file with { Chunks = [new CaptureChunk(0, "ZZ", BusPort.A)] };
            await bad.SaveAsync(path);
            await Assert.ThrowsAsync<InvalidDataException>(() => pass.OpenCaptureAsync(path));
            Assert.Equal(4, pass.Lines.Count);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [AvaloniaFact]
    public void Settings_are_checked_and_saved_in_the_workspace()
    {
        var pass = _vm.SerialPassThrough;
        pass.DevicePort = "";
        pass.Start();
        Assert.False(pass.IsRunning);
        Assert.StartsWith("Choose the device", pass.Status);
        pass.DevicePort = "COM3";
        pass.UsePty = false;
        pass.ApplicationPort = "";
        pass.Start();
        Assert.False(pass.IsRunning);
        Assert.Contains("virtual serial pair", pass.Status);
        pass.ApplicationPort = "com3";
        pass.Start();
        Assert.False(pass.IsRunning);
        Assert.Contains("different ports", pass.Status);

        pass.ApplicationPort = "COM20";
        pass.BaudRate = 38400;
        pass.Rts = RtsControl.LowWhileSending;
        pass.Framing = FrameProtocol.Ascii;
        var m = _vm.ToModel().SerialPassThrough;
        Assert.Equal(new WorkspaceSerialPassThrough("COM3", 38400, Parity.None, 8, StopBits.One, FrameProtocol.Ascii, RtsControl.LowWhileSending, false, "COM20"), m);
    }

    [AvaloniaFact]
    public async Task Workspace_round_trip_and_layout()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"gekpull-serialpass-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var pass = _vm.SerialPassThrough;
            pass.DevicePort = "/dev/ttyUSB7";
            pass.BaudRate = 57600;
            pass.Parity = Parity.Odd;
            pass.Rts = RtsControl.HighWhileSending;
            _vm.OpenSerialPassThroughCommand.Execute(null);
            var path = Path.Combine(dir, "ws" + Workspace.Extension);
            Assert.True(await _vm.SaveWorkspaceAsync(path));
            pass.DevicePort = "other";
            pass.BaudRate = 9600;
            pass.Rts = RtsControl.Off;
            Assert.True(await _vm.LoadWorkspaceAsync(path));
            Assert.Equal("/dev/ttyUSB7", pass.DevicePort);
            Assert.Equal(57600, pass.BaudRate);
            Assert.Equal(Parity.Odd, pass.Parity);
            Assert.Equal(RtsControl.HighWhileSending, pass.Rts);
            Assert.Contains(pass, _vm.Documents);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [AvaloniaFact]
    public async Task Mcp_starts_reports_and_stops_the_serial_pass_through()
    {
        var tools = new Gekpull.Mcp.SerialPassThroughTools(_vm);
        var dto = await tools.Get();
        Assert.False(dto.Running);
        await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => tools.Start("COM3", framing: "tcp"));
        await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => tools.Start("COM3", parity: "mark"));
        await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => tools.Start(""));
        if (!PseudoTerminal.IsSupported)
            return;

        await using var device = new PtyDevice();
        device.Store.Holding.Set(0, [99]);
        dto = await tools.Start(device.Path, baudRate: 19200);
        Assert.True(dto.Running);
        Assert.NotNull(dto.ApplicationPath);
        Assert.Same(_vm.SerialPassThrough, _vm.ActiveDocument);
        await Until(() => device.PortOpen && _vm.SerialPassThrough.DeviceOpen, "device port open");
        using (var app = OpenApp(dto.ApplicationPath!))
        {
            var request = Rtu(1, 3, 0, 0, 0, 1);
            app.Write(request, 0, request.Length);
            Assert.Equal(Rtu(1, 3, 2, 0, 99), ReadExactly(app, 7));
        }
        await Until(() => { _vm.SerialPassThrough.Drain(); return _vm.SerialPassThrough.Lines.Count >= 2; }, "frames reported");
        dto = await tools.Get(count: 2);
        Assert.Equal(["REQ", "RSP"], dto.Recent.Select(f => f.Dir));
        Assert.NotNull(dto.Recent[1].ResponseMs);
        Assert.True(dto.DeviceOpen);
        Assert.Equal(1, Assert.Single(dto.Slaves).Slave);

        dto = await tools.Stop();
        Assert.False(dto.Running);
        Assert.Contains(_vm.Traffic.Snapshot(50, false), t => t.Text.Contains("[MCP] serial_passthrough_stop"));
    }
}
