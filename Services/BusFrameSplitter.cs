using System;
using System.Collections.Generic;
using System.Text;
using Gekpull.Models;

namespace Gekpull.Services;

/// <summary>What a captured piece of the byte stream turned out to be.</summary>
public enum BusFrameKind
{
    /// <summary>A frame with a valid CRC/LRC.</summary>
    Frame,
    /// <summary>Looks like a frame (known function, right length, or a whole burst), but its CRC/LRC is wrong.</summary>
    BadChecksum,
    /// <summary>Bytes that are no frame: noise, a frame cut short, or a wrong baud rate.</summary>
    Garbage,
}

/// <summary>Whether a frame is a request or a response, as far as the bytes tell (spec 14 FR-4).</summary>
public enum BusDirection { Request, Response, Unknown }

/// <summary>
/// One piece of a monitored stream. Ticks are <see cref="System.Diagnostics.Stopwatch"/> timestamps of the chunks that
/// held its first and last bytes (TM-1). <see cref="ResponseMs"/> is set on a response that answers a seen request:
/// from the end of the request to the start of the response, as approximate as the OS's chunking.
/// </summary>
public sealed record BusFrame(long StartTicks, long EndTicks, byte[] Data, BusFrameKind Kind, BusDirection Direction,
    double? ResponseMs = null, ModbusRequestInfo? AnsweredRequest = null)
{
    public bool IsBroadcastRequest => Kind == BusFrameKind.Frame && Direction == BusDirection.Request && Slave == 0;

    /// <summary>The address byte (RTU) or the first hex pair (ASCII); null for garbage.</summary>
    public byte? Slave { get; init; }
    public byte? Function { get; init; }
    /// <summary>The capture port it came from: <see cref="BusPort.Bus"/> (one port, both directions), or A / B of a two-port tap.</summary>
    public BusPort Port { get; init; }
}

/// <summary>
/// Which port of a monitor session a chunk or frame came from (spec 14 MON-1): the one bus port (both directions mixed),
/// or a two-port tap's A (master → slave: requests) or B (slave → master: responses) (CAP-2).
/// </summary>
public enum BusPort { Bus = 0, A = 1, B = 2 }

/// <summary>
/// Splits a monitored RTU or ASCII byte stream into frames by content, with silence only as a hint
/// (spec 14 §2, FR-1 to FR-7). Feed it chunks as they arrive with <see cref="Add"/>, call <see cref="Idle"/> when the
/// line has been quiet, and <see cref="Flush"/> at the end. Pure: no I/O, no clock of its own.
///
/// RTU: at the head of the buffer, the function code gives the request and response lengths; a complete candidate with
/// a valid CRC is a frame. Otherwise the splitter looks further on for the next valid frame and cuts there: the bytes
/// before it are a bad-checksum frame if their length fits the function, else garbage (FR-2). Bytes it can't place
/// wait for more data, or for silence, which ends a frame of unknown length (FR-3).
/// </summary>
public sealed class BusFrameSplitter
{
    private readonly FrameProtocol _protocol;
    private readonly long _silenceTicks;
    private readonly List<byte> _buf = [];
    private readonly List<(int Offset, long Ticks)> _chunks = []; // chunk start offsets within _buf
    private long _lastTicks;
    private Pending? _pending;
    private readonly Dictionary<byte, ModbusRequestInfo?> _lastRequestInfo = [];

    /// <summary>The longest frame Modbus allows is 256 bytes (RTU) or 513 characters (ASCII); past this, stop waiting.</summary>
    private int MaxBuffered => _protocol == FrameProtocol.Ascii ? 1100 : 600;

    private sealed record Pending(byte Slave, byte Function, long EndTicks, ModbusRequestInfo? Info, byte[] Bin);

    /// <summary>How hard a split may cut what is buffered.</summary>
    private enum Force
    {
        /// <summary>Wait for more bytes for anything incomplete.</summary>
        None,
        /// <summary>The line went quiet: end frames whose length the bytes don't tell; frames of known length keep waiting.</summary>
        Silence,
        /// <summary>End everything (long silence, end of capture).</summary>
        All,
    }

