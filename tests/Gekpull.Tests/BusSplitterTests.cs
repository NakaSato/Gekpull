using System.Diagnostics;
using System.Text;
using Gekpull.Models;
using Gekpull.Services;

namespace Gekpull.Tests;

/// <summary>The bus monitor's content-based framing (spec 14 §2), fed byte streams the way a serial port delivers them.</summary>
public class BusSplitterTests
{
    private static readonly long Ms = Stopwatch.Frequency / 1000;
    private static readonly long Silence = 20 * Ms;

    private static byte[] Rtu(params byte[] body)
    {
        ushort c = ModbusFrameDecoder.Crc16(body);
        return [.. body, (byte)c, (byte)(c >> 8)];
    }

    private static readonly byte[] ReadReq = Rtu(0x01, 0x03, 0x00, 0x00, 0x00, 0x02);           // slave 1, FC03, 2 registers
    private static readonly byte[] ReadRsp = Rtu(0x01, 0x03, 0x04, 0x00, 0x0A, 0x00, 0x0B);     // 10, 11
    private static readonly byte[] WriteReq = Rtu(0x02, 0x06, 0x00, 0x05, 0x12, 0x34);          // slave 2, FC06
    private static readonly byte[] ExceptionRsp = Rtu(0x02, 0x86, 0x02);                         // illegal address

    private static List<BusFrame> Feed(BusFrameSplitter s, IEnumerable<(byte[] Bytes, long AtMs)> chunks)
    {
        var all = new List<BusFrame>();
        foreach (var (bytes, at) in chunks)
            all.AddRange(s.Add(bytes, at * Ms));
        all.AddRange(s.Flush());
        return all;
    }

    [Fact]
    public void Back_to_back_request_and_response_in_one_chunk_are_split_by_length()
    {
        var s = new BusFrameSplitter(FrameProtocol.Rtu, Silence);
        var frames = Feed(s, [([.. ReadReq, .. ReadRsp], 0)]);
        Assert.Equal(2, frames.Count);
        Assert.Equal((BusFrameKind.Frame, BusDirection.Request), (frames[0].Kind, frames[0].Direction));
        Assert.Equal((BusFrameKind.Frame, BusDirection.Response), (frames[1].Kind, frames[1].Direction));
        Assert.Equal(ReadRsp, frames[1].Data);
        Assert.Equal(new ModbusRequestInfo(1, 3, 0, 2), frames[1].AnsweredRequest);
    }

    [Fact]
    public void Frames_arriving_in_pieces_wait_for_the_rest()
    {
        var s = new BusFrameSplitter(FrameProtocol.Rtu, Silence);
        Assert.Empty(s.Add(ReadReq.AsSpan(0, 3), 0));
        var done = s.Add(ReadReq.AsSpan(3), 1 * Ms);
        Assert.Single(done);
        Assert.Equal(ReadReq, done[0].Data);
        Assert.Empty(s.Add(ReadRsp.AsSpan(0, 2), 10 * Ms)); // byte count not here yet
        Assert.Empty(s.Add(ReadRsp.AsSpan(2, 4), 11 * Ms));
        var rsp = s.Add(ReadRsp.AsSpan(6), 12 * Ms);
        Assert.Equal(BusDirection.Response, Assert.Single(rsp).Direction);
        // response time: from the request's last chunk (1 ms) to the response's first (10 ms)
        Assert.Equal(9, rsp[0].ResponseMs!.Value, 3);
        Assert.Equal(10 * Ms, rsp[0].StartTicks);
        Assert.Equal(12 * Ms, rsp[0].EndTicks);
    }

    [Fact]
    public void Noise_before_a_frame_becomes_one_garbage_entry_and_the_frame_is_found()
    {
        var s = new BusFrameSplitter(FrameProtocol.Rtu, Silence);
        var frames = Feed(s, [([0xFF, 0x00, 0x7E, .. WriteReq, .. ExceptionRsp], 0)]);
        Assert.Equal([BusFrameKind.Garbage, BusFrameKind.Frame, BusFrameKind.Frame], frames.Select(f => f.Kind));
        Assert.Equal([0xFF, 0x00, 0x7E], frames[0].Data);
        Assert.Equal(BusDirection.Request, frames[1].Direction);
        Assert.Equal(BusDirection.Response, frames[2].Direction); // exception to slave 2's FC06
        Assert.Equal((byte)0x86, frames[2].Function);
    }

