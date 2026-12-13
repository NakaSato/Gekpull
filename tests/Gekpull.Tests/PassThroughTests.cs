using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Avalonia.Headless.XUnit;
using Gekpull.Models;
using Gekpull.Services;
using Gekpull.Simulator;
using Gekpull.ViewModels;

namespace Gekpull.Tests;

/// <summary>The TCP pass-through (spec 14 CAP-4): the app's master polls the simulator through it.</summary>
public sealed class PassThroughTests : IAsyncDisposable
{
    private readonly MainViewModel _vm = new();

    public async ValueTask DisposeAsync() => await _vm.DisposeAsync();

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

    [AvaloniaTheory]
    [InlineData(SimTransport.Tcp, ConnectionKind.Tcp, FrameProtocol.Tcp)]
    [InlineData(SimTransport.RtuOverTcp, ConnectionKind.RtuOverTcp, FrameProtocol.Rtu)]
    public async Task Master_polls_the_simulator_through_the_pass_through(SimTransport simTransport, ConnectionKind kind, FrameProtocol framing)
    {
        int devicePort = FreePort(), listenPort = FreePort();
        var sim = _vm.Simulator;
        sim.Transport = simTransport;
        sim.TcpPort = devicePort;
        var reg = sim.Slaves[0].Row(SimTable.HoldingRegisters, 2)!;
        Assert.True(sim.Slaves[0].TrySetValue(reg, "1234", out _));
        sim.Start();
        await Until(() => sim.IsListening, "simulator listening");

        var pass = _vm.PassThrough;
        pass.ListenPort = listenPort;
        pass.TargetHost = "127.0.0.1";
        pass.TargetPort = devicePort;
        pass.Framing = framing;
        pass.Start();
        Assert.True(pass.IsRunning, pass.Status);

        var conn = _vm.Connections[0];
        conn.ConnectionKind = kind;
        conn.Host = "127.0.0.1";
        conn.TcpPort = listenPort;
        var poll = conn.Polls[0];
        poll.IntervalMs = 50;
        poll.Count = 4;
        conn.ConnectCommand.Execute(null);
        await Until(() => poll.OkCount >= 3, "polls through the pass-through");
        Assert.Equal(1234, poll.Registers[2].Value); // relayed unchanged

        await Until(() => { pass.Drain(); return pass.UnitStats.FirstOrDefault()?.Responses >= 3; }, "frames shown");
        Assert.Equal(1, pass.Applications);
        Assert.Equal(1, pass.DeviceLinks);
        var rsp = pass.Lines.First(l => l.IsResponse);
        Assert.Contains("Read Holding Registers", rsp.Decoded);
        Assert.StartsWith("#1 · ", rsp.Decoded);
        Assert.NotNull(rsp.ResponseText);
        Assert.Equal(0, pass.Problems);
        Assert.NotEmpty(pass.UnitStats[0].Timing);

        // the application reconnects: the device link stays open and is used again (MON-4)
        await conn.Service.StopAsync();
        await Until(() => { pass.Drain(); return pass.Applications == 0; }, "application gone");
        Assert.Equal(1, pass.DeviceLinks);
        long okBefore = poll.OkCount;
        conn.ConnectCommand.Execute(null);
        await Until(() => poll.OkCount >= okBefore + 2, "polls after reconnecting");
        await Until(() => { pass.Drain(); return pass.Log.Any(l => l.Contains("uses the open device connection")); }, "device link reused");
        Assert.Equal(1, pass.DeviceLinks);

        await conn.Service.StopAsync();
        await pass.StopAsync();
        await Until(() => !pass.IsRunning, "pass-through stopped");
        Assert.Equal(0, pass.DeviceLinks);
    }

    [AvaloniaFact]
    public async Task An_unreachable_device_is_logged_and_the_application_stays_connected()
    {
        int listenPort = FreePort(), deadPort = FreePort();
        while (deadPort == listenPort)
            deadPort = FreePort();
        var pass = _vm.PassThrough;
        pass.ListenPort = listenPort;
        pass.TargetHost = "127.0.0.1";
        pass.TargetPort = deadPort; // nothing listens there
        pass.Start();
        Assert.True(pass.IsRunning, pass.Status);
        using var app = new TcpClient();
        await app.ConnectAsync(IPAddress.Loopback, listenPort);
        await app.GetStream().WriteAsync(new byte[] { 0, 1, 0, 0, 0, 6, 1, 3, 0, 0, 0, 1 });
        await Until(() => { pass.Drain(); return pass.Log.Any(l => l.Contains("Can't reach the device")); }, "unreachable logged");
        // the counts arrive by a posted update, the log by the queue drained above
        await Until(() => pass.Applications == 1, "application counted");
        Assert.Equal(0, pass.DeviceLinks);
        Assert.Equal("REQ", Assert.Single(pass.Lines).Dir);
        await pass.StopAsync();
    }

