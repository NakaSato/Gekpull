using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Avalonia.Headless.XUnit;
using Gekpull.Models;
using Gekpull.Services;
using Gekpull.Simulator;
using Gekpull.ViewModels;

namespace Gekpull.Tests;

/// <summary>
/// The Bus Monitor document against a fake line: the app's own master polls the simulator over RTU over TCP, and every
/// frame on that link is fed to the monitor as if it were heard on an RS-485 bus.
/// </summary>
public sealed class BusMonitorTests : IAsyncDisposable
{
    private readonly MainViewModel _vm = new();

    public async ValueTask DisposeAsync() => await _vm.DisposeAsync();

    /// <summary>A line that delivers queued bytes, a few at a time like a USB adapter, and counts any write attempt.</summary>
    private sealed class FakeLine : IBusSource
    {
        public readonly ConcurrentQueue<byte[]> Chunks = new();
        public bool Disposed;

        public int Read(byte[] buffer)
        {
            if (!Chunks.TryDequeue(out var c))
            {
                Thread.Sleep(5);
                return 0;
            }
            c.CopyTo(buffer, 0);
            return c.Length;
        }

        public void Dispose() => Disposed = true;
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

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

    [AvaloniaFact]
    public async Task Monitor_hears_a_master_polling_the_simulator()
    {
        var line = new FakeLine();
        await using var monitor = new BusMonitorViewModel(_ => line) { PortName = "COM-TAP" };

        // the simulator answers unit 1 over RTU over TCP; the master polls it
        int port = FreePort();
        var sim = _vm.Simulator;
        sim.Transport = SimTransport.RtuOverTcp;
        sim.TcpPort = port;
        sim.Start();
        await Until(() => sim.IsListening, "simulator listening");
        var conn = _vm.Connections[0];
        conn.ConnectionKind = ConnectionKind.RtuOverTcp;
        conn.Host = "127.0.0.1";
        conn.TcpPort = port;
        var poll = conn.Polls[0];
        poll.IntervalMs = 50;
        poll.Count = 4;
        var rnd = new Random(3);
        conn.Service.Traffic += (_, t) =>
        {
            if (t.Data is not { } d)
                return;
            // split each frame into random chunks, as an adapter would deliver it
            for (int i = 0; i < d.Length;)
            {
                int n = Math.Min(rnd.Next(1, 6), d.Length - i);
                line.Chunks.Enqueue(d[i..(i + n)]);
                i += n;
            }
        };
        monitor.Start();
        await Until(() => monitor.Status.StartsWith("Listening", StringComparison.Ordinal), "monitor listening");
        Assert.Contains("receive-only", monitor.Status);

        conn.ConnectCommand.Execute(null);
        await Until(() => { monitor.Drain(); return monitor.SlaveStats.FirstOrDefault()?.Responses >= 5; }, "five answered polls");
        await conn.Service.StopAsync();
        await monitor.StopAsync();
        await Until(() => !monitor.IsRunning, "monitor stopped");
        Assert.True(line.Disposed);

        var stats = Assert.Single(monitor.SlaveStats);
        Assert.Equal(1, stats.Slave);
        Assert.InRange(stats.Requests - stats.Responses, 0, 1); // the last request may have been cut off by the stop
        Assert.Equal(0, monitor.BadFrames);
        Assert.Equal(0, monitor.GarbageBytes);
        Assert.NotEmpty(stats.Timing);
        var rsp = monitor.Lines.First(l => l.IsResponse);
        Assert.Equal("RSP", rsp.Dir);
        Assert.Contains("Read Holding Registers", rsp.Decoded);
        Assert.Contains("CRC OK", rsp.Decoded);
        Assert.NotNull(rsp.ResponseText);

        // filters hide rows and say so (FL-1, FL-5)
        int all = monitor.Lines.Count;
        monitor.DirectionFilter = MonitorDirectionFilter.Requests;
        Assert.All(monitor.Lines, l => Assert.Equal("REQ", l.Dir));
        Assert.StartsWith("Filtered: requests only", monitor.FilterText);
        monitor.SlaveFilter = "2-5";
        Assert.Empty(monitor.Lines);
        monitor.SlaveFilter = "x";
        Assert.NotNull(monitor.SlaveFilterError);
        monitor.SlaveFilter = "";
        monitor.DirectionFilter = MonitorDirectionFilter.All;
        Assert.Equal(all, monitor.Lines.Count);
        Assert.Equal("", monitor.FilterText);
        monitor.ProblemsOnly = true;
        Assert.Empty(monitor.Lines);
    }