    [Fact]
    public void A_frame_with_a_bad_crc_is_kept_and_the_next_one_still_decodes()
    {
        var bad = ReadReq.ToArray();
        bad[^1] ^= 0x55;
        var s = new BusFrameSplitter(FrameProtocol.Rtu, Silence);
        var frames = Feed(s, [([.. bad, .. WriteReq], 0)]);
        Assert.Equal([BusFrameKind.BadChecksum, BusFrameKind.Frame], frames.Select(f => f.Kind));
        Assert.Equal(bad, frames[0].Data);
        Assert.Equal((byte)1, frames[0].Slave);
        Assert.Equal(WriteReq, frames[1].Data);
    }

    [Fact]
    public void A_bad_frame_alone_waits_for_silence_then_is_reported()
    {
        var bad = ReadRsp.ToArray();
        bad[4] ^= 0x01;
        var s = new BusFrameSplitter(FrameProtocol.Rtu, Silence);
        Assert.Empty(s.Add(bad, 0));
        Assert.Empty(s.Idle(5 * Ms)); // not quiet long enough yet
        var f = Assert.Single(s.Idle(25 * Ms));
        Assert.Equal(BusFrameKind.BadChecksum, f.Kind);
    }

    [Fact]
    public void Silence_ends_a_frame_of_an_unknown_function()
    {
        var vendor = Rtu(0x05, 0x41, 0x01, 0x02, 0x03); // FC65, user-defined
        var s = new BusFrameSplitter(FrameProtocol.Rtu, Silence);
        var frames = Feed(s, [(vendor, 0), (ReadReq, 30)]);
        Assert.Equal(2, frames.Count);
        Assert.Equal(BusFrameKind.Frame, frames[0].Kind);
        Assert.Equal(vendor, frames[0].Data);
        Assert.Equal(BusDirection.Unknown, frames[0].Direction);
        Assert.Equal(ReadReq, frames[1].Data);
    }

    [Fact]
    public void A_request_without_an_answer_counts_as_no_response()
    {
        var s = new BusFrameSplitter(FrameProtocol.Rtu, Silence);
        var missed = new List<byte>();
        s.NoResponse += missed.Add;
        var frames = Feed(s, [(ReadReq, 0), (WriteReq, 500), (WriteReq, 520)]);
        Assert.Equal([(byte)1], missed);
        // an FC06 answer is an echo of the request: the second copy is the response
        Assert.Equal([BusDirection.Request, BusDirection.Request, BusDirection.Response], frames.Select(f => f.Direction));
    }

    [Fact]
    public void Broadcasts_expect_no_answer()
    {
        var broadcast = Rtu(0x00, 0x06, 0x00, 0x01, 0x00, 0x01);
        var s = new BusFrameSplitter(FrameProtocol.Rtu, Silence);
        var missed = new List<byte>();
        s.NoResponse += missed.Add;
        var frames = Feed(s, [(broadcast, 0), (ReadReq, 200), (ReadRsp, 210)]);
        Assert.True(frames[0].IsBroadcastRequest);
        Assert.Empty(missed);
        Assert.Equal(BusDirection.Response, frames[2].Direction);
    }

    [Fact]
    public void A_long_capture_cut_at_random_points_decodes_every_frame()
    {
        // 200 transactions, chunked the way a USB adapter might deliver them
        var stream = new List<byte>();
        for (int i = 0; i < 100; i++)
            stream.AddRange([.. ReadReq, .. ReadRsp, .. WriteReq, .. WriteReq]);
        var rnd = new Random(7);
        var s = new BusFrameSplitter(FrameProtocol.Rtu, Silence);
        var frames = new List<BusFrame>();
        int pos = 0, t = 0;
        while (pos < stream.Count)
        {
            int n = Math.Min(rnd.Next(1, 30), stream.Count - pos);
            frames.AddRange(s.Add(stream.GetRange(pos, n).ToArray(), t++ * Ms));
            pos += n;
        }
        frames.AddRange(s.Flush());
        Assert.Equal(400, frames.Count);
        Assert.All(frames, f => Assert.Equal(BusFrameKind.Frame, f.Kind));
        Assert.Equal(200, frames.Count(f => f.Direction == BusDirection.Response));
    }

