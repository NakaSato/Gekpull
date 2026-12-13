using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Avalonia.Headless.XUnit;
using Gekpull.Models;
using Gekpull.Services;
using Gekpull.ViewModels;

namespace Gekpull.Tests;

/// <summary>Regression tests for the review of the two-port tap and the TCP pass-through.</summary>
public sealed class ReviewFixTests
{
    private static byte[] Crc(params byte[] body)
    {
        ushort c = ModbusFrameDecoder.Crc16(body);
        return [.. body, (byte)c, (byte)(c >> 8)];
    }

    private static long Ms(double ms) => (long)(ms * Stopwatch.Frequency / 1000);

    [Fact]
    public void Two_port_tap_pairs_through_adapter_skew()
    {
        // port B's adapter delivers each response 6 ms before port A's adapter delivers its request
        var m = new BusTapMerger(FrameProtocol.Rtu, Ms(20));
        var noResp = new List<byte>();
        m.NoResponse += noResp.Add;
        var outp = new List<BusFrame>();
        long t0 = Ms(1000);
        outp.AddRange(m.Add(BusPort.B, Crc(0x01, 0x03, 0x02, 0x00, 0x2A), t0));
        outp.AddRange(m.Add(BusPort.A, Crc(0x01, 0x03, 0x00, 0x00, 0x00, 0x01), t0 + Ms(6)));
        outp.AddRange(m.Add(BusPort.B, Crc(0x01, 0x03, 0x02, 0x00, 0x2B), t0 + Ms(100)));
        outp.AddRange(m.Add(BusPort.A, Crc(0x01, 0x03, 0x00, 0x00, 0x00, 0x01), t0 + Ms(106)));
        outp.AddRange(m.Flush());
        Assert.Equal([BusDirection.Request, BusDirection.Response, BusDirection.Request, BusDirection.Response], outp.Select(f => f.Direction));
        Assert.All(outp.Where(f => f.Port == BusPort.B), f => Assert.InRange(f.ResponseMs!.Value, 0, 10));
        Assert.Empty(noResp);
    }

    [Fact]
    public void Two_port_tap_still_pairs_normally_and_counts_timeouts()
    {
        var m = new BusTapMerger(FrameProtocol.Rtu, Ms(20));
        var noResp = new List<byte>();
        m.NoResponse += noResp.Add;
        var outp = new List<BusFrame>();
        var req = Crc(0x01, 0x03, 0x00, 0x00, 0x00, 0x01);
        outp.AddRange(m.Add(BusPort.A, req, Ms(0)));
        outp.AddRange(m.Add(BusPort.B, Crc(0x01, 0x03, 0x02, 0x00, 0x2A), Ms(25)));
        // the next poll follows 5 ms after the response: it must not claim that response
        outp.AddRange(m.Add(BusPort.A, req, Ms(31)));
        outp.AddRange(m.Add(BusPort.A, req, Ms(200))); // the second got no answer
        outp.AddRange(m.Add(BusPort.B, Crc(0x01, 0x03, 0x02, 0x00, 0x2B), Ms(230)));
        outp.AddRange(m.Flush());
        Assert.Equal([BusDirection.Request, BusDirection.Response, BusDirection.Request, BusDirection.Request, BusDirection.Response],
            outp.Select(f => f.Direction));
        var rsp = outp.Where(f => f.Direction == BusDirection.Response).ToList();
        Assert.InRange(rsp[0].ResponseMs!.Value, 20, 26);
        Assert.InRange(rsp[1].ResponseMs!.Value, 25, 31);
        Assert.Equal([(byte)1], noResp);
    }