    /// <summary>
    /// A frame whose length is known but whose bytes stopped coming is cut after this long: USB adapters and the OS can
    /// pause a frame for tens of milliseconds, and the ASCII serial specification allows 1 s between characters.
    /// </summary>
    private readonly long _longSilenceTicks = System.Diagnostics.Stopwatch.Frequency;

    /// <summary>An echo answer (FC05/06/08) that arrives later than this is taken for the master retrying the request.</summary>
    private readonly long _echoWindowTicks = System.Diagnostics.Stopwatch.Frequency;

    /// <summary>Set for one direction of a two-port tap: every frame has this direction, and only its lengths are tried.</summary>
    private readonly BusDirection? _fixed;
    private readonly BusPort _port;

    /// <param name="silenceTicks">A gap this long (in Stopwatch ticks) ends a frame whose length the bytes don't tell.</param>
    public BusFrameSplitter(FrameProtocol protocol, long silenceTicks) : this(protocol, silenceTicks, BusPort.Bus) { }

    /// <param name="port">
    /// <see cref="BusPort.Bus"/>: both directions mixed, direction inferred and requests paired with responses here (FR-4).
    /// <see cref="BusPort.A"/> / <see cref="BusPort.B"/>: one signal direction of a two-port tap (CAP-2): every valid frame
    /// is a request (A) or a response (B) for certain, only that direction's lengths are tried, and no pairing is done here
    /// (<see cref="BusTapMerger"/> pairs across the two ports).
    /// </param>
    public BusFrameSplitter(FrameProtocol protocol, long silenceTicks, BusPort port)
    {
        if (protocol == FrameProtocol.Tcp)
            throw new ArgumentException("The bus splitter handles serial framing (RTU or ASCII).", nameof(protocol));
        _protocol = protocol;
        _silenceTicks = silenceTicks;
        _port = port;
        _fixed = port switch { BusPort.A => BusDirection.Request, BusPort.B => BusDirection.Response, _ => null };
    }

    /// <summary>The time of the oldest byte still buffered (a frame not yet complete), or null when nothing waits.</summary>
    public long? BufferedSinceTicks => _buf.Count > 0 ? TicksAt(0) : null;

    /// <summary>Requests seen that got no response before the next request (a timeout on the bus), by slave.</summary>
    public event Action<byte>? NoResponse;

    /// <summary>Adds a chunk received at <paramref name="ticks"/> and returns the frames it completed.</summary>
    public List<BusFrame> Add(ReadOnlySpan<byte> chunk, long ticks)
    {
        var output = new List<BusFrame>();
        if (chunk.IsEmpty)
            return output;
        // a gap before this chunk ends whatever was waiting for it (FR-3)
        if (_buf.Count > 0 && ticks - _lastTicks >= _silenceTicks)
            Split(output, ticks - _lastTicks >= _longSilenceTicks ? Force.All : Force.Silence);
        _chunks.Add((_buf.Count, ticks));
        foreach (var b in chunk)
            _buf.Add(b);
        _lastTicks = ticks;
        Split(output, Force.None);
        return output;
    }

    /// <summary>Call when nothing has arrived for a while; if the line has been quiet long enough, ends what is buffered.</summary>
    public List<BusFrame> Idle(long nowTicks)
    {
        var output = new List<BusFrame>();
        if (_buf.Count > 0 && nowTicks - _lastTicks >= _silenceTicks)
            Split(output, nowTicks - _lastTicks >= _longSilenceTicks ? Force.All : Force.Silence);
        return output;
    }

    /// <summary>Ends the capture: everything left becomes frames or garbage.</summary>
    public List<BusFrame> Flush()
    {
        var output = new List<BusFrame>();
        Split(output, Force.All);
        return output;
    }

    // ---------- splitting ----------

    private void Split(List<BusFrame> output, Force force)
    {
        if (_protocol == FrameProtocol.Ascii)
            SplitAscii(output, force);
        else
            SplitRtu(output, force);
    }