    [AvaloniaFact]
    public async Task Noise_and_a_silent_slave_show_as_problems()
    {
        var line = new FakeLine();
        await using var monitor = new BusMonitorViewModel(_ => line) { PortName = "COM-TAP" };
        static byte[] Rtu(params byte[] body)
        {
            ushort c = ModbusFrameDecoder.Crc16(body);
            return [.. body, (byte)c, (byte)(c >> 8)];
        }
        monitor.Start();
        line.Chunks.Enqueue([0x00, 0xFF, 0x13]);                        // noise
        line.Chunks.Enqueue(Rtu(0x07, 0x03, 0x00, 0x10, 0x00, 0x01));  // slave 7 never answers
        line.Chunks.Enqueue(Rtu(0x08, 0x03, 0x00, 0x10, 0x00, 0x01));
        line.Chunks.Enqueue(Rtu(0x08, 0x83, 0x02));                    // exception
        await Until(() => { monitor.Drain(); return monitor.Frames >= 3; }, "frames");
        await monitor.StopAsync();
        await Until(() => !monitor.IsRunning, "stopped");

        Assert.Equal(3, monitor.GarbageBytes);
        Assert.Equal(1, monitor.NoResponses);
        Assert.Equal(1, monitor.SlaveStats.Single(s => s.Slave == 7).NoResponse);
        Assert.Equal(1, monitor.SlaveStats.Single(s => s.Slave == 8).Exceptions);
        monitor.ProblemsOnly = true;
        Assert.Equal(["ERR", "RSP"], monitor.Lines.Select(l => l.Dir));
    }

    [AvaloniaFact]
    public async Task Hints_show_repeated_exceptions_with_their_evidence()
    {
        var line = new FakeLine();
        await using var monitor = new BusMonitorViewModel(_ => line) { PortName = "COM-TAP" };
        static byte[] Rtu(params byte[] body)
        {
            ushort c = ModbusFrameDecoder.Crc16(body);
            return [.. body, (byte)c, (byte)(c >> 8)];
        }
        monitor.Start();
        line.Chunks.Enqueue(Rtu(0x08, 0x03, 0x00, 0x10, 0x00, 0x01));
        line.Chunks.Enqueue(Rtu(0x08, 0x83, 0x02)); // one exception is no pattern
        await Until(() => { monitor.Drain(); return monitor.Frames >= 2; }, "first exchange");
        monitor.UpdateHints();
        Assert.Empty(monitor.Hints);
        Assert.False(monitor.HasHints);

        for (int i = 0; i < 3; i++)
        {
            line.Chunks.Enqueue(Rtu(0x08, 0x03, 0x00, 0x10, 0x00, 0x01));
            line.Chunks.Enqueue(Rtu(0x08, 0x83, 0x02));
        }
        await Until(() => { monitor.Drain(); return monitor.Frames >= 8; }, "frames");
        await monitor.StopAsync();
        await Until(() => !monitor.IsRunning, "stopped"); // stopping brings the hints up to date

        var hint = Assert.Single(monitor.Hints);
        Assert.True(monitor.HasHints);
        Assert.Equal("exceptions-8", hint.Id);
        Assert.Contains("4× 02 Illegal Data Address", hint.Evidence);
        Assert.StartsWith("Slave 8 keeps refusing addresses or quantities. slave 8 answered", hint.ToString());

        monitor.ClearCommand.Execute(null);
        Assert.Empty(monitor.Hints);
        Assert.False(monitor.HasHints);
    }

    [AvaloniaFact]
    public async Task A_port_that_fails_to_open_says_why()
    {
        await using var monitor = new BusMonitorViewModel(_ => throw new UnauthorizedAccessException("Access to the port is denied."))
            { PortName = "COM9" };
        monitor.Start();
        await Until(() => !monitor.IsRunning, "stopped");
        Assert.Equal("Stopped: Access to the port is denied.", monitor.Status);
    }

    [AvaloniaFact]
    public async Task Mcp_reports_the_monitor_and_refuses_unknown_ports()
    {
        var tools = new Gekpull.Mcp.GekpullTools(_vm);
        var dto = await tools.GetMonitor();
        Assert.False(dto.Running);
        Assert.Empty(dto.Recent);
        var lines = Assert.Single(dto.ControlLines); // one bus port, nothing reported yet
        Assert.Equal("bus", lines.Port);
        Assert.Null(lines.Cts);
        Assert.Empty(dto.LineChanges);
        _vm.Monitor.Mode = BusTapMode.TwoPort;
        Assert.Equal(["A", "B"], (await tools.GetMonitor()).ControlLines.Select(c => c.Port));
        _vm.Monitor.Mode = BusTapMode.Bus;
        var ex = await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => tools.MonitorStart(port: "/dev/does-not-exist"));
        Assert.Contains("not found", ex.Message);
        Assert.False(_vm.Monitor.IsRunning);
    }

    /// <summary>Delivers a polling cycle over and over: valid frames, or (at the wrong settings) what they look like then.</summary>
    private sealed class LoopLine(byte[] cycle) : IBusSource
    {
        public int Read(byte[] buffer)
        {
            Thread.Sleep(10);
            cycle.CopyTo(buffer, 0);
            return cycle.Length;
        }

        public void Dispose() { }
    }

