using System.Diagnostics;
using System.Text;
using Gekpull.Models;
using Gekpull.Services;

namespace Gekpull.Tests;

/// <summary>
/// The Bus Monitor's troubleshooting assistant (spec 14 §7): scripted bus timelines go through the real splitter, and
/// each pattern must raise its hint with enough evidence and stay quiet below the threshold.
/// </summary>
public class BusDiagnosticsTests
{
    private static readonly long Ms = Stopwatch.Frequency / 1000;

    private static byte[] Rtu(params byte[] body)
    {
        ushort c = ModbusFrameDecoder.Crc16(body);
        return [.. body, (byte)c, (byte)(c >> 8)];
    }

    private static byte[] Req(byte slave) => Rtu(slave, 0x03, 0x00, 0x64, 0x00, 0x01);         // FC03 at 100, 1 register
    private static byte[] Rsp(byte slave) => Rtu(slave, 0x03, 0x02, 0x00, slave);
    private static byte[] Bad(byte[] frame) => [.. frame[..^1], (byte)(frame[^1] ^ 0x5A)];       // damaged CRC
    private static byte[] Exc(byte slave, byte code) => Rtu(slave, 0x83, code);

    /// <summary>A bus timeline: chunks at given times (ms), each its own burst.</summary>
    private sealed class Bus
    {
        private readonly List<(byte[] Bytes, double At)> _chunks = [];
        public double T;

        public Bus At(double offsetMs, byte[] bytes)
        {
            _chunks.Add((bytes, T + offsetMs));
            return this;
        }

        /// <summary>Request now, response <paramref name="afterMs"/> later; the next poll 100 ms on.</summary>
        public Bus Poll(byte slave, byte[]? response = null, double afterMs = 20)
        {
            At(0, Req(slave));
            if (response is not null)
                At(afterMs, response);
            T += 100;
            return this;
        }

        public List<BusHint> Analyze()
        {
            var s = new BusFrameSplitter(FrameProtocol.Rtu, 20 * Ms);
            var frames = new List<BusFrame>();
            foreach (var (bytes, at) in _chunks.OrderBy(c => c.At))
                frames.AddRange(s.Add(bytes, (long)(at * Ms)));
            frames.AddRange(s.Flush());
            return BusDiagnostics.Analyze(frames);
        }
    }

    private static Bus CleanRounds(int rounds, params byte[] slaves)
    {
        var bus = new Bus();
        for (int r = 0; r < rounds; r++)
            foreach (var s in slaves)
                bus.Poll(s, Rsp(s));
        return bus;
    }

    [Fact]
    public void Clean_polling_raises_nothing()
    {
        Assert.Empty(CleanRounds(30, 1, 2, 3).Analyze());
        Assert.Empty(new Bus().Analyze());
    }

    // ---------- checksum errors ----------

    private static Bus WithBadResponses(Func<int, byte, bool> damaged)
    {
        var bus = new Bus();
        for (int r = 0; r < 20; r++)
            foreach (byte s in new byte[] { 1, 2, 3 })
                bus.Poll(s, damaged(r, s) ? Bad(Rsp(s)) : Rsp(s));
        return bus;
    }

    [Fact]
    public void Checksum_errors_on_several_slaves_point_to_the_physical_layer()
    {
        var hint = Assert.Single(WithBadResponses((r, s) => s != 3 && r % 6 == 0).Analyze());
        Assert.Equal("crc-bus", hint.Id);
        Assert.Contains("8 of 120 frames had bad checksums (6.7 %)", hint.Evidence);
        Assert.Contains("slaves 1, 2", hint.Evidence);
        Assert.Contains("termination", hint.Causes);
        Assert.Contains(hint.Title, hint.ToString());
    }

    [Fact]
    public void A_couple_of_checksum_errors_are_no_pattern()
    {
        Assert.Empty(WithBadResponses((r, s) => r == 5 && s == 1).Analyze());
        Assert.Empty(WithBadResponses((r, s) => r is 5 or 9 && s != 3).Analyze()); // 4 of 120: below 5 bad frames
    }