    [AvaloniaFact]
    public void Settings_are_checked_before_listening()
    {
        var pass = _vm.PassThrough;
        pass.TargetHost = "";
        pass.Start();
        Assert.False(pass.IsRunning);
        Assert.StartsWith("Enter the device", pass.Status);
        pass.TargetHost = "127.0.0.1";
        pass.TargetPort = pass.ListenPort;
        pass.Start();
        Assert.False(pass.IsRunning);
        Assert.Contains("can't be this pass-through", pass.Status);
    }

    /// <summary>Starts the simulator (Modbus TCP) and the pass-through in front of it, and polls through it until some frames are relayed.</summary>
    private async Task<(ConnectionViewModel Conn, PassThroughViewModel Pass)> RelaySomeAsync()
    {
        int devicePort = FreePort(), listenPort = FreePort();
        var sim = _vm.Simulator;
        sim.Transport = SimTransport.Tcp;
        sim.TcpPort = devicePort;
        sim.Start();
        await Until(() => sim.IsListening, "simulator listening");
        var pass = _vm.PassThrough;
        pass.ListenPort = listenPort;
        pass.TargetHost = "127.0.0.1";
        pass.TargetPort = devicePort;
        pass.Framing = FrameProtocol.Tcp;
        pass.Start();
        Assert.True(pass.IsRunning, pass.Status);
        var conn = _vm.Connections[0];
        conn.ConnectionKind = ConnectionKind.Tcp;
        conn.Host = "127.0.0.1";
        conn.TcpPort = listenPort;
        conn.Polls[0].IntervalMs = 50;
        conn.Polls[0].Count = 4;
        conn.ConnectCommand.Execute(null);
        await Until(() => { pass.Drain(); return pass.UnitStats.FirstOrDefault()?.Responses >= 4; }, "frames relayed");
        return (conn, pass);
    }

    private static byte[] Rtu(params byte[] body)
    {
        ushort c = ModbusFrameDecoder.Crc16(body);
        return [.. body, (byte)c, (byte)(c >> 8)];
    }