    [Fact]
    public void Ascii_frames_run_from_colon_to_crlf_and_restart_at_a_new_colon()
    {
        static byte[] Ascii(params byte[] bin)
        {
            byte lrc = ModbusFrameDecoder.Lrc(bin);
            return Encoding.ASCII.GetBytes(":" + Convert.ToHexString([.. bin, lrc]) + "\r\n");
        }
        var req = Ascii(0x01, 0x03, 0x00, 0x00, 0x00, 0x01);
        var rsp = Ascii(0x01, 0x03, 0x02, 0x00, 0x2A);
        var cut = Encoding.ASCII.GetBytes(":0103");
        var s = new BusFrameSplitter(FrameProtocol.Ascii, Silence);
        var frames = Feed(s, [([(byte)'x', .. req], 0), ([.. cut, .. rsp], 5)]);
        Assert.Equal([BusFrameKind.Garbage, BusFrameKind.Frame, BusFrameKind.BadChecksum, BusFrameKind.Frame], frames.Select(f => f.Kind));
        Assert.Equal(BusDirection.Request, frames[1].Direction);
        Assert.Equal(BusDirection.Response, frames[3].Direction);
        Assert.Equal((byte)1, frames[3].Slave);
    }

    [Fact]
    public void A_chunk_over_the_buffer_limit_keeps_the_frame_cut_at_its_end()
    {
        // review finding: 620 bytes of whole frames, then half a request completed by the next chunk
        var big = new List<byte>();
        while (big.Count < 620)
            big.AddRange([.. ReadReq, .. ReadRsp]);
        var s = new BusFrameSplitter(FrameProtocol.Rtu, Silence);
        var frames = s.Add([.. big, .. ReadReq[..4]], 0);
        frames.AddRange(s.Add(ReadReq[4..], 1 * Ms));
        frames.AddRange(s.Flush());
        Assert.All(frames, f => Assert.Equal(BusFrameKind.Frame, f.Kind));
        Assert.Equal(ReadReq, frames[^1].Data);
    }

    [Fact]
    public void A_pause_inside_a_frame_of_known_length_does_not_cut_it()
    {
        // a 21-byte response paused 25 ms by the adapter (longer than the 20 ms silence)
        var rsp = Rtu(0x01, 0x03, 0x10, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16);
        var s = new BusFrameSplitter(FrameProtocol.Rtu, Silence);
        var frames = s.Add(rsp[..10], 0);
        frames.AddRange(s.Idle(25 * Ms));
        Assert.Empty(frames);
        frames.AddRange(s.Add(rsp[10..], 26 * Ms));
        Assert.Equal(rsp, Assert.Single(frames).Data);
        // a frame that really stopped is given up after a long silence
        Assert.Empty(s.Add(ReadReq[..5], 100 * Ms));
        Assert.Empty(s.Idle(300 * Ms));
        Assert.Equal(BusFrameKind.BadChecksum, Assert.Single(s.Idle(1200 * Ms)).Kind);
    }

    [Fact]
    public void A_read_response_must_have_the_byte_count_asked_for()
    {
        // review finding: an unanswered request, then a request at 0x0300 whose length looks like a response
        var first = Rtu(0x01, 0x03, 0x00, 0x10, 0x00, 0x02);
        var second = Rtu(0x01, 0x03, 0x03, 0x00, 0x00, 0x01);
        var s = new BusFrameSplitter(FrameProtocol.Rtu, Silence);
        var missed = new List<byte>();
        s.NoResponse += missed.Add;
        var frames = Feed(s, [(first, 0), (second, 1000)]);
        Assert.Equal([BusDirection.Request, BusDirection.Request], frames.Select(f => f.Direction));
        Assert.Equal([(byte)1], missed);
    }

    [Fact]
    public void A_write_retried_after_a_timeout_is_a_request_and_its_echo_the_response()
    {
        var s = new BusFrameSplitter(FrameProtocol.Rtu, Silence);
        var missed = new List<byte>();
        s.NoResponse += missed.Add;
        var frames = Feed(s, [(WriteReq, 0), (WriteReq, 1000), (WriteReq, 1015), (ReadReq, 1100), (ReadRsp, 1110)]);
        Assert.Equal([BusDirection.Request, BusDirection.Request, BusDirection.Response, BusDirection.Request, BusDirection.Response],
            frames.Select(f => f.Direction));
        Assert.Equal([(byte)2], missed); // only the first try went unanswered
    }

    [Fact]
    public void Capture_times_survive_long_sessions()
    {
        long threeHours = 3L * 3600 * 1_000_000;
        Assert.Equal(threeHours, BusCapture.Microseconds(BusCapture.Ticks(threeHours)));
        long days = 30L * 24 * 3600 * 1_000_000;
        Assert.Equal(days, BusCapture.Microseconds(BusCapture.Ticks(days)));
    }

