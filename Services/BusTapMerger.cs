using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Gekpull.Models;

namespace Gekpull.Services;

/// <summary>
/// The two-port tap (spec 14 CAP-2): port A hears only the master's line (requests), port B only the slaves' line
/// (responses). Each port has its own <see cref="BusFrameSplitter"/> with its direction fixed, and this class merges the
/// two frame streams in timestamp order and pairs each response with the open request, for response times and
/// "no response" (FR-4, with the direction known instead of inferred). Pure: no I/O, no clock of its own; feed it chunks
/// with timestamps from <b>one</b> Stopwatch, in the order they were received.
///
/// A frame is released only once neither port can still produce a frame that starts earlier: the horizon is the oldest
/// byte either splitter still holds (or the time of the call, for a port with nothing buffered). So a request whose end
/// is only known at silence still comes out before the response that followed it on the other port.
///
/// The two ports are two USB adapters, each with its own latency timer, so a request's bytes can reach the computer
/// <i>after</i> its response's (adapter skew). Frames are therefore held <see cref="SkewMs"/> past the horizon, and a
/// response pairs with a matching request that starts within that skew after it when no open request matches, or when
/// that request starts before the response has ended (on a half-duplex bus a master never sends while a slave answers).
/// </summary>
public sealed class BusTapMerger
{
    private readonly FrameProtocol _protocol;
    private readonly BusFrameSplitter _a, _b;
    private readonly List<BusFrame> _held = [];
    private Pending? _pending;
    private long _lastTicks;

    private sealed record Pending(byte Slave, byte Function, long EndTicks, ModbusRequestInfo? Info);

    /// <summary>How far the two adapters' deliveries may be apart (ms): two 16 ms FTDI latency timers, with margin.</summary>
    public const double SkewMs = 40;
    private readonly long _skewTicks = (long)(SkewMs * Stopwatch.Frequency / 1000);

    public BusTapMerger(FrameProtocol protocol, long silenceTicks)
    {
        _protocol = protocol;
        _a = new BusFrameSplitter(protocol, silenceTicks, BusPort.A);
        _b = new BusFrameSplitter(protocol, silenceTicks, BusPort.B);
    }

    /// <summary>Requests that got no response before the next request (a timeout on the bus), by slave.</summary>
    public event Action<byte>? NoResponse;

    /// <summary>Adds a chunk heard on <paramref name="port"/> (A or B) at <paramref name="ticks"/>; returns the frames now certain to be in order.</summary>
    public List<BusFrame> Add(BusPort port, ReadOnlySpan<byte> chunk, long ticks)
    {
        _lastTicks = Math.Max(_lastTicks, ticks);
        _held.AddRange(Splitter(port).Add(chunk, ticks));
        return Release(_lastTicks, false);
    }

    /// <summary>Call when nothing arrived on <paramref name="port"/> for a while (ends what silence ends there).</summary>
    public List<BusFrame> Idle(BusPort port, long nowTicks)
    {
        _lastTicks = Math.Max(_lastTicks, nowTicks);
        _held.AddRange(Splitter(port).Idle(nowTicks));
        return Release(_lastTicks, false);
    }

    /// <summary>Idle on both ports (replaying a capture has no quiet port of its own to notice).</summary>
    public List<BusFrame> Idle(long nowTicks)
    {
        _lastTicks = Math.Max(_lastTicks, nowTicks);
        _held.AddRange(_a.Idle(nowTicks));
        _held.AddRange(_b.Idle(nowTicks));
        return Release(_lastTicks, false);
    }

    /// <summary>Ends the capture: everything both splitters hold becomes frames, in order.</summary>
    public List<BusFrame> Flush()
    {
        _held.AddRange(_a.Flush());
        _held.AddRange(_b.Flush());
        return Release(long.MaxValue, true);
    }

    private BusFrameSplitter Splitter(BusPort port) => port switch
    {
        BusPort.A => _a,
        BusPort.B => _b,
        _ => throw new ArgumentException("A two-port tap has ports A and B.", nameof(port)),
    };

