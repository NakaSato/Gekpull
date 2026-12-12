using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Avalonia.Headless.XUnit;
using Gekpull.Models;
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
        var pass = _vm.PassThrough;
        pass.ListenPort = listenPort;
        pass.TargetHost = "127.0.0.1";
        pass.TargetPort = deadPort; // nothing listens there
        pass.Start();
        using var app = new TcpClient();
        await app.ConnectAsync(IPAddress.Loopback, listenPort);
        await app.GetStream().WriteAsync(new byte[] { 0, 1, 0, 0, 0, 6, 1, 3, 0, 0, 0, 1 });
        await Until(() => { pass.Drain(); return pass.Log.Any(l => l.Contains("Can't reach the device")); }, "unreachable logged");
        Assert.Equal(1, pass.Applications);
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
}