    [AvaloniaFact]
    public async Task Auto_detect_picks_the_settings_that_decode()
    {
        static byte[] Rtu(params byte[] body)
        {
            ushort c = ModbusFrameDecoder.Crc16(body);
            return [.. body, (byte)c, (byte)(c >> 8)];
        }
        byte[] good = [.. Rtu(0x01, 0x03, 0x00, 0x00, 0x00, 0x01), .. Rtu(0x01, 0x03, 0x02, 0x01, 0x02)];
        var garbled = good.Select(b => (byte)(b ^ 0x5A)).ToArray(); // a wrong baud rate reads other bytes
        var tried = new List<string>();
        await using var monitor = new BusMonitorViewModel(s =>
        {
            tried.Add(s.Describe());
            return new LoopLine(s is { BaudRate: 19200, Parity: System.IO.Ports.Parity.Even, Framing: FrameProtocol.Rtu } ? good : garbled);
        }) { PortName = "COM-TAP", DetectListenTime = TimeSpan.FromMilliseconds(150) };

        await monitor.AutoDetectAsync();
        Assert.Equal((19200, System.IO.Ports.Parity.Even, 8, FrameProtocol.Rtu), (monitor.BaudRate, monitor.Parity, monitor.DataBits, monitor.Framing));
        Assert.StartsWith("Auto-detect: RTU COM-TAP 19200 8E1", monitor.Status);
        Assert.False(monitor.IsDetecting);
        Assert.True(tried.Count < BusMonitorService.DetectCandidates("x").Count); // stopped early once it was clearly right
    }

    [AvaloniaFact]
    public async Task Auto_detect_says_so_when_the_bus_is_quiet()
    {
        await using var monitor = new BusMonitorViewModel(_ => new FakeLine()) { PortName = "COM-TAP", DetectListenTime = TimeSpan.FromMilliseconds(20) };
        int baud = monitor.BaudRate;
        await monitor.AutoDetectAsync();
        Assert.StartsWith("Auto-detect found no Modbus traffic", monitor.Status);
        Assert.Equal(baud, monitor.BaudRate);
    }

    private static byte[] Crc(params byte[] body)
    {
        ushort c = ModbusFrameDecoder.Crc16(body);
        return [.. body, (byte)c, (byte)(c >> 8)];
    }