    private List<BusFrame> Release(long now, bool all)
    {
        var output = new List<BusFrame>();
        if (_held.Count == 0)
            return output;
        long horizon = all ? long.MaxValue : Math.Min(_a.BufferedSinceTicks ?? now, _b.BufferedSinceTicks ?? now) - _skewTicks;
        // stable: equal times keep A (the request) before B
        var ready = _held.Where(f => f.StartTicks <= horizon).OrderBy(f => f.StartTicks).ThenBy(f => f.Port).ToList();
        if (ready.Count == 0)
            return output;
        var set = ready.ToHashSet(ReferenceEqualityComparer.Instance);
        _held.RemoveAll(set.Contains);
        // a late-delivered request still held (it starts within the skew after the last ready response) may claim it
        var later = _held.Where(f => f.Port == BusPort.A).OrderBy(f => f.StartTicks).ToList();
        for (int i = 0; i < ready.Count; i++)
        {
            var f = ready[i];
            if (f.Direction == BusDirection.Response && f.Kind == BusFrameKind.Frame && LateRequest(f, ready, i + 1, later) is { } req)
            {
                if (!ready.Remove(req))
                {
                    later.Remove(req);
                    _held.Remove(req);
                }
                output.Add(Pair(req));
            }
            output.Add(Pair(f));
        }
        return output;
    }

    /// <summary>The request delivered after <paramref name="rsp"/> that it answers (adapter skew), or null.</summary>
    private BusFrame? LateRequest(BusFrame rsp, List<BusFrame> ready, int from, List<BusFrame> later)
    {
        if (rsp.Slave is not { } slave || rsp.Function is not { } fc)
            return null;
        foreach (var r in ready.Skip(from).Concat(later))
        {
            if (r.StartTicks - rsp.StartTicks > _skewTicks)
                break;
            if (r.Port != BusPort.A || r.Kind != BusFrameKind.Frame || r.Direction != BusDirection.Request)
                continue;
            if (r.Slave != slave || (r.Function is not { } rf) || fc != rf && fc != (rf | 0x80))
                return null; // the next request is another exchange: this response isn't its answer
            bool overlaps = r.StartTicks < rsp.EndTicks; // impossible on the wire, so it was delivered late
            return overlaps || !Answers(rsp) ? r : null;
        }
        return null;
    }

    /// <summary>Whether the open request is the one <paramref name="rsp"/> answers.</summary>
    private bool Answers(BusFrame rsp)
    {
        if (_pending is not { } p || rsp.Slave != p.Slave || rsp.Function is not { } fc || fc != p.Function && fc != (p.Function | 0x80))
            return false;
        var bin = Binary(rsp.Data);
        return fc is not (>= 1 and <= 4) || p.Info is not { } asked || bin.Length <= 2
            || bin[2] == (fc <= 2 ? (asked.Quantity + 7) / 8 : 2 * asked.Quantity);
    }

    /// <summary>Requests open an exchange; a response from the same slave with the same function (or its exception) closes it.</summary>
    private BusFrame Pair(BusFrame f)
    {
        if (f.Kind != BusFrameKind.Frame || f.Slave is not { } slave || f.Function is not { } fc)
            return f;
        var bin = Binary(f.Data);
        if (f.Direction == BusDirection.Request)
        {
            if (_pending is { } unanswered)
                NoResponse?.Invoke(unanswered.Slave);
            ModbusRequestInfo? info = null;
            if ((fc & 0x80) == 0)
            {
                ushort c = ModbusFrameDecoder.Crc16(bin);
                info = ModbusFrameDecoder.Decode(FrameProtocol.Rtu, [.. bin, (byte)c, (byte)(c >> 8)], isRequest: true).Request;
            }
            _pending = slave == 0 ? null : new Pending(slave, fc, f.EndTicks, info); // broadcasts get no answer (FR-6)
            return f;
        }
        if (_pending is not { } p || p.Slave != slave || fc != p.Function && fc != (p.Function | 0x80))
            return f;
        if (fc is >= 1 and <= 4 && p.Info is { } asked && bin.Length > 2)
        {
            // a read response's byte count must match the quantity asked for
            int expected = fc <= 2 ? (asked.Quantity + 7) / 8 : 2 * asked.Quantity;
            if (bin[2] != expected)
                return f;
        }
        _pending = null;
        double ms = (f.StartTicks - p.EndTicks) * 1000.0 / Stopwatch.Frequency;
        return f with { ResponseMs = Math.Max(0, ms), AnsweredRequest = p.Info };
    }

    /// <summary>Address and PDU: the RTU frame without its CRC, or the ASCII frame's hex pairs decoded (LRC dropped).</summary>
    private byte[] Binary(byte[] data)
    {
        if (_protocol != FrameProtocol.Ascii)
            return data[..^2];
        ModbusFrameDecoder.TryUnwrap(FrameProtocol.Ascii, data, out byte s, out byte[] pdu, out _, out _, out _);
        return [s, .. pdu];
    }
}