    [AvaloniaFact]
    public async Task Captures_save_reopen_decode_again_and_export()
    {
        var (conn, pass) = await RelaySomeAsync();
        await conn.Service.StopAsync();
        await pass.StopAsync();
        await Until(() => !pass.IsRunning, "pass-through stopped");
        Assert.True(pass.HasCapture);
        Assert.True(pass.CaptureChunks >= 8);
        var live = pass.Lines.Select(l => (l.Dir, l.Hex, l.Decoded)).ToList();
        int responses = pass.UnitStats[0].Responses;

        var dir = Path.Combine(Path.GetTempPath(), $"gekpull-pass-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "relay" + PassCaptureFile.Extension);
            await pass.SaveCaptureAsync(path);
            pass.ClearCommand.Execute(null);
            Assert.False(pass.HasCapture);
            Assert.Empty(pass.Lines);
            pass.TargetHost = "elsewhere";
            pass.Framing = FrameProtocol.Rtu;

            await pass.OpenCaptureAsync(path);
            Assert.Equal("relay" + PassCaptureFile.Extension, pass.CaptureName);
            Assert.Equal("127.0.0.1", pass.TargetHost);
            Assert.Equal(FrameProtocol.Tcp, pass.Framing);
            Assert.Equal(live, pass.Lines.Select(l => (l.Dir, l.Hex, l.Decoded)).ToList());
            Assert.Equal(responses, pass.UnitStats[0].Responses);
            Assert.All(pass.Lines.Where(l => l.IsResponse), l => Assert.NotNull(l.Frame.ResponseMs)); // paired by transaction ID, times kept
            Assert.All(pass.Lines, l => Assert.Equal(1, pass.ClientOf(l)));

            // the same bytes read as RTU over TCP are no good frames
            pass.Framing = FrameProtocol.Rtu;
            pass.RedecodeCommand.Execute(null);
            Assert.NotEmpty(pass.Lines);
            Assert.All(pass.Lines, l => Assert.True(l.IsProblem, l.ToString()));
            pass.Framing = FrameProtocol.Tcp;
            pass.RedecodeCommand.Execute(null);
            Assert.Equal(live, pass.Lines.Select(l => (l.Dir, l.Hex, l.Decoded)).ToList());

            var csv = Path.Combine(dir, "relay.csv");
            pass.ExportCsv(csv);
            var rows = File.ReadAllLines(csv);
            Assert.Equal(PassCapture.CsvHeader, rows[0].TrimStart('﻿'));
            Assert.Equal(pass.Lines.Count + 1, rows.Length);
            Assert.Contains(rows, r => r.Contains(",1,RSP,1,3,", StringComparison.Ordinal));

            var pcap = Path.Combine(dir, "relay.pcap");
            pass.ExportPcap(pcap);
            var b = File.ReadAllBytes(pcap);
            Assert.Equal(0xA1B2C3D4u, BitConverter.ToUInt32(b, 0));
            Assert.Equal(147u, BitConverter.ToUInt32(b, 20));
            int pos = 24, records = 0;
            while (pos < b.Length)
            {
                pos += 16 + (int)BitConverter.ToUInt32(b, pos + 8);
                records++;
            }
            Assert.Equal(b.Length, pos);
            Assert.Equal(pass.Lines.Count, records);
            Assert.Equal(pass.Lines[0].Frame.Data, b[40..(40 + pass.Lines[0].Frame.Data.Length)]);
            Assert.Contains("mbtcp", pass.Status);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [AvaloniaFact]
    public async Task A_replay_pairs_per_connection_with_the_recorded_times()
    {
        var req1 = Rtu(1, 3, 0, 0, 0, 1);
        var req2 = Rtu(2, 3, 0, 5, 0, 1);
        var rsp1 = Rtu(1, 3, 2, 0, 7);
        var rsp2 = Rtu(2, 0x83, 2);
        PassCaptureChunk C(long us, int client, bool app, byte[] d) => new(us, client, app, BusCapture.Hex(d));
        var file = new PassCaptureFile(PassCaptureFile.CurrentVersion, DateTimeOffset.Now,
            new PassCaptureSettings("127.0.0.1", 1503, "10.0.0.5", 502, FrameProtocol.Rtu),
            [
                C(1_000, 1, true, req1[..3]), C(1_500, 1, true, req1[3..]),
                C(2_000, 2, true, req2),
                C(13_500, 1, false, rsp1), // 12 ms after request 1 ended
                C(32_000, 2, false, rsp2), // 30 ms after request 2
            ]);
        var path = Path.Combine(Path.GetTempPath(), $"gekpull-pass-{Guid.NewGuid():N}{PassCaptureFile.Extension}");
        try
        {
            await file.SaveAsync(path);
            var pass = _vm.PassThrough;
            await pass.OpenCaptureAsync(path);
            Assert.Equal(FrameProtocol.Rtu, pass.Framing);
            Assert.Equal("10.0.0.5", pass.TargetHost);
            Assert.Equal(["REQ", "REQ", "RSP", "RSP"], pass.Lines.Select(l => l.Dir));
            Assert.Equal([1, 2, 1, 2], pass.Lines.Select(pass.ClientOf));
            Assert.Equal(12.0, pass.Lines[2].Frame.ResponseMs!.Value, 1);
            Assert.Equal(30.0, pass.Lines[3].Frame.ResponseMs!.Value, 1);
            Assert.StartsWith("#2 · ", pass.Lines[3].Decoded);
            Assert.True(pass.Lines[3].IsProblem); // exception
            Assert.Equal("0.0010", pass.Lines[0].Time);
            Assert.Equal(2, pass.UnitStats.Count);
            Assert.Equal(1, pass.UnitStats[1].Exceptions);

            // RTU frames read as Modbus TCP: no MBAP header anywhere
            pass.Framing = FrameProtocol.Tcp;
            pass.RedecodeCommand.Execute(null);
            Assert.NotEmpty(pass.Lines);
            Assert.All(pass.Lines, l => Assert.Equal("ERR", l.Dir));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [AvaloniaFact]
    public async Task A_damaged_or_foreign_capture_is_refused_and_changes_nothing()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"gekpull-pass-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var pass = _vm.PassThrough;
            var good = Path.Combine(dir, "good" + PassCaptureFile.Extension);
            await new PassCaptureFile(PassCaptureFile.CurrentVersion, DateTimeOffset.Now,
                new PassCaptureSettings("127.0.0.1", 1503, "10.0.0.5", 502, FrameProtocol.Rtu),
                [new PassCaptureChunk(0, 1, true, BusCapture.Hex(Rtu(1, 3, 0, 0, 0, 1)))]).SaveAsync(good);
            await pass.OpenCaptureAsync(good);
            var before = pass.Lines.ToList();
            Assert.Single(before);

            var bad = Path.Combine(dir, "bad" + PassCaptureFile.Extension);
            await new PassCaptureFile(PassCaptureFile.CurrentVersion, DateTimeOffset.Now,
                new PassCaptureSettings("0.0.0.0", 9999, "10.9.9.9", 1502, FrameProtocol.Tcp),
                [new PassCaptureChunk(0, 1, true, "0103"), new PassCaptureChunk(10, 1, false, "ZZ")]).SaveAsync(bad);
            await Assert.ThrowsAsync<InvalidDataException>(() => pass.OpenCaptureAsync(bad));

            // a Bus Monitor capture is a different kind of file
            var bus = Path.Combine(dir, "bus" + BusCaptureFile.Extension);
            await new BusCaptureFile(BusCaptureFile.CurrentVersion, DateTimeOffset.Now,
                new CaptureSettings("COM1", 9600, System.IO.Ports.Parity.None, 8, System.IO.Ports.StopBits.One, FrameProtocol.Rtu),
                [new CaptureChunk(0, "0103")]).SaveAsync(bus);
            await Assert.ThrowsAsync<InvalidDataException>(() => pass.OpenCaptureAsync(bus));
            var junk = Path.Combine(dir, "junk" + PassCaptureFile.Extension);
            await File.WriteAllTextAsync(junk, "{\"version\": 1}");
            await Assert.ThrowsAsync<InvalidDataException>(() => pass.OpenCaptureAsync(junk));

            Assert.Equal("good" + PassCaptureFile.Extension, pass.CaptureName);
            Assert.Equal("10.0.0.5", pass.TargetHost);
            Assert.Equal(FrameProtocol.Rtu, pass.Framing);
            Assert.Equal(before, pass.Lines.ToList());
            // and the Bus Monitor still opens its own file
            await _vm.Monitor.OpenCaptureAsync(bus);
            Assert.Equal("bus" + BusCaptureFile.Extension, _vm.Monitor.CaptureName);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [AvaloniaFact]
    public async Task Mcp_starts_reports_and_stops_the_pass_through()
    {
        var tools = new Gekpull.Mcp.PassThroughTools(_vm);
        var dto = await tools.Get();
        Assert.False(dto.Running);
        Assert.Empty(dto.Recent);
        await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => tools.Start(1503, "127.0.0.1", framing: "ascii"));
        await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => tools.Start(1503, "127.0.0.1", bindAddress: "not-an-ip"));
        // MCP can't open the relay to other computers: that would let them write to the device
        var wide = await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => tools.Start(1503, "127.0.0.1", bindAddress: "0.0.0.0"));
        Assert.Contains("loopback", wide.Message);
        await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => tools.Start(1503, "127.0.0.1", bindAddress: "192.168.1.5"));
        Assert.False(_vm.PassThrough.IsRunning);
        Assert.False(_vm.PassThrough.IsRunning);

        int devicePort = FreePort(), listenPort = FreePort();
        var sim = _vm.Simulator;
        sim.TcpPort = devicePort;
        sim.Start();
        await Until(() => sim.IsListening, "simulator listening");
        dto = await tools.Start(listenPort, "127.0.0.1", devicePort);
        Assert.True(dto.Running);
        Assert.Equal("tcp", dto.Framing);
        Assert.Same(_vm.PassThrough, _vm.ActiveDocument);

        var conn = _vm.Connections[0];
        conn.ConnectionKind = ConnectionKind.Tcp;
        conn.Host = "127.0.0.1";
        conn.TcpPort = listenPort;
        conn.Polls[0].IntervalMs = 50;
        conn.ConnectCommand.Execute(null);
        await Until(() => conn.Polls[0].OkCount >= 3, "polls through the pass-through");

        dto = await tools.Get(count: 4);
        Assert.Equal(1, dto.Applications);
        Assert.Equal(1, dto.DeviceLinks);
        Assert.Equal(4, dto.Recent.Length);
        Assert.All(dto.Recent, f => Assert.Equal(1, f.Connection));
        Assert.Contains(dto.Recent, f => f.Dir == "RSP" && f.ResponseMs is not null);
        Assert.Equal(1, Assert.Single(dto.Units).Unit);
        Assert.Contains(dto.Log, l => l.Contains("Application #1 connected"));
        var lastTime = double.Parse(dto.Recent[^1].Time, System.Globalization.CultureInfo.InvariantCulture);
        var newer = await tools.Get(count: 500, since: lastTime);
        Assert.All(newer.Recent, f => Assert.True(double.Parse(f.Time, System.Globalization.CultureInfo.InvariantCulture) > lastTime));

        await conn.Service.StopAsync();
        dto = await tools.Stop();
        Assert.False(dto.Running);
        Assert.Contains(_vm.Traffic.Snapshot(50, false), t => t.Text.Contains("[MCP] passthrough_stop"));
    }
}