    private void SplitRtu(List<BusFrame> output, Force force)
    {
        while (_buf.Count > 0)
        {
            var span = AsSpan();
            // past the longest possible frame nothing is worth waiting for, but only while it is that long:
            // once the head is cut, the frame left at the end may still be completed by the next chunk
            bool final = force == Force.All || span.Length > MaxBuffered;
            bool silence = final || force == Force.Silence;
            // 1. a valid frame at the head
            var head = Candidates(span, _fixed);
            int? valid = null;
            bool waiting = false;
            foreach (int len in head.Lengths)
            {
                if (len > span.Length)
                    waiting = true;
                else if (CrcOk(span[..len]))
                {
                    valid = len;
                    break;
                }
            }
            if (valid is { } v)
            {
                Emit(output, v, BusFrameKind.Frame);
                continue;
            }
            if (head.NeedMore && span.Length < MaxBuffered)
                waiting = true;
            if (waiting && !final)
                return;

            // 2. the next valid frame further on: cut before it
            int? next = null;
            for (int k = 1; k + 4 <= span.Length; k++)
            {
                foreach (int len in Candidates(span[k..], _fixed).Lengths)
                {
                    if (len <= span.Length - k && CrcOk(span.Slice(k, len)))
                    {
                        next = k;
                        break;
                    }
                }
                if (next is not null)
                    break;
            }
            if (next is { } cut)
            {
                Emit(output, cut, ClassifyPiece(span[..cut], head));
                continue;
            }

            // 3. nothing valid in the buffer: wait for more, or (on silence) take it all
            if (!silence)
                return;
            Emit(output, span.Length, ClassifyPiece(span, head));
        }
    }

    /// <summary>A piece with no valid frame in it: a frame of an unknown function if the CRC fits, a bad frame if its length fits, else garbage.</summary>
    private static BusFrameKind ClassifyPiece(ReadOnlySpan<byte> piece, (List<int> Lengths, bool NeedMore, bool KnownFunction) head)
    {
        if (piece.Length >= 4 && CrcOk(piece))
            return BusFrameKind.Frame; // a whole frame of a function we can't size (vendor codes)
        if (piece.Length >= 4 && (head.Lengths.Contains(piece.Length) || head.KnownFunction && piece.Length <= 256))
            return BusFrameKind.BadChecksum;
        return BusFrameKind.Garbage;
    }

    /// <summary>The lengths a frame starting here can have, as a request and as a response (FR-1), or only as <paramref name="only"/>.</summary>
    private static (List<int> Lengths, bool NeedMore, bool KnownFunction) Candidates(ReadOnlySpan<byte> s, BusDirection? only)
    {
        var lengths = new List<int>(2);
        if (s.Length < 2)
            return (lengths, true, false);
        byte fc = s[1];
        bool known = (fc & 0x80) != 0 ? KnownFunction((byte)(fc & 0x7F)) : KnownFunction(fc);
        if (!known)
            return (lengths, false, false);
        int? req = (fc & 0x80) != 0 ? null : ModbusFrameDecoder.ExpectedRequestLength(s);
        int? rsp = ModbusFrameDecoder.ExpectedResponseLength(FrameProtocol.Rtu, s);
        if (only == BusDirection.Request)
            rsp = null;
        else if (only == BusDirection.Response)
            (req, rsp) = (null, rsp ?? (fc == 8 ? req : null)); // FC08 answers echo the request's length
        if (req is { } a)
            lengths.Add(a);
        if (rsp is { } b && b != req)
            lengths.Add(b);
        // a length still unknown because the byte that tells it hasn't arrived (byte counts, FC43 objects)
        bool missing = only switch
        {
            BusDirection.Request => req is null,
            BusDirection.Response => rsp is null,
            _ => req is null || rsp is null,
        };
        bool needMore = (fc & 0x80) == 0 && missing && s.Length < 12;
        return (lengths, needMore, true);
    }

    private static bool KnownFunction(byte fc) => fc is >= 1 and <= 8 or 11 or 15 or 16 or 17 or >= 20 and <= 24 or 43;

    private static bool CrcOk(ReadOnlySpan<byte> f) =>
        f.Length >= 4 && ModbusFrameDecoder.Crc16(f[..^2]) == (ushort)(f[^2] | f[^1] << 8);

