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
/// </summary>
public sealed class BusTapMerger
{
    private readonly FrameProtocol _protocol;
    private readonly BusFrameSplitter _a, _b;
    private readonly List<BusFrame> _held = [];
    private Pending? _pending;
    private long _lastTicks;

    private sealed record Pending(byte Slave, byte Function, long EndTicks, ModbusRequestInfo? Info);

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
        long horizon = all ? long.MaxValue : Math.Min(_a.BufferedSinceTicks ?? now, _b.BufferedSinceTicks ?? now);
        // stable: equal times keep A (the request) before B
        var ready = _held.Where(f => f.StartTicks <= horizon).OrderBy(f => f.StartTicks).ThenBy(f => f.Port).ToList();
        if (ready.Count == 0)
            return output;
        var set = ready.ToHashSet(ReferenceEqualityComparer.Instance);
        _held.RemoveAll(set.Contains);
        foreach (var f in ready)
            output.Add(Pair(f));
        return output;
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