    [Fact]
    public async Task A_parked_device_link_never_hands_a_late_answer_to_the_next_application()
    {
        var dev = new TcpListener(IPAddress.Loopback, 0);
        dev.Start();
        int devPort = ((IPEndPoint)dev.LocalEndpoint).Port;
        using var devCts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            while (!devCts.IsCancellationRequested)
            {
                var c = await dev.AcceptTcpClientAsync(devCts.Token);
                _ = Task.Run(async () =>
                {
                    var s = c.GetStream();
                    var b = new byte[256];
                    while (true)
                    {
                        int n;
                        try { n = await s.ReadAsync(b); } catch { return; }
                        if (n == 0) return;
                        var req = Encoding.ASCII.GetString(b, 0, n);
                        await Task.Delay(200); // a slow device (answers within the settle time, after app #1 left)
                        try { await s.WriteAsync(Encoding.ASCII.GetBytes("RSP-" + req)); } catch { return; }
                    }
                });
            }
        });
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int listenPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        await using var pass = new TcpPassThroughService();
        var relayed = new ConcurrentQueue<PassChunk>();
        pass.Relayed += relayed.Enqueue;
        pass.Start(new PassThroughSettings("127.0.0.1", listenPort, "127.0.0.1", devPort));
        try
        {
            using (var app1 = new TcpClient())
            {
                await app1.ConnectAsync(IPAddress.Loopback, listenPort);
                await app1.GetStream().WriteAsync(Encoding.ASCII.GetBytes("A"));
                await Task.Delay(100); // gives up and leaves before the answer
            }
            await Task.Delay(100);
            using var app2 = new TcpClient();
            await app2.ConnectAsync(IPAddress.Loopback, listenPort);
            await app2.GetStream().WriteAsync(Encoding.ASCII.GetBytes("B"));
            var buf = new byte[64];
            using var to = new CancellationTokenSource(3000);
            int got = await app2.GetStream().ReadAsync(buf, to.Token);
            Assert.Equal("RSP-B", Encoding.ASCII.GetString(buf, 0, got));
            // app #1's late answer was still shown, against app #1
            Assert.Contains(relayed, c => c.Client == 1 && !c.FromApplication && Encoding.ASCII.GetString(c.Data) == "RSP-A");
        }
        finally
        {
            devCts.Cancel();
            dev.Stop();
        }
    }

    [Theory]
    [InlineData("::1", "::1")]
    [InlineData("127.0.0.1", "LOCALHOST")]
    [InlineData("0.0.0.0", "127.0.0.1")]
    [InlineData("127.0.0.1", "127.0.0.1")]
    public void A_pass_through_aimed_at_itself_is_refused(string bind, string target)
    {
        var s = new PassThroughSettings(bind, 1503, target, 1503);
        Assert.True(TcpPassThroughService.PointsAtItself(s));
        Assert.False(TcpPassThroughService.PointsAtItself(s with { TargetPort = 502 }));
        Assert.False(TcpPassThroughService.PointsAtItself(s with { TargetHost = "192.0.2.10" })); // a documentation address
    }

    [AvaloniaFact]
    public async Task Mcp_cannot_start_a_pass_through_that_loops()
    {
        await using var vm = new MainViewModel();
        var tools = new Gekpull.Mcp.PassThroughTools(vm);
        var ex = await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => tools.Start(1503, "::1", 1503, bindAddress: "::1"));
        Assert.Contains("itself", ex.Message);
        Assert.False(vm.PassThrough.IsRunning);
    }

    [AvaloniaFact]
    public async Task Decode_again_then_continue_keeps_pcap_times()
    {
        var q = new ConcurrentQueue<byte[]>();
        await using var monitor = new BusMonitorViewModel(_ => new QueueLine(q)) { PortName = "COM-L" };
        async Task Session(byte[] frame)
        {
            monitor.Start();
            q.Enqueue(frame);
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 2000 && !q.IsEmpty) { monitor.Drain(); await Task.Delay(10); }
            await Task.Delay(100);
            await monitor.StopAsync();
            while (monitor.IsRunning) await Task.Delay(10);
        }
        await Session(Crc(0x01, 0x03, 0x00, 0x00, 0x00, 0x01));
        monitor.Redecode();
        await Session(Crc(0x01, 0x03, 0x00, 0x01, 0x00, 0x01));
        var path = Path.Combine(Path.GetTempPath(), $"gekpull-{Guid.NewGuid():N}.pcap");
        try
        {
            monitor.ExportPcap(path);
            var bytes = await File.ReadAllBytesAsync(path);
            long now = DateTimeOffset.Now.ToUnixTimeSeconds();
            uint sec1 = BitConverter.ToUInt32(bytes, 24);
            uint sec2 = BitConverter.ToUInt32(bytes, 24 + 16 + 8);
            Assert.InRange((long)sec1, now - 60, now + 1);
            Assert.InRange((long)sec2, (long)sec1, now + 1);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class QueueLine(ConcurrentQueue<byte[]> q) : IBusSource
    {
        public int Read(byte[] buffer)
        {
            if (!q.TryDequeue(out var c)) { Thread.Sleep(5); return 0; }
            c.CopyTo(buffer, 0);
            return c.Length;
        }
        public void Dispose() { }
    }
}