    // ---------- ASCII ----------

    private void SplitAscii(List<BusFrame> output, Force force)
    {
        while (_buf.Count > 0)
        {
            var span = AsSpan();
            bool final = force == Force.All || span.Length > MaxBuffered;
            int colon = span.IndexOf((byte)':');
            if (colon < 0)
            {
                if (!final && force != Force.Silence)
                    return;
                Emit(output, span.Length, BusFrameKind.Garbage);
                continue;
            }
            if (colon > 0)
            {
                Emit(output, colon, BusFrameKind.Garbage); // bytes outside a frame (FR-5)
                continue;
            }
            // a frame runs from ':' to CRLF; a new ':' restarts reception
            int restart = span[1..].IndexOf((byte)':');
            int lf = span.IndexOf((byte)'\n');
            if (lf >= 0 && (restart < 0 || lf < restart + 1))
            {
                int len = lf + 1;
                Emit(output, len, AsciiOk(span[..len]) ? BusFrameKind.Frame : BusFrameKind.BadChecksum);
                continue;
            }
            if (restart >= 0)
            {
                Emit(output, restart + 1, BusFrameKind.BadChecksum); // cut short by the next ':'
                continue;
            }
            if (!final)
                return; // a frame in progress: characters may pause (up to 1 s in the ASCII specification)
            Emit(output, span.Length, BusFrameKind.BadChecksum); // no CRLF before the line went quiet
        }
    }

    private static bool AsciiOk(ReadOnlySpan<byte> f) =>
        ModbusFrameDecoder.TryUnwrap(FrameProtocol.Ascii, f, out _, out _, out _, out bool problem, out _) && !problem;

    // ---------- output ----------