    [Fact]
    public void Checksum_errors_on_one_slave_point_to_that_device()
    {
        var hint = Assert.Single(WithBadResponses((r, s) => s == 3 && r % 5 == 0).Analyze());
        Assert.Equal("crc-slave", hint.Id);
        Assert.Equal("Checksum errors on slave 3 only", hint.Title);
        Assert.Contains("4 of 40 frames from slave 3 had bad checksums; 0 of 80 from slaves 1, 2", hint.Evidence);
    }

    [Fact]
    public void Two_bad_frames_on_one_slave_are_no_pattern()
    {
        Assert.Empty(WithBadResponses((r, s) => s == 3 && r is 4 or 12).Analyze());
    }

    [Fact]
    public void A_line_of_mostly_garbage_suggests_wrong_serial_settings()
    {
        Bus Make(int pieces)
        {
            var bus = CleanRounds(1, 1, 2);
            for (int i = 0; i < pieces; i++)
            {
                bus.At(0, [0xFF, 0x00, 0x7F]);
                bus.T += 50;
            }
            return bus;
        }
        var hint = Assert.Single(Make(12).Analyze());
        Assert.Equal("unreadable", hint.Id);
        Assert.Contains("12 pieces of bytes that are no frame, against 4 valid frames", hint.Evidence);
        Assert.Empty(Make(BusDiagnostics.MinGarbagePieces - 1).Analyze());
    }

    // ---------- timeouts and late answers ----------

    [Fact]
    public void Every_other_poll_timing_out_with_clean_answers_points_to_master_timing()
    {
        var bus = new Bus();
        for (int i = 0; i < 20; i++)
            bus.Poll(1, i % 2 == 0 ? Rsp(1) : null);
        var hint = Assert.Single(bus.Analyze());
        Assert.Equal("timeouts-1", hint.Id);
        Assert.Contains("9 of 19 requests to slave 1 got no answer; the 10 answers had good checksums (avg 20 ms)", hint.Evidence);
        Assert.Contains("§8", hint.Causes);
    }

    [Fact]
    public void A_few_timeouts_are_no_pattern()
    {
        var bus = new Bus();
        for (int i = 0; i < 20; i++)
            bus.Poll(1, i is 3 or 11 ? null : Rsp(1));
        Assert.Empty(bus.Analyze());
    }

    private static Bus LateAnswers(int events)
    {
        var bus = CleanRounds(5, 1); // usually answers in 20 ms
        for (int i = 0; i < events; i++)
        {
            // the master gives up after 300 ms and asks again; the first answer comes 5 ms after the repeat
            bus.At(0, Req(1)).At(300, Req(1)).At(305, Rsp(1));
            bus.T += 400;
        }
        return CleanTail(bus);
    }

    private static Bus CleanTail(Bus bus)
    {
        for (int i = 0; i < 5; i++)
            bus.Poll(1, Rsp(1));
        return bus;
    }

    [Fact]
    public void An_answer_soon_after_the_masters_repeat_is_a_late_answer()
    {
        var hint = Assert.Single(LateAnswers(4).Analyze());
        Assert.Equal("late-1", hint.Id);
        Assert.Contains("4 of 18 requests to slave 1 timed out and were repeated, then an answer came 5 ms after the repeat, about 305 ms after the first request", hint.Evidence);
        Assert.Contains("usually answers in 20 ms", hint.Evidence);
        Assert.Contains("timeout", hint.Causes);
    }

    [Fact]
    public void Late_answers_without_a_usual_time_and_answered_twice_still_count()
    {
        var bus = new Bus();
        for (int i = 0; i < 3; i++)
        {
            // the slave answers both requests: the first answer right after the repeat, the second at its own pace
            bus.At(0, Req(1)).At(300, Req(1)).At(305, Rsp(1)).At(360, Rsp(1));
            bus.T += 400;
        }
        var hints = bus.Analyze();
        Assert.Equal("late-1", Assert.Single(hints).Id); // not taken for a duplicate address
    }

    [Fact]
    public void Two_late_answers_are_no_pattern()
    {
        Assert.Empty(LateAnswers(BusDiagnostics.MinLateEvents - 1).Analyze());
    }

    // ---------- garbage after a request ----------

