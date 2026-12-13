using System.Collections.Concurrent;
using System.Diagnostics;
using Gekpull.Services;

namespace Gekpull.Tests;

/// <summary>Regression tests for the review of the serial pass-through's virtual port and device handling.</summary>
public sealed class SerialPassReviewTests
{
    private static void WaitFor(Func<bool> c, int ms = 3000)
    {
        var sw = Stopwatch.StartNew();
        while (!c() && sw.ElapsedMilliseconds < ms)
            Thread.Sleep(10);
    }

    private static List<byte> Collect(PseudoTerminal dev, int ms)
    {
        var got = new List<byte>();
        var buf = new byte[256];
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            int n = dev.Read(buf, 20);
            if (n > 0)
                got.AddRange(buf[..n]);
        }
        return got;
    }

    [Fact]
    public async Task An_application_that_doesnt_set_raw_mode_gets_no_echo_sent_to_the_device()
    {
        if (!PseudoTerminal.IsSupported)
            Assert.Skip("Needs pseudo-terminals (macOS, Linux)");
        using var dev = PseudoTerminal.Create(); // the "device": a pty whose other end the relay opens as its port
        var svc = new SerialPassThroughService();
        svc.Start(new SerialPassSettings(dev.Path, 19200));
        try
        {
            WaitFor(() => dev.Read(new byte[1], 20) == 0);
            Thread.Sleep(100);
            // a program that opens the port without configuring it (plain open(), like cat)
            using var app = new FileStream(svc.ApplicationPath!, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, 1, false);
            Thread.Sleep(200);
            dev.Write([0x01, 0x03, 0x02, 0x00, 0x0D]);
            Assert.Empty(Collect(dev, 500)); // the application sent nothing, so nothing reaches the device
        }
        finally
        {
            await svc.StopAsync();
        }
    }

    [Fact]
    public async Task Device_bytes_while_nobody_has_the_port_open_are_not_kept_for_the_next_application()
    {
        if (!PseudoTerminal.IsSupported)
            Assert.Skip("Needs pseudo-terminals (macOS, Linux)");
        using var dev = PseudoTerminal.Create();
        var notes = new ConcurrentQueue<string>();
        var svc = new SerialPassThroughService();
        svc.Note += notes.Enqueue;
        svc.Start(new SerialPassSettings(dev.Path, 19200));
        try
        {
            WaitFor(() => dev.Read(new byte[1], 20) == 0);
            Thread.Sleep(200);
            dev.Write([0xDE, 0xAD, 0xBE, 0xEF]); // a late answer after the application closed
            WaitFor(() => notes.Any(n => n.Contains("Response lost")));
            Assert.Contains(notes, n => n.Contains("Response lost"));
            using var sp = new System.IO.Ports.SerialPort(svc.ApplicationPath!, 19200) { ReadTimeout = 300 };
            sp.Open();
            var buf = new byte[16];
            int n = 0;
            try { n = sp.Read(buf, 0, 16); } catch (TimeoutException) { }
            Assert.Equal(0, n);
        }
        finally
        {
            await svc.StopAsync();
        }
    }

    // An unplugged USB adapter is noticed by its device file disappearing (SerialPassDevice.Read). A pty can't stand in
    // for that: while the relay holds its path open the path stays, so that check is untested without hardware.
}