    private ReadOnlySpan<byte> AsSpan() => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_buf);

    /// <summary>Takes the first <paramref name="len"/> bytes off the buffer as one frame, with direction and timing.</summary>
    private void Emit(List<BusFrame> output, int len, BusFrameKind kind)
    {
        var data = _buf.GetRange(0, len).ToArray();
        long start = TicksAt(0), end = TicksAt(len - 1);
        _buf.RemoveRange(0, len);
        for (int i = _chunks.Count - 1; i >= 0; i--)
        {
            var (off, t) = _chunks[i];
            if (off < len)
            {
                // this chunk held the last byte taken: what is left of it starts the buffer
                _chunks.RemoveRange(0, i + 1);
                bool restOfItLeft = _buf.Count > 0 && (_chunks.Count == 0 || _chunks[0].Offset > 0);
                if (restOfItLeft)
                    _chunks.Insert(0, (0, t));
                break;
            }
            _chunks[i] = (off - len, t);
        }
        if (_buf.Count == 0)
            _chunks.Clear();

        if (kind != BusFrameKind.Frame)
        {
            output.Add(new BusFrame(start, end, data, kind, BusDirection.Unknown) { Slave = SlaveOf(data, kind), Function = FunctionOf(data, kind), Port = _port });
            return;
        }
        if (_fixed is { } dir)
        {
            // a two-port tap: the port tells the direction for certain; pairing happens across both ports
            output.Add(new BusFrame(start, end, data, kind, dir) { Slave = SlaveOf(data, kind), Function = FunctionOf(data, kind), Port = _port });
            return;
        }
        output.Add(Direct(data, start, end));
    }

    private long TicksAt(int index)
    {
        long t = _chunks.Count > 0 ? _chunks[0].Ticks : _lastTicks;
        foreach (var (off, ticks) in _chunks)
        {
            if (off > index)
                break;
            t = ticks;
        }
        return t;
    }

    /// <summary>Request or response (FR-4), and the response time when it answers a request that was seen.</summary>
    private BusFrame Direct(byte[] data, long start, long end)
    {
        // the binary form: address, PDU (for ASCII, the hex pairs decoded, LRC dropped)
        byte[] bin;
        if (_protocol == FrameProtocol.Ascii)
        {
            ModbusFrameDecoder.TryUnwrap(FrameProtocol.Ascii, data, out byte s, out byte[] pdu, out _, out _, out _);
            bin = [s, .. pdu];
        }
        else
        {
            bin = data[..^2];
        }
        byte slave = bin[0];
        byte fc = bin.Length > 1 ? bin[1] : (byte)0;
        // RTU-sized copy (2 placeholder CRC bytes) to ask the length rules which reading fits
        byte[] rtu = [.. bin, 0, 0];
        bool fitsRequest = (fc & 0x80) == 0 && ModbusFrameDecoder.ExpectedRequestLength(rtu) == rtu.Length;
        int? rspLen = ModbusFrameDecoder.ExpectedResponseLength(FrameProtocol.Rtu, rtu);
        bool fitsResponse = rspLen == rtu.Length || rspLen is null && fc is 8;
        bool answersPending = _pending is { } p && p.Slave == slave && slave != 0 && (fc == p.Function || fc == (p.Function | 0x80));
        if (answersPending && fc is >= 1 and <= 4 && _pending!.Info is { } asked && rtu.Length > 3)
        {
            // FR-4: a read response's byte count must match the quantity asked for
            int expected = fc <= 2 ? (asked.Quantity + 7) / 8 : 2 * asked.Quantity;
            answersPending = rtu[2] == expected;
        }
        if (answersPending && fc is 5 or 6 or 8 && bin.AsSpan().SequenceEqual(_pending!.Bin) && start - _pending.EndTicks >= _echoWindowTicks)
            answersPending = false; // the same bytes again much later: the master retrying, not the device's echo
        var frame = new BusFrame(start, end, data, BusFrameKind.Frame, BusDirection.Unknown) { Slave = slave, Function = fc };
        if (answersPending && (fitsResponse || (fc & 0x80) != 0 || !fitsRequest))
        {
            var req = _pending!;
            _pending = null;
            double ms = (start - req.EndTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            return frame with { Direction = BusDirection.Response, ResponseMs = Math.Max(0, ms), AnsweredRequest = req.Info };
        }
        if (fitsRequest)
        {
            if (_pending is { } unanswered)
                NoResponse?.Invoke(unanswered.Slave);
            var info = ModbusFrameDecoder.Decode(FrameProtocol.Rtu, [.. bin, .. Crc(bin)], isRequest: true).Request;
            _pending = slave == 0 ? null : new Pending(slave, fc, end, info, bin); // broadcasts get no answer (FR-6)
            return frame with { Direction = BusDirection.Request };
        }
        return fitsResponse || (fc & 0x80) != 0 ? frame with { Direction = BusDirection.Response } : frame;
    }

    private static byte[] Crc(byte[] bin)
    {
        ushort c = ModbusFrameDecoder.Crc16(bin);
        return [(byte)c, (byte)(c >> 8)];
    }

    private byte? SlaveOf(byte[] data, BusFrameKind kind)
    {
        if (kind == BusFrameKind.Garbage || data.Length < 1)
            return null;
        if (_protocol == FrameProtocol.Rtu)
            return data[0];
        return data.Length >= 3 && byte.TryParse(Encoding.ASCII.GetString(data, 1, 2), System.Globalization.NumberStyles.HexNumber, null, out var s) ? s : null;
    }

    private byte? FunctionOf(byte[] data, BusFrameKind kind)
    {
        if (kind == BusFrameKind.Garbage)
            return null;
        if (_protocol == FrameProtocol.Rtu)
            return data.Length >= 2 ? data[1] : null;
        return data.Length >= 5 && byte.TryParse(Encoding.ASCII.GetString(data, 3, 2), System.Globalization.NumberStyles.HexNumber, null, out var f) ? f : null;
    }

    /// <summary>The silence that ends a frame of unknown length: 3.5 characters (1.75 ms above 19200 baud), at least <paramref name="minMs"/>.</summary>
    public static double SilenceMs(int baud, double bitsPerChar, double minMs) =>
        Math.Max(minMs, baud > 19200 ? 1.75 : 3.5 * bitsPerChar * 1000.0 / Math.Max(baud, 1));
}
