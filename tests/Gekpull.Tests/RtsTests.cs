using System.Diagnostics;
using System.IO.Ports;
using Gekpull.Models;
using Gekpull.Services;

namespace Gekpull.Tests;

/// <summary>RS-485 direction control by RTS (spec 14 §8, MT-4), against a fake serial line.</summary>
public class RtsTests
{
    /// <summary>Records RTS changes and writes with their time; the "driver buffer" drains after drainMs.</summary>
    private sealed class FakeLine(int drainMs = 0) : ISerialLine
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private double _writtenAt = double.NaN;
        public List<(double Ms, string What)> Log { get; } = [];
        public bool RtsEnable
        {
            get;
            set { field = value; Log.Add((_clock.Elapsed.TotalMilliseconds, value ? "RTS high" : "RTS low")); }
        }
        public int BytesToWrite => _clock.Elapsed.TotalMilliseconds - _writtenAt < drainMs ? 1 : 0;
        public void Write(byte[] buffer, int offset, int count)
        {
            _writtenAt = _clock.Elapsed.TotalMilliseconds;
            Log.Add((_writtenAt, $"write {count}"));
        }
    }

    private static readonly byte[] Frame = [0x01, 0x03, 0x00, 0x00, 0x00, 0x0A, 0xC5, 0xCD]; // FC03, 8 bytes

    [Fact]
    public void Hold_time_is_the_frame_plus_one_character()
    {
        // 8 bytes + 1 at 9600 8N1 (10 bits): 9.375 ms; at 19200 8E1 (11 bits): 5.16 ms
        Assert.Equal(9.375, RtsDirection.HoldMs(8, SerialTiming.BitsPerChar(8, Parity.None, StopBits.One), 9600), 3);
        Assert.Equal(5.156, RtsDirection.HoldMs(8, SerialTiming.BitsPerChar(8, Parity.Even, StopBits.One), 19200), 3);
        Assert.False(RtsDirection.IdleLevel(RtsControl.HighWhileSending));
        Assert.True(RtsDirection.IdleLevel(RtsControl.LowWhileSending));
    }

    [Fact]
    public void Rts_is_high_from_before_the_write_until_the_frame_has_left()
    {
        var line = new FakeLine();
        RtsDirection.Send(line, RtsControl.HighWhileSending, Frame, 0, Frame.Length, 10, 9600);
        Assert.Equal(["RTS high", "write 8", "RTS low"], line.Log.Select(l => l.What));
        // RTS is raised before Send starts its clock, so high → low is at least the hold time (frame + 1 character)
        double held = line.Log[2].Ms - line.Log[0].Ms;
        Assert.InRange(held, RtsDirection.HoldMs(8, 10, 9600), 200); // not released early (upper bound: a busy CI machine)
    }

    [Fact]
    public void Inverted_mode_drives_rts_low_while_sending()
    {
        var line = new FakeLine();
        RtsDirection.Send(line, RtsControl.LowWhileSending, Frame, 0, Frame.Length, 10, 115200);
        Assert.Equal(["RTS low", "write 8", "RTS high"], line.Log.Select(l => l.What));
    }

    [Fact]
    public void Release_waits_for_the_driver_buffer_to_drain()
    {
        var line = new FakeLine(drainMs: 30); // a slow USB adapter: bytes still queued long after the wire time
        RtsDirection.Send(line, RtsControl.HighWhileSending, Frame, 0, Frame.Length, 10, 115200);
        Assert.InRange(line.Log[2].Ms - line.Log[1].Ms, 29, 200);
    }

    [Fact]
    public void Off_leaves_rts_alone()
    {
        var line = new FakeLine();
        RtsDirection.Send(line, RtsControl.Off, Frame, 0, Frame.Length, 10, 9600);
        Assert.Equal(["write 8"], line.Log.Select(l => l.What));
    }

    [Fact]
    public void Rts_returns_to_receive_when_the_write_fails()
    {
        var line = new ThrowingLine();
        Assert.Throws<TimeoutException>(() => RtsDirection.Send(line, RtsControl.HighWhileSending, Frame, 0, Frame.Length, 10, 9600));
        Assert.False(line.RtsEnable);
    }

    private sealed class ThrowingLine : ISerialLine
    {
        public bool RtsEnable { get; set; }
        public int BytesToWrite => 0;
        public void Write(byte[] buffer, int offset, int count) => throw new TimeoutException();
    }

    [Fact]
    public void Description_shows_rts_mode()
    {
        var s = ConnectionSettings.Serial("COM3", 9600) with { Rts = RtsControl.HighWhileSending };
        Assert.Equal("RTU COM3 9600 8N1 · RTS", s.Describe());
        Assert.EndsWith("· RTS inverted", (s with { Rts = RtsControl.LowWhileSending }).Describe());
        Assert.Equal("RTU COM3 9600 8N1", (s with { Rts = RtsControl.Off }).Describe());
    }
}