    private static Bus Echoes(int withEcho)
    {
        var bus = new Bus();
        for (int i = 0; i < 12; i++)
        {
            bus.At(0, Req(1));
            if (i < withEcho)
                bus.At(2, [0x00]);
            bus.At(15, Rsp(1));
            bus.T += 100;
        }
        return bus;
    }

    [Fact]
    public void Garbage_right_after_requests_suggests_echo_or_driver_timing()
    {
        var hint = Assert.Single(Echoes(5).Analyze());
        Assert.Equal("echo", hint.Id);
        Assert.Contains("5 of 12 requests were followed within 2 ms (median) by bytes that are no frame (5 bytes in all); 5 of them still got a clean answer", hint.Evidence);
        Assert.Contains("echo", hint.Causes);
    }

    [Fact]
    public void Garbage_after_one_or_two_requests_is_no_pattern()
    {
        Assert.Empty(Echoes(2).Analyze());
    }

    // ---------- more than one answer ----------

    private static Bus Duplicates(int twice, byte secondFrom = 1)
    {
        var bus = new Bus();
        for (int i = 0; i < 10; i++)
        {
            bus.At(0, Req(1)).At(20, Rsp(1));
            if (i < twice)
                bus.At(50, Rsp(secondFrom));
            bus.T += 100;
        }
        return bus;
    }

    [Fact]
    public void Two_answers_to_one_request_suggest_a_duplicate_address()
    {
        var hint = Assert.Single(Duplicates(3).Analyze());
        Assert.Equal("duplicate", hint.Id);
        Assert.Contains("3 request(s) to slave 1 were answered twice by address 1", hint.Evidence);
        Assert.Contains("same slave address", hint.Causes);

        var other = Assert.Single(Duplicates(2, secondFrom: 5).Analyze());
        Assert.Contains("2 request(s) to slave 1 were also answered by address 5", other.Evidence);
    }

    [Fact]
    public void One_double_answer_is_no_pattern()
    {
        Assert.Empty(Duplicates(1).Analyze());
    }

    // ---------- exceptions 02/03 ----------

    [Fact]
    public void Repeated_illegal_address_exceptions_point_to_the_register_map()
    {
        var bus = CleanRounds(3, 1);
        for (int i = 0; i < 3; i++)
            bus.Poll(4, Exc(4, 2));
        bus.Poll(4, Exc(4, 3));
        var hint = Assert.Single(bus.Analyze());
        Assert.Equal("exceptions-4", hint.Id);
        Assert.Contains("slave 4 answered 3× 02 Illegal Data Address and 1× 03 Illegal Data Value, e.g. to FC03 at 100, quantity 1", hint.Evidence);
        Assert.Contains("register map", hint.Causes);
    }

    [Fact]
    public void Two_exceptions_or_other_codes_are_no_pattern()
    {
        var bus = CleanRounds(3, 1);
        bus.Poll(4, Exc(4, 2)).Poll(4, Exc(4, 2));
        for (int i = 0; i < 5; i++)
            bus.Poll(5, Exc(5, 6)); // device busy: not a map problem
        Assert.Empty(bus.Analyze());
    }

    [Fact]
    public void Exception_codes_are_read_from_rtu_and_ascii_frames()
    {
        var rtu = new BusFrame(0, 0, Exc(4, 2), BusFrameKind.Frame, BusDirection.Response);
        Assert.Equal((byte)2, BusDiagnostics.ExceptionCode(rtu));
        var ascii = new BusFrame(0, 0, Encoding.ASCII.GetBytes(":048303F6\r\n"), BusFrameKind.Frame, BusDirection.Response);
        Assert.Equal((byte)3, BusDiagnostics.ExceptionCode(ascii));
    }

    [Fact]
    public void Only_the_recent_window_is_looked_at()
    {
        var bus = new Bus();
        for (int i = 0; i < 5; i++)
            bus.Poll(4, Exc(4, 2));
        // enough clean traffic afterwards pushes the exceptions out of the window
        for (int i = 0; i < BusDiagnostics.Window / 2; i++)
            bus.Poll(1, Rsp(1));
        Assert.Empty(bus.Analyze());
    }
}