    [AvaloniaFact]
    public async Task A_large_capture_opens_quickly_and_keeps_the_last_lines()
    {
        // 30 000 request/response pairs: more than MaxLines, so only the newest are shown
        var req = Crc(0x01, 0x03, 0x00, 0x00, 0x00, 0x01);
        var rsp = Crc(0x01, 0x03, 0x02, 0x00, 0x2A);
        var chunks = new List<CaptureChunk>();
        long us = 0;
        for (int i = 0; i < 30_000; i++)
        {
            chunks.Add(new CaptureChunk(us += 30_000, BusCapture.Hex(req)));
            chunks.Add(new CaptureChunk(us += 10_000, BusCapture.Hex(rsp)));
        }
        var path = Path.Combine(Path.GetTempPath(), $"gekpull-big-{Guid.NewGuid():N}{BusCaptureFile.Extension}");
        try
        {
            await new BusCaptureFile(BusCaptureFile.CurrentVersion, DateTimeOffset.Now,
                new CaptureSettings("COM-TAP", 9600, System.IO.Ports.Parity.None, 8, System.IO.Ports.StopBits.One, FrameProtocol.Rtu),
                [.. chunks]).SaveAsync(path);
            await using var monitor = new BusMonitorViewModel(_ => new FakeLine());
            // the list gets only the lines it keeps: adding every frame and trimming the front one by one was quadratic
            long added = 0;
            monitor.Lines.CollectionChanged += (_, e) => added += e.NewItems?.Count ?? 0;
            await monitor.OpenCaptureAsync(path);
            Assert.Equal(BusMonitorViewModel.MaxLines, added);
            Assert.Equal(60_000, monitor.Frames);
            Assert.Equal(BusMonitorViewModel.MaxLines, monitor.Lines.Count);
            Assert.Equal("RSP", monitor.Lines[^1].Dir);
            Assert.Equal(30_000, monitor.SlaveStats.Single().Responses);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [AvaloniaFact]
    public async Task A_capture_behind_a_16_ms_latency_timer_shows_the_hint()
    {
        var req = BusCapture.Hex(Crc(0x01, 0x03, 0x00, 0x00, 0x00, 0x01));
        var rsp = BusCapture.Hex(Crc(0x01, 0x03, 0x02, 0x00, 0x2A));
        var rnd = new Random(3);
        var chunks = new List<CaptureChunk>();
        long t = 0;
        for (int i = 0; i < 60; i++)
        {
            t += 6 * 16_000 + rnd.Next(0, 3) * 16_000; // every chunk lands on the adapter's 16 ms grid
            chunks.Add(new CaptureChunk(t, req));
            chunks.Add(new CaptureChunk(t + (1 + rnd.Next(0, 3)) * 16_000, rsp));
        }
        var path = Path.Combine(Path.GetTempPath(), $"gekpull-lat-{Guid.NewGuid():N}{BusCaptureFile.Extension}");
        try
        {
            await new BusCaptureFile(BusCaptureFile.CurrentVersion, DateTimeOffset.Now,
                new CaptureSettings("COM-TAP", 9600, System.IO.Ports.Parity.None, 8, System.IO.Ports.StopBits.One, FrameProtocol.Rtu),
                [.. chunks]).SaveAsync(path);
            await using var monitor = new BusMonitorViewModel(_ => new FakeLine());
            await monitor.OpenCaptureAsync(path);
            var hint = Assert.Single(monitor.Hints, h => h.Id == "latency");
            Assert.Contains("every 16 ms", hint.Title);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [AvaloniaFact]
    public async Task A_damaged_capture_leaves_the_monitor_as_it_was()
    {
        var path = Path.Combine(Path.GetTempPath(), $"gekpull-bad-{Guid.NewGuid():N}{BusCaptureFile.Extension}");
        try
        {
            await new BusCaptureFile(BusCaptureFile.CurrentVersion, DateTimeOffset.Now,
                new CaptureSettings("COM-TAP", 9600, System.IO.Ports.Parity.None, 8, System.IO.Ports.StopBits.One, FrameProtocol.Rtu),
                [new CaptureChunk(0, "0103"), new CaptureChunk(10, "ZZ")]).SaveAsync(path);
            await using var monitor = new BusMonitorViewModel(_ => new FakeLine()) { BaudRate = 19200 };
            await Assert.ThrowsAsync<InvalidDataException>(() => monitor.OpenCaptureAsync(path));
            Assert.Null(monitor.CaptureName);
            Assert.False(monitor.HasCapture);
            Assert.Equal(19200, monitor.BaudRate);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [AvaloniaFact]
    public async Task Times_use_a_decimal_point_in_every_culture()
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
        try
        {
            var line = new FakeLine();
            await using var monitor = new BusMonitorViewModel(_ => line) { PortName = "COM-TAP" };
            monitor.Start();
            line.Chunks.Enqueue(Crc(0x01, 0x03, 0x00, 0x00, 0x00, 0x01));
            await Until(() => { monitor.Drain(); return monitor.Lines.Count > 0; }, "a frame");
            Assert.Matches(@"^\d+\.\d{4}$", monitor.Lines[0].Time);
            var csv = BusCapture.CsvLine(DateTimeOffset.Now, monitor.Lines[0].Time, "REQ", monitor.Lines[0].Frame, false, "", "");
            Assert.Equal(9, csv.Split(',').Length);
            await monitor.StopAsync();
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
        }
    }

    [AvaloniaFact]
    public async Task A_second_session_keeps_the_real_clock()
    {
        var line = new FakeLine();
        await using var monitor = new BusMonitorViewModel(_ => line) { PortName = "COM-TAP" };
        monitor.Start();
        line.Chunks.Enqueue(Crc(0x01, 0x03, 0x00, 0x00, 0x00, 0x01));
        await Until(() => { monitor.Drain(); return monitor.CaptureChunks >= 1; }, "first chunk");
        await monitor.StopAsync();
        await Until(() => !monitor.IsRunning, "stopped");
        await Task.Delay(300);
        monitor.Start();
        line.Chunks.Enqueue(Crc(0x01, 0x03, 0x00, 0x00, 0x00, 0x01));
        await Until(() => { monitor.Drain(); return monitor.CaptureChunks >= 2; }, "second chunk");
        await monitor.StopAsync();
        await Until(() => !monitor.IsRunning, "stopped again");
        var c = monitor.ToCapture().Chunks;
        Assert.True(c[1].Us - c[0].Us >= 300_000, $"gap {c[1].Us - c[0].Us} µs"); // the pause between sessions is kept

        // other serial settings: a new recording
        monitor.BaudRate = 19200;
        monitor.Start();
        Assert.Equal(0, monitor.CaptureChunks);
        await monitor.StopAsync();
    }

    [AvaloniaFact]
    public async Task Captures_save_reopen_decode_again_and_export()
    {
        static byte[] Rtu(params byte[] body)
        {
            ushort c = ModbusFrameDecoder.Crc16(body);
            return [.. body, (byte)c, (byte)(c >> 8)];
        }
        var line = new FakeLine();
        await using var monitor = new BusMonitorViewModel(_ => line) { PortName = "COM-TAP", BaudRate = 19200 };
        monitor.Start();
        var req = Rtu(0x03, 0x04, 0x00, 0x00, 0x00, 0x01);
        line.Chunks.Enqueue(req[..3]);
        line.Chunks.Enqueue(req[3..]);
        await Task.Delay(40);
        line.Chunks.Enqueue(Rtu(0x03, 0x04, 0x02, 0x00, 0x2A));
        line.Chunks.Enqueue([0xEE]);
        await Until(() => { monitor.Drain(); return monitor.Frames >= 2 && monitor.GarbageBytes >= 1; }, "frames");
        await monitor.StopAsync();
        await Until(() => !monitor.IsRunning, "stopped");
        Assert.True(monitor.HasCapture);
        var live = monitor.Lines.Select(l => (l.Dir, l.Hex, l.Decoded)).ToList();

        var dir = Path.Combine(Path.GetTempPath(), $"gekpull-capture-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "bus" + BusCaptureFile.Extension);
            await monitor.SaveCaptureAsync(path);
            monitor.ClearCommand.Execute(null);
            Assert.False(monitor.HasCapture);
            monitor.BaudRate = 9600;

            await monitor.OpenCaptureAsync(path);
            Assert.Equal("bus" + BusCaptureFile.Extension, monitor.CaptureName);
            Assert.Equal(19200, monitor.BaudRate);
            Assert.Equal(live, monitor.Lines.Select(l => (l.Dir, l.Hex, l.Decoded)).ToList());
            Assert.Equal(1, monitor.SlaveStats.Single().Responses);
            Assert.NotNull(monitor.Lines.Single(l => l.IsResponse).Frame.ResponseMs); // times survive the file

            // the same bytes read as ASCII are no frames at all
            monitor.Framing = FrameProtocol.Ascii;
            monitor.RedecodeCommand.Execute(null);
            Assert.All(monitor.Lines, l => Assert.Equal("ERR", l.Dir));
            monitor.Framing = FrameProtocol.Rtu;
            monitor.RedecodeCommand.Execute(null);
            Assert.Equal(3, monitor.Lines.Count);

            // CSV: the frames shown, with the filter applied
            monitor.DirectionFilter = MonitorDirectionFilter.Responses;
            var csv = Path.Combine(dir, "bus.csv");
            monitor.ExportCsv(csv);
            var rows = File.ReadAllLines(csv);
            Assert.Equal(BusCapture.CsvHeader, rows[0].TrimStart('\uFEFF'));
            Assert.Equal(2, rows.Length);
            Assert.Contains(",RSP,3,4,", rows[1]);
            monitor.DirectionFilter = MonitorDirectionFilter.All;

            // PCAP: header with DLT_USER0, then one record per frame (garbage left out)
            var pcap = Path.Combine(dir, "bus.pcap");
            monitor.ExportPcap(pcap);
            var b = File.ReadAllBytes(pcap);
            Assert.Equal(0xA1B2C3D4u, BitConverter.ToUInt32(b, 0));
            Assert.Equal(147u, BitConverter.ToUInt32(b, 20));
            int pos = 24, records = 0;
            while (pos < b.Length)
            {
                int len = (int)BitConverter.ToUInt32(b, pos + 8);
                Assert.Equal(len, (int)BitConverter.ToUInt32(b, pos + 12));
                pos += 16 + len;
                records++;
            }
            Assert.Equal(b.Length, pos);
            Assert.Equal(2, records);
            Assert.Equal(req, b[40..(40 + req.Length)]);

            // not a capture
            var junk = Path.Combine(dir, "junk" + BusCaptureFile.Extension);
            await File.WriteAllTextAsync(junk, "{\"version\": 1}");
            await Assert.ThrowsAsync<InvalidDataException>(() => monitor.OpenCaptureAsync(junk));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Slave_filter_parses_lists_and_ranges()
    {
        Assert.True(BusMonitorViewModel.TryParseSlaves("1, 3-5;17", out var set));
        Assert.Equal([1, 3, 4, 5, 17], set.Order());
        Assert.False(BusMonitorViewModel.TryParseSlaves("5-3", out _));
        Assert.False(BusMonitorViewModel.TryParseSlaves("256", out _));
    }

    [AvaloniaFact]
    public async Task Monitor_settings_and_tab_are_saved_in_the_workspace()
    {
        var path = Path.Combine(Path.GetTempPath(), $"gekpull-monitor-{Guid.NewGuid():N}{Workspace.Extension}");
        try
        {
            _vm.Monitor.PortName = "/dev/cu.tap";
            _vm.Monitor.BaudRate = 19200;
            _vm.Monitor.Parity = System.IO.Ports.Parity.Even;
            _vm.Monitor.Framing = FrameProtocol.Ascii;
            _vm.OpenBusMonitorCommand.Execute(null);
            Assert.True(await _vm.SaveWorkspaceAsync(path));

            _vm.Monitor.BaudRate = 9600;
            _vm.Monitor.Framing = FrameProtocol.Rtu;
            _vm.NewWorkspaceCommand.Execute(null);
            Assert.True(await _vm.LoadWorkspaceAsync(path));
            Assert.Equal((19200, System.IO.Ports.Parity.Even, FrameProtocol.Ascii, "/dev/cu.tap"),
                (_vm.Monitor.BaudRate, _vm.Monitor.Parity, _vm.Monitor.Framing, _vm.Monitor.PortName));
            Assert.Contains(_vm.Monitor, _vm.Documents);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---------- two-port tap (spec 14 CAP-2) ----------

    [AvaloniaFact]
    public async Task Two_port_tap_knows_directions_times_answers_and_saves_them()
    {
        var lineA = new FakeLine();
        var lineB = new FakeLine();
        var opened = new List<string>();
        await using var monitor = new BusMonitorViewModel(s =>
        {
            opened.Add(s.PortName);
            Assert.Null(s.PortB); // each factory call is one port alone
            return s.PortName == "COM-A" ? lineA : s.PortName == "COM-B" ? lineB : throw new InvalidOperationException(s.PortName);
        }) { PortName = "COM-A", PortNameB = "COM-B", Mode = BusTapMode.TwoPort, BaudRate = 19200 };
        Assert.Equal("RTU A=COM-A B=COM-B 19200 8N1", monitor.Settings.Describe());
        Assert.Equal("Port A (master → slave)", monitor.PortLabel);

        monitor.Start();
        await Until(() => monitor.Status.StartsWith("Listening", StringComparison.Ordinal), "monitor listening");
        Assert.Equal(["COM-A", "COM-B"], opened);

        async Task Send(FakeLine line, byte[] frame, int frames)
        {
            line.Chunks.Enqueue(frame);
            await Until(() => { monitor.Drain(); return monitor.Frames >= frames; }, $"{frames} frames");
        }
        // an FC06 answer echoes its request: on one bus it could be either, here the port says which
        await Send(lineA, Crc(0x01, 0x06, 0x00, 0x05, 0x12, 0x34), 1);
        await Task.Delay(20);
        await Send(lineB, Crc(0x01, 0x06, 0x00, 0x05, 0x12, 0x34), 2);
        await Send(lineA, Crc(0x07, 0x03, 0x00, 0x10, 0x00, 0x01), 3);   // slave 7 never answers
        await Send(lineA, Crc(0x01, 0x03, 0x00, 0x00, 0x00, 0x02), 4);
        await Task.Delay(20);
        await Send(lineB, Crc(0x01, 0x03, 0x04, 0x00, 0x0A, 0x00, 0x0B), 5);
        await Send(lineA, Crc(0x01, 0x03, 0x00, 0x00, 0x00, 0x02), 6);
        await Send(lineB, Crc(0x01, 0x83, 0x02), 7);
        await monitor.StopAsync();
        await Until(() => !monitor.IsRunning, "stopped");
        Assert.True(lineA.Disposed && lineB.Disposed);

        Assert.Equal(["REQ", "RSP", "REQ", "REQ", "RSP", "REQ", "RSP"], monitor.Lines.Select(l => l.Dir));
        Assert.Equal([BusPort.A, BusPort.B, BusPort.A, BusPort.A, BusPort.B, BusPort.A, BusPort.B], monitor.Lines.Select(l => l.Frame.Port));
        Assert.True(monitor.Lines[1].Frame.ResponseMs >= 15, $"response {monitor.Lines[1].Frame.ResponseMs} ms");
        Assert.True(monitor.Lines[4].Frame.ResponseMs >= 15);
        Assert.Contains("Read Holding Registers", monitor.Lines[4].Decoded);
        Assert.Equal(1, monitor.NoResponses);
        Assert.Equal(1, monitor.SlaveStats.Single(s => s.Slave == 7).NoResponse);
        var one = monitor.SlaveStats.Single(s => s.Slave == 1);
        Assert.Equal((3, 3, 1), (one.Requests, one.Responses, one.Exceptions));
        Assert.NotEmpty(one.Timing);
        Assert.All(monitor.ToCapture().Chunks, c => Assert.NotEqual(BusPort.Bus, c.Port));
        Assert.Equal("COM-B", monitor.ToCapture().Settings.PortB);
        var live = monitor.Lines.Select(l => (l.Dir, l.Hex, l.Decoded, l.ResponseText)).ToList();

        // the capture reopens as a two-port capture with the same lines, times and counts
        var path = Path.Combine(Path.GetTempPath(), $"gekpull-tap-{Guid.NewGuid():N}{BusCaptureFile.Extension}");
        try
        {
            await monitor.SaveCaptureAsync(path);
            Assert.Contains("\"port\": \"A\"", (await File.ReadAllTextAsync(path)).Replace("\":\"", "\": \""));
            await using var other = new BusMonitorViewModel(_ => new FakeLine());
            await other.OpenCaptureAsync(path);
            Assert.Equal(BusTapMode.TwoPort, other.Mode);
            Assert.Equal(("COM-A", "COM-B"), (other.PortName, other.PortNameB));
            Assert.Equal(live, other.Lines.Select(l => (l.Dir, l.Hex, l.Decoded, l.ResponseText)).ToList());
            Assert.Equal(1, other.NoResponses);
            other.RedecodeCommand.Execute(null);
            Assert.Equal(live, other.Lines.Select(l => (l.Dir, l.Hex, l.Decoded, l.ResponseText)).ToList());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [AvaloniaFact]
    public async Task Two_port_tap_refuses_one_port_twice_and_says_which_port_failed()
    {
        await using var same = new BusMonitorViewModel(_ => new FakeLine()) { PortName = "COM-A", PortNameB = "COM-A", Mode = BusTapMode.TwoPort };
        same.Start();
        Assert.False(same.IsRunning);
        Assert.Contains("different", same.Status);

        var a = new FakeLine();
        await using var monitor = new BusMonitorViewModel(s => s.PortName == "COM-B" ? throw new UnauthorizedAccessException("Access denied.") : a)
            { PortName = "COM-A", PortNameB = "COM-B", Mode = BusTapMode.TwoPort };
        monitor.Start();
        await Until(() => !monitor.IsRunning, "stopped");
        Assert.Equal("Stopped: Port B (COM-B): Access denied.", monitor.Status);
        Assert.True(a.Disposed); // port A is closed again when B fails to open
    }

    [Fact]
    public async Task A_single_port_capture_file_is_unchanged()
    {
        var path = Path.Combine(Path.GetTempPath(), $"gekpull-one-{Guid.NewGuid():N}{BusCaptureFile.Extension}");
        try
        {
            await new BusCaptureFile(BusCaptureFile.CurrentVersion, DateTimeOffset.Now,
                new CaptureSettings("COM-TAP", 9600, System.IO.Ports.Parity.None, 8, System.IO.Ports.StopBits.One, FrameProtocol.Rtu),
                [new CaptureChunk(0, "01")]).SaveAsync(path);
            var json = await File.ReadAllTextAsync(path);
            Assert.DoesNotContain("port\"", json.Replace("portName", ""), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("portB", json);
            var back = await BusCaptureFile.LoadAsync(path);
            Assert.Equal(BusPort.Bus, back.Chunks[0].Port);
            Assert.Null(back.Settings.PortB);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [AvaloniaFact]
    public async Task Two_port_settings_are_saved_in_the_workspace()
    {
        var path = Path.Combine(Path.GetTempPath(), $"gekpull-tap-{Guid.NewGuid():N}{Workspace.Extension}");
        try
        {
            _vm.Monitor.Mode = BusTapMode.TwoPort;
            _vm.Monitor.PortName = "/dev/cu.tx";
            _vm.Monitor.PortNameB = "/dev/cu.rx";
            Assert.True(await _vm.SaveWorkspaceAsync(path));
            _vm.NewWorkspaceCommand.Execute(null);
            _vm.Monitor.Mode = BusTapMode.Bus;
            _vm.Monitor.PortNameB = null;
            Assert.True(await _vm.LoadWorkspaceAsync(path));
            Assert.Equal((BusTapMode.TwoPort, "/dev/cu.tx", "/dev/cu.rx"), (_vm.Monitor.Mode, _vm.Monitor.PortName, _vm.Monitor.PortNameB));

            // an older workspace without the new members loads as one bus port
            await _vm.Monitor.ApplyAsync(new WorkspaceMonitor("/dev/cu.tap"));
            Assert.Equal(BusTapMode.Bus, _vm.Monitor.Mode);
            Assert.Null(_vm.Monitor.Settings.PortB);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---------- control lines (spec 14 V-4) ----------

    /// <summary>A line whose modem inputs the test sets; frames still come from <see cref="FakeLine.Chunks"/>.</summary>
    private sealed class ModemLine : IBusSource
    {
        public readonly FakeLine Bytes = new();
        public volatile bool Cts, Dsr, Dcd;
        public int Rings;
        public int Read(byte[] buffer) => Bytes.Read(buffer);
        public ControlLineLevels? ReadControlLines() => new(Cts, Dsr, Dcd, Volatile.Read(ref Rings));
        public void Dispose() => Bytes.Dispose();
    }

    private static double Seconds(string time) => double.Parse(time, System.Globalization.CultureInfo.InvariantCulture);

    [AvaloniaFact]
    public async Task Control_lines_show_their_states_and_log_changes_in_time_order()
    {
        var line = new ModemLine { Cts = true };
        await using var monitor = new BusMonitorViewModel(_ => line) { PortName = "COM-TAP" };
        var port = Assert.Single(monitor.ControlLinePorts);
        Assert.Equal(BusPort.Bus, port.Port);
        Assert.All(port.Lines, l => Assert.Null(l.State));
        Assert.Equal("CTS unknown", port.Lines[0].ToString());

        monitor.Start();
        await Until(() => { monitor.Drain(); return port.Lines[0].State is not null; }, "initial levels");
        Assert.Equal([true, false, false, null], port.Lines.Select(l => l.State));
        Assert.Equal("CTS on", port.Lines[0].AccessibleName);
        Assert.Equal("DSR off", port.Lines[1].AccessibleName);
        Assert.Empty(monitor.ControlLineLog); // the levels at the start are no change

        line.Bytes.Chunks.Enqueue(Crc(0x01, 0x03, 0x00, 0x00, 0x00, 0x01));
        await Until(() => { monitor.Drain(); return monitor.Lines.Count > 0; }, "a frame");
        line.Dsr = true;
        await Until(() => { monitor.Drain(); return monitor.ControlLineLog.Count >= 1; }, "DSR change");
        line.Cts = false;
        await Until(() => { monitor.Drain(); return monitor.ControlLineLog.Count >= 2; }, "CTS change");
        Interlocked.Increment(ref line.Rings);
        await Until(() => { monitor.Drain(); return monitor.ControlLineLog.Count >= 3; }, "ring");
        Assert.True(port.Lines[3].IsOn); // RI lights for a moment
        await monitor.StopAsync();
        await Until(() => !monitor.IsRunning, "stopped");

        Assert.Equal(["DSR on", "CTS off", "RI ring"], monitor.ControlLineLog.Select(e => e.Text));
        Assert.All(monitor.ControlLineLog, e => Assert.Equal(BusPort.Bus, e.Port));
        var times = monitor.ControlLineLog.Select(e => Seconds(e.Time)).ToList();
        Assert.Equal(times.Order(), times);
        Assert.True(times[0] >= Seconds(monitor.Lines[0].Time), "the log runs on the frames' clock");
        Assert.Matches(@"^\d+\.\d{4} s DSR on$", monitor.ControlLineLog[0].ToString());
        Assert.Equal([false, true, false], port.Lines.Take(3).Select(l => l.State));

        // the changes go into the capture file and come back with it
        var path = Path.Combine(Path.GetTempPath(), $"gekpull-lines-{Guid.NewGuid():N}{BusCaptureFile.Extension}");
        try
        {
            await monitor.SaveCaptureAsync(path);
            Assert.Contains("controlLines", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
            await using var other = new BusMonitorViewModel(_ => new FakeLine());
            await other.OpenCaptureAsync(path);
            Assert.Equal(monitor.ControlLineLog, other.ControlLineLog);
            Assert.Equal([false, true, null, false], other.ControlLinePorts.Single().Lines.Select(l => l.State));
            Assert.Equal(monitor.ToCapture().ControlLines, other.ToCapture().ControlLines);
        }
        finally
        {
            File.Delete(path);
        }

        // Clear empties the log and the recording's changes
        monitor.ClearCommand.Execute(null);
        Assert.Empty(monitor.ControlLineLog);
        Assert.Null(monitor.ToCapture().ControlLines);
    }

    [AvaloniaFact]
    public async Task Ports_without_control_lines_stay_unknown_and_add_nothing_to_captures()
    {
        var line = new FakeLine(); // the interface's default: not reported
        await using var monitor = new BusMonitorViewModel(_ => line) { PortName = "COM-TAP" };
        monitor.Start();
        line.Chunks.Enqueue(Crc(0x01, 0x03, 0x00, 0x00, 0x00, 0x01));
        await Until(() => { monitor.Drain(); return monitor.Lines.Count > 0; }, "a frame");
        await monitor.StopAsync();
        await Until(() => !monitor.IsRunning, "stopped");
        Assert.All(monitor.ControlLinePorts.Single().Lines, l => Assert.True(l.IsUnknown));
        Assert.Empty(monitor.ControlLineLog);
        var path = Path.Combine(Path.GetTempPath(), $"gekpull-nolines-{Guid.NewGuid():N}{BusCaptureFile.Extension}");
        try
        {
            await monitor.SaveCaptureAsync(path);
            Assert.DoesNotContain("controlLines", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)); // same file as before V-4
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>A port whose modem-status read fails (e.g. a pseudo-terminal): frames go on, lines stay unknown.</summary>
    private sealed class BrokenModemLine : IBusSource
    {
        public readonly FakeLine Bytes = new();
        public int Asked;
        public int Read(byte[] buffer) => Bytes.Read(buffer);
        public ControlLineLevels? ReadControlLines() { Asked++; throw new IOException("Inappropriate ioctl for device"); }
        public void Dispose() => Bytes.Dispose();
    }

    [AvaloniaFact]
    public async Task A_failing_control_line_read_does_not_stop_the_capture()
    {
        var line = new BrokenModemLine();
        await using var monitor = new BusMonitorViewModel(_ => line) { PortName = "COM-TAP" };
        monitor.Start();
        line.Bytes.Chunks.Enqueue(Crc(0x01, 0x03, 0x00, 0x00, 0x00, 0x01));
        await Until(() => { monitor.Drain(); return monitor.Lines.Count > 0; }, "a frame");
        await Task.Delay(100);
        Assert.True(monitor.IsRunning);
        Assert.Equal(1, line.Asked); // not asked again
        Assert.All(monitor.ControlLinePorts.Single().Lines, l => Assert.Null(l.State));
        await monitor.StopAsync();
    }

    [AvaloniaFact]
    public async Task Two_port_tap_reports_control_lines_per_port()
    {
        var a = new ModemLine { Dcd = true };
        var b = new ModemLine();
        await using var monitor = new BusMonitorViewModel(s => s.PortName == "COM-A" ? a : b)
            { PortName = "COM-A", PortNameB = "COM-B", Mode = BusTapMode.TwoPort };
        Assert.Equal([BusPort.A, BusPort.B], monitor.ControlLinePorts.Select(p => p.Port));
        monitor.Start();
        var pa = monitor.ControlLinePorts[0];
        var pb = monitor.ControlLinePorts[1];
        await Until(() => { monitor.Drain(); return pa.Lines[0].State is not null && pb.Lines[0].State is not null; }, "initial levels");
        Assert.True(pa.Lines[(int)ControlLine.Dcd].IsOn);
        Assert.True(pb.Lines[(int)ControlLine.Dcd].IsOff);
        Assert.Equal("Port A DCD on", pa.Lines[(int)ControlLine.Dcd].AccessibleName);

        b.Cts = true;
        await Until(() => { monitor.Drain(); return monitor.ControlLineLog.Count >= 1; }, "CTS on B");
        a.Dcd = false;
        await Until(() => { monitor.Drain(); return monitor.ControlLineLog.Count >= 2; }, "DCD on A");
        await monitor.StopAsync();
        await Until(() => !monitor.IsRunning, "stopped");

        Assert.Equal([(BusPort.B, "CTS on"), (BusPort.A, "DCD off")], monitor.ControlLineLog.Select(e => (e.Port, e.Text)));
        Assert.Matches(@" s Port B CTS on$", monitor.ControlLineLog[0].ToString());
        Assert.True(pb.Lines[(int)ControlLine.Cts].IsOn);
        Assert.False(pa.Lines[(int)ControlLine.Cts].IsOn);
        Assert.True(pa.Lines[(int)ControlLine.Dcd].IsOff);
        Assert.Equal([BusPort.B, BusPort.A], monitor.ToCapture().ControlLines!.Select(c => c.Port));
    }
}