    [Fact]
    public void Silence_threshold_follows_the_baud_rate_with_a_floor()
    {
        Assert.Equal(4.01, BusFrameSplitter.SilenceMs(9600, 11, 0), 2);   // 3.5 characters of 11 bits
        Assert.Equal(1.75, BusFrameSplitter.SilenceMs(115200, 10, 0));    // fixed above 19200
        Assert.Equal(20, BusFrameSplitter.SilenceMs(9600, 10, 20));       // the OS floor
    }

    // ---------- two-port tap (spec 14 CAP-2) ----------

    [Fact]
    public void Two_port_tap_gives_directions_by_port_and_pairs_across_ports()
    {
        var m = new BusTapMerger(FrameProtocol.Rtu, Silence);
        var noResponse = new List<byte>();
        m.NoResponse += noResponse.Add;
        var frames = new List<BusFrame>();
        frames.AddRange(m.Add(BusPort.A, ReadReq, 0));
        frames.AddRange(m.Add(BusPort.B, ReadRsp, 7 * Ms));
        frames.AddRange(m.Add(BusPort.A, WriteReq, 50 * Ms));          // slave 2 never answers
        frames.AddRange(m.Add(BusPort.A, ReadReq, 100 * Ms));
        frames.AddRange(m.Add(BusPort.B, ReadRsp.AsSpan(0, 4), 104 * Ms));
        frames.AddRange(m.Add(BusPort.B, ReadRsp.AsSpan(4), 106 * Ms));
        // an echo arriving much later: a bus tap would take it for the master retrying, the port says it is an answer
        frames.AddRange(m.Add(BusPort.A, WriteReq, 200 * Ms));
        frames.AddRange(m.Add(BusPort.B, WriteReq, 1500 * Ms));
        frames.AddRange(m.Flush());

        Assert.Equal([BusDirection.Request, BusDirection.Response, BusDirection.Request, BusDirection.Request,
            BusDirection.Response, BusDirection.Request, BusDirection.Response], frames.Select(f => f.Direction));
        Assert.Equal([BusPort.A, BusPort.B, BusPort.A, BusPort.A, BusPort.B, BusPort.A, BusPort.B], frames.Select(f => f.Port));
        Assert.Equal(7, frames[1].ResponseMs!.Value, 3);
        Assert.Equal(new ModbusRequestInfo(1, 3, 0, 2), frames[1].AnsweredRequest);
        Assert.Equal(4, frames[4].ResponseMs!.Value, 3);
        Assert.Equal(1300, frames[6].ResponseMs!.Value, 3);
        Assert.Equal([(byte)2], noResponse);
    }

    [Fact]
    public void Two_port_tap_keeps_time_order_when_a_request_ends_only_at_silence()
    {
        // a vendor function: its length is unknown, so port A's frame ends at silence, after port B's answer is complete
        var vendorReq = Rtu(0x05, 0x41, 0x01, 0x02, 0x03);
        var vendorRsp = Rtu(0x05, 0x41, 0x09);
        var m = new BusTapMerger(FrameProtocol.Rtu, Silence);
        var frames = new List<BusFrame>();
        frames.AddRange(m.Add(BusPort.A, vendorReq, 0));
        frames.AddRange(m.Add(BusPort.B, vendorRsp, 5 * Ms));
        Assert.Empty(frames); // the response waits: port A may still end a frame that started earlier
        frames.AddRange(m.Idle(BusPort.A, 30 * Ms));
        frames.AddRange(m.Flush());
        Assert.Equal([vendorReq, vendorRsp], frames.Select(f => f.Data));
        Assert.Equal([BusDirection.Request, BusDirection.Response], frames.Select(f => f.Direction));
        Assert.Equal(5, frames[1].ResponseMs!.Value, 3);
    }

    [Fact]
    public void Two_port_tap_splits_back_to_back_frames_by_their_own_direction()
    {
        // port B only: two read responses in one chunk, then an FC08 echo
        var diag = Rtu(0x01, 0x08, 0x00, 0x01, 0x00, 0x00);
        var s = new BusFrameSplitter(FrameProtocol.Rtu, Silence, BusPort.B);
        var frames = Feed(s, [([.. ReadRsp, .. ExceptionRsp, .. diag], 0)]);
        Assert.Equal([ReadRsp, ExceptionRsp, diag], frames.Select(f => f.Data));
        Assert.All(frames, f => Assert.Equal((BusFrameKind.Frame, BusDirection.Response, BusPort.B), (f.Kind, f.Direction, f.Port)));
        Assert.All(frames, f => Assert.Null(f.ResponseMs)); // pairing is the merger's job
    }
}
