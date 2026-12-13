using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;

namespace Gekpull.Services;

/// <summary>
/// One suggestion of the troubleshooting assistant (spec 14 §7): a hint with the evidence that raised it, never a verdict.
/// </summary>
/// <param name="Id">Stable key of the pattern (for tests and for keeping the list steady), e.g. "crc-bus".</param>
/// <param name="Title">What was seen, in a few words.</param>
/// <param name="Causes">What it often means, to check first.</param>
/// <param name="Evidence">The numbers behind it.</param>
public sealed record BusHint(string Id, string Title, string Causes, string Evidence)
{
    /// <summary>What a screen reader says for the hint.</summary>
    public override string ToString() => $"{Title}. {Evidence}. Possible causes: {Causes}";
}

/// <summary>
/// The Bus Monitor's troubleshooting assistant (spec 14 §7). Pure: looks at the recent frames in bus order and returns
/// hints for the patterns it recognises. Every hint needs a minimum amount of evidence, so a single glitch raises nothing.
///
/// Requests are paired with what follows them on the bus until the next request: a matched response, extra responses,
/// a frame with a bad checksum (a damaged answer), garbage right after the request, or nothing (a timeout).
/// </summary>
public static class BusDiagnostics
{
    /// <summary>Only the last this many frames are looked at, so a problem that was fixed fades out.</summary>
    public const int Window = 2000;

    // ---- thresholds (spec 14 §7) ----
    /// <summary>Frames (valid and bad) needed before checksum errors mean anything.</summary>
    public const int MinFramesForCrc = 20;
    /// <summary>Bus-wide checksum errors: at least this many, and at least <see cref="CrcBusRate"/> of the frames.</summary>
    public const int MinBadFrames = 5;
    public const double CrcBusRate = 0.03;
    /// <summary>One slave: at least this many bad frames, at least <see cref="CrcSlaveRate"/> of its frames, out of
    /// <see cref="MinSlaveFrames"/> or more; the other slaves together at least <see cref="MinSlaveFrames"/> frames with at
    /// most <see cref="CleanRate"/> bad.</summary>
    public const int MinSlaveBadFrames = 3;
    public const double CrcSlaveRate = 0.05;
    public const int MinSlaveFrames = 10;
    public const double CleanRate = 0.01;
    /// <summary>Unreadable line: at least this many pieces of garbage, and more of them than valid frames.</summary>
    public const int MinGarbagePieces = 10;
    /// <summary>Intermittent timeouts: requests to one slave, timeouts among them, and the share of timeouts allowed.</summary>
    public const int MinRequestsForTimeouts = 10;
    public const int MinTimeouts = 3;
    public const double MinTimeoutShare = 0.25, MaxTimeoutShare = 0.75;
    /// <summary>Late responses: events per slave.</summary>
    public const int MinLateEvents = 3;
    /// <summary>Garbage after a request: within this many ms of the request's end, at least <see cref="MinEchoEvents"/>
    /// times and in at least <see cref="EchoShare"/> of <see cref="MinRequestsForEcho"/> or more requests.</summary>
    public const double EchoWindowMs = 10;
    public const int MinEchoEvents = 3;
    public const double EchoShare = 0.10;
    public const int MinRequestsForEcho = 10;
    /// <summary>Requests answered more than once.</summary>
    public const int MinDuplicateEvents = 2;
    /// <summary>Exception 02/03 from one slave.</summary>
    public const int MinAddressExceptions = 3;

    /// <summary>A request and what followed it on the bus until the next request.</summary>
    private sealed class Exchange(BusFrame request)
    {
        public BusFrame Request { get; } = request;
        public byte Slave => Request.Slave ?? 0;
        public bool IsBroadcast => Slave == 0;
        public BusFrame? Response;
        public int ExtraSameSlave;
        public List<byte> OtherSlaves { get; } = [];
        public bool BadAnswer;
        public BusFrame? GarbageAfter;
        /// <summary>The last frame before this request (for the gap the master left).</summary>
        public BusFrame? Before;
        public bool TimedOut => Response is null && !BadAnswer && !IsBroadcast;
    }

    /// <summary>The hints for these frames (in bus order); only the last <see cref="Window"/> are used.</summary>
    // ---------- latency timer (spec 14 TM-3) ----------

    /// <summary>Gaps between received chunks that the latency check looks at (ms): shorter ones are one burst, longer ones idle time.</summary>
    public const double MinChunkGapMs = 2, MaxChunkGapMs = 250;
    public const int MinChunkGaps = 30;
    /// <summary>Share of gaps that must sit on one grid, and how close (ms) a gap must be to a multiple of it.</summary>
    public const double LatencyShare = 0.8, LatencyToleranceMs = 1.0;
    /// <summary>Latency timers looked for (ms): FTDI's default is 16, other adapters use 8-32.</summary>
    public const double MinLatencyMs = 8, MaxLatencyMs = 32;

    /// <summary>
    /// TM-3: a USB adapter holding received bytes until its latency timer fires delivers them on a fixed grid, so the gaps
    /// between chunks are whole multiples of the timer. Needs several different multiples, so a master and a device that
    /// both keep a steady rhythm (e.g. 20 and 80 ms, always) don't look like a grid. Null when there's no such pattern.
    /// </summary>
    /// <param name="chunkUs">Arrival times of the received chunks of one port, in microseconds, oldest first.</param>
    public static BusHint? LatencyHint(IReadOnlyList<long> chunkUs)
    {
        var gaps = new List<double>();
        for (int i = Math.Max(1, chunkUs.Count - Window); i < chunkUs.Count; i++)
        {
            double g = (chunkUs[i] - chunkUs[i - 1]) / 1000.0;
            if (g is >= MinChunkGapMs and <= MaxChunkGapMs)
                gaps.Add(g);
        }
        if (gaps.Count < MinChunkGaps)
            return null;

        (double Share, int Multiples) Fit(double grid)
        {
            int on = 0;
            var counts = new Dictionary<int, int>();
            foreach (var g in gaps)
            {
                int k = (int)Math.Round(g / grid);
                if (k >= 1 && Math.Abs(g - k * grid) <= LatencyToleranceMs)
                {
                    on++;
                    counts[k] = counts.GetValueOrDefault(k) + 1;
                }
            }
            return (on / (double)gaps.Count, counts.Count(c => c.Value >= 3));
        }

        // the largest grid that fits (a 16 ms grid also fits 8 ms), then the best fit right around it
        double? found = null;
        for (double grid = MaxLatencyMs; grid >= MinLatencyMs; grid -= 0.25)
        {
            var (share, multiples) = Fit(grid);
            if (share >= LatencyShare && multiples >= 3)
            {
                found = grid;
                break;
            }
        }
        if (found is not { } top)
            return null;
        double best = top, bestShare = 0;
        for (double grid = top - 1; grid <= top + 0.5; grid += 0.05)
        {
            var (share, multiples) = Fit(grid);
            if (multiples >= 3 && share > bestShare)
                (best, bestShare) = (grid, share);
        }
        return new BusHint("latency",
            $"Bytes arrive in bursts every {best:0} ms: the USB adapter's latency timer",
            "The adapter holds received bytes until its latency timer fires, so frame times, gaps and response times are " +
            $"rounded to about {best:0} ms and frames can be split or merged by time. Set the latency timer to 1 ms: on Windows, " +
            "Device Manager > Ports > the adapter > Port Settings > Advanced > Latency Timer; on Linux, " +
            "echo 1 > /sys/bus/usb-serial/devices/ttyUSB0/latency_timer (as root; ttyUSB0 being the adapter); on macOS, " +
            "FTDI's own driver reads it from its configuration (Apple's built-in driver has no setting). Gekpull splits " +
            "frames by content, so decoding still works; only the timing is coarse.",
            $"{bestShare:0%} of {gaps.Count} gaps between received chunks are multiples of {best:0.0} ms");
    }

    public static List<BusHint> Analyze(IReadOnlyList<BusFrame> allFrames)
    {
        var frames = allFrames.Count > Window ? allFrames.Skip(allFrames.Count - Window).ToList() : allFrames;
        var hints = new List<BusHint>();
        if (frames.Count == 0)
            return hints;

        var known = new HashSet<byte>(frames.Where(f => f.Kind == BusFrameKind.Frame && f.Slave is { } s && s != 0).Select(f => f.Slave!.Value));
        var validBySlave = new Dictionary<byte, int>();
        var badBySlave = new Dictionary<byte, int>();
        int valid = 0, bad = 0, badUnattributed = 0, garbage = 0;
        var exchanges = new List<Exchange>();
        Exchange? cur = null;
        BusFrame? last = null;

        foreach (var f in frames)
        {
            switch (f.Kind)
            {
                case BusFrameKind.Frame:
                    valid++;
                    if (f.Slave is { } vs && vs != 0)
                        Inc(validBySlave, vs);
                    if (f.Direction == BusDirection.Request)
                    {
                        if (cur is not null)
                            exchanges.Add(cur);
                        cur = new Exchange(f) { Before = last };
                    }
                    else if (f.Direction == BusDirection.Response && cur is not null)
                    {
                        if (f.Slave == cur.Slave && f.ResponseMs is not null && cur.Response is null)
                            cur.Response = f;
                        else if (f.Slave == cur.Slave)
                            cur.ExtraSameSlave++;
                        else if (f.Slave is { } other)
                            cur.OtherSlaves.Add(other);
                    }
                    break;
                case BusFrameKind.BadChecksum:
                    bad++;
                    // the address byte may be the damaged one: then it is most likely the answer to the open request
                    byte? who = f.Slave is { } bs && known.Contains(bs) ? bs : cur is { IsBroadcast: false } ? cur.Slave : null;
                    if (who is { } w)
                        Inc(badBySlave, w);
                    else
                        badUnattributed++;
                    if (cur is { Response: null })
                        cur.BadAnswer = true;
                    break;
                case BusFrameKind.Garbage:
                    if (cur is { Response: null, BadAnswer: false, GarbageAfter: null } && last == cur.Request
                        && Ms(f.StartTicks - cur.Request.EndTicks) <= EchoWindowMs)
                        cur.GarbageAfter = f;
                    else
                        garbage++;
                    break;
            }
            last = f;
        }
        // the last request may still be waiting for its answer: it isn't counted as a timeout
        var open = cur;
        var withOpen = open is null ? exchanges : [.. exchanges, open];

        CheckCrc(hints, valid, bad, badUnattributed, validBySlave, badBySlave);
        CheckUnreadable(hints, valid, garbage);
        var late = CheckLate(hints, withOpen);
        CheckTimeouts(hints, exchanges, late, badBySlave);
        CheckEcho(hints, withOpen);
        CheckDuplicates(hints, withOpen, late);
        CheckAddressExceptions(hints, frames);
        return hints;
    }

    // ---------- §7 row 1 and 2: checksum errors ----------

    private static void CheckCrc(List<BusHint> hints, int valid, int bad, int badUnattributed,
        Dictionary<byte, int> validBySlave, Dictionary<byte, int> badBySlave)
    {
        int total = valid + bad;
        if (total < MinFramesForCrc || bad == 0)
            return;
        int FramesOf(byte s) => validBySlave.GetValueOrDefault(s) + badBySlave.GetValueOrDefault(s);
        var slaves = validBySlave.Keys.Union(badBySlave.Keys).Order().ToList();
        var affected = slaves.Where(s => badBySlave.GetValueOrDefault(s) >= 2 && badBySlave.GetValueOrDefault(s) >= CrcBusRate * FramesOf(s)).ToList();

        // one slave only: it has clearly more bad frames than chance, and the others are clean
        if (affected.Count == 1 && badUnattributed <= 1)
        {
            byte s = affected[0];
            int sBad = badBySlave[s], sFrames = FramesOf(s);
            var others = slaves.Where(o => o != s).ToList();
            int oFrames = others.Sum(FramesOf), oBad = others.Sum(o => badBySlave.GetValueOrDefault(o));
            if (sBad >= MinSlaveBadFrames && sFrames >= MinSlaveFrames && sBad >= CrcSlaveRate * sFrames
                && others.Count > 0 && oFrames >= MinSlaveFrames && oBad <= CleanRate * oFrames)
            {
                hints.Add(new BusHint("crc-slave", $"Checksum errors on slave {s} only",
                    "that device's wiring (its A/B pair or a long stub), its serial settings, or its transceiver",
                    $"{sBad} of {sFrames} frames from slave {s} had bad checksums; {oBad} of {oFrames} from {SlaveList(others)}"));
                return;
            }
        }
        if (bad < MinBadFrames || bad < CrcBusRate * total)
            return;
        var withBad = slaves.Where(s => badBySlave.ContainsKey(s)).ToList();
        string where = withBad.Count == 0 ? "" : $" (from {SlaveList(withBad)}{(badUnattributed > 0 ? $" and {badUnattributed} with no clear address" : "")})";
        string oneSlave = slaves.Count == 1 ? "; only one slave is on the bus, so it may also be that device" : "";
        hints.Add(new BusHint("crc-bus", "Frequent checksum errors across the bus",
            "the physical layer: A/B polarity, missing 120 Ω termination at the trunk ends, missing bias resistors, long stubs, " +
            "or a baud rate/parity that doesn't match the devices (try Auto-detect)",
            $"{bad} of {total} frames had bad checksums ({Pct(bad, total)}){where}{oneSlave}"));
    }

    private static void CheckUnreadable(List<BusHint> hints, int valid, int garbage)
    {
        if (garbage < MinGarbagePieces || garbage <= valid)
            return;
        hints.Add(new BusHint("unreadable", "Most of the line is unreadable",
            "the monitor's baud rate, parity or framing doesn't match the bus (try Auto-detect), A and B swapped, or no bias on an idle line",
            $"{garbage} pieces of bytes that are no frame, against {valid} valid frames"));
    }

    // ---------- §7 row 4: a response after the master's next request ----------

    /// <summary>
    /// A request to a slave times out, the master asks again, and an answer comes much sooner than this slave usually
    /// answers (or the slave answers twice): the first answer was most likely to the earlier request. Returns the
    /// exchanges taken as late answers, so the timeout and duplicate checks don't count them again. The last exchange may
    /// be open (no request after it yet); it can still be the late answer to the one before.
    /// </summary>
    private static HashSet<Exchange> CheckLate(List<BusHint> hints, List<Exchange> exchanges)
    {
        var late = new HashSet<Exchange>();
        // a slave's usual response time, from answers not preceded by a timeout of the same slave
        var typical = new Dictionary<byte, double>();
        foreach (var g in exchanges.Select((e, i) => (e, prev: i > 0 ? exchanges[i - 1] : null))
                     .Where(x => x.e.Response?.ResponseMs is not null && !(x.prev is { TimedOut: true } p && p.Slave == x.e.Slave))
                     .GroupBy(x => x.e.Slave))
        {
            var times = g.Select(x => x.e.Response!.ResponseMs!.Value).ToList();
            if (times.Count >= 3)
                typical[g.Key] = Median(times);
        }
        var bySlave = new Dictionary<byte, List<(double LateMs, double AfterNextMs)>>();
        for (int i = 1; i < exchanges.Count; i++)
        {
            var prev = exchanges[i - 1];
            var e = exchanges[i];
            if (!prev.TimedOut || e.Slave != prev.Slave || e.IsBroadcast || e.Response is not { ResponseMs: { } rspMs } rsp)
                continue;
            // much sooner than usual, or answered twice; without a usual time, a quick answer alone could just be a fast device
            bool early = typical.TryGetValue(e.Slave, out var t) && rspMs < 0.5 * t;
            if (!early && e.ExtraSameSlave == 0)
                continue;
            late.Add(e);
            if (!bySlave.TryGetValue(e.Slave, out var list))
                bySlave[e.Slave] = list = [];
            list.Add((Ms(rsp.StartTicks - prev.Request.EndTicks), rspMs));
        }
        foreach (var (slave, events) in bySlave.OrderBy(kv => kv.Key))
        {
            if (events.Count < MinLateEvents)
            {
                foreach (var e in late.Where(e => e.Slave == slave).ToList())
                    late.Remove(e);
                continue;
            }
            int requests = exchanges.Count(e => e.Slave == slave);
            string usual = typical.TryGetValue(slave, out var t) ? $"; it usually answers in {F(t)} ms" : "";
            hints.Add(new BusHint($"late-{slave}", $"Slave {slave} answers after the master's next request",
                "the master's response timeout is shorter than the device's turnaround: raise the timeout",
                $"{events.Count} of {requests} requests to slave {slave} timed out and were repeated, then an answer came " +
                $"{F(Median(events.Select(x => x.AfterNextMs)))} ms after the repeat, about {F(Median(events.Select(x => x.LateMs)))} ms " +
                $"after the first request (median){usual}"));
        }
        return late;
    }

    // ---------- §7 row 3: clean responses, but every other poll times out ----------

    private static void CheckTimeouts(List<BusHint> hints, List<Exchange> exchanges, HashSet<Exchange> late, Dictionary<byte, int> badBySlave)
    {
        // a late answer means the request before it timed out for that reason: leave those to the late-response hint
        var lateCause = new HashSet<Exchange>();
        for (int i = 1; i < exchanges.Count; i++)
            if (late.Contains(exchanges[i]))
                lateCause.Add(exchanges[i - 1]);

        foreach (var g in exchanges.Where(e => !e.IsBroadcast).GroupBy(e => e.Slave).OrderBy(g => g.Key))
        {
            var list = g.ToList();
            int timeouts = list.Count(e => e.TimedOut && !lateCause.Contains(e));
            var answered = list.Where(e => e.Response is not null).ToList();
            if (list.Count < MinRequestsForTimeouts || timeouts < MinTimeouts || answered.Count < MinTimeouts
                || timeouts < MinTimeoutShare * list.Count || timeouts > MaxTimeoutShare * list.Count
                || badBySlave.GetValueOrDefault(g.Key) > 1 || list.Any(e => e.BadAnswer))
                continue;
            double avg = answered.Average(e => e.Response!.ResponseMs ?? 0);
            string gaps = "";
            var gapTimedOut = list.Where(e => e.TimedOut && e.Before is not null).Select(Gap).ToList();
            var gapAnswered = answered.Where(e => e.Before is not null).Select(Gap).ToList();
            if (gapTimedOut.Count > 0 && gapAnswered.Count > 0)
                gaps = $"; the master sent the unanswered ones {F(Median(gapTimedOut))} ms after the frame before, the answered ones {F(Median(gapAnswered))} ms after (median)";
            hints.Add(new BusHint($"timeouts-{g.Key}", $"Slave {g.Key} answers cleanly, but often not at all",
                "the master's response timeout or the delay between polls (frame gap) is too short for this device; see the master timing checks (spec 14 §8)",
                $"{timeouts} of {list.Count} requests to slave {g.Key} got no answer; the {answered.Count} answers had good checksums (avg {F(avg)} ms){gaps}"));
        }

        static double Gap(Exchange e) => Ms(e.Request.StartTicks - e.Before!.EndTicks);
    }

    // ---------- §7 row 5: garbage right after a request ----------

    private static void CheckEcho(List<BusHint> hints, List<Exchange> exchanges)
    {
        int requests = exchanges.Count;
        var events = exchanges.Where(e => e.GarbageAfter is not null).ToList();
        if (requests < MinRequestsForEcho || events.Count < MinEchoEvents || events.Count < EchoShare * requests)
            return;
        int answered = events.Count(e => e.Response is not null);
        double gap = Median(events.Select(e => Ms(e.GarbageAfter!.StartTicks - e.Request.EndTicks)));
        int bytes = events.Sum(e => e.GarbageAfter!.Data.Length);
        hints.Add(new BusHint("echo", "Garbage right after requests",
            "echo from a 2-wire adapter without echo suppression, or driver-enable timing: the master's transmitter " +
            "switching off late or glitching when it releases the line",
            $"{events.Count} of {requests} requests were followed within {F(gap)} ms (median) by bytes that are no frame " +
            $"({bytes} bytes in all); {answered} of them still got a clean answer"));
    }

    // ---------- §7 row 6: more than one answer to one request ----------

    private static void CheckDuplicates(List<BusHint> hints, List<Exchange> exchanges, HashSet<Exchange> late)
    {
        var same = new Dictionary<byte, int>();
        var other = new List<(byte Asked, byte Answered)>();
        for (int i = 0; i < exchanges.Count; i++)
        {
            var e = exchanges[i];
            if (e.IsBroadcast || late.Contains(e))
                continue;
            if (e.Response is not null && e.ExtraSameSlave > 0)
                same[e.Slave] = same.GetValueOrDefault(e.Slave) + 1;
            // an answer from another address, unless that address was just asked and timed out (a late answer)
            foreach (byte o in e.OtherSlaves)
                if (!(i > 0 && exchanges[i - 1] is { TimedOut: true } p && p.Slave == o))
                    other.Add((e.Slave, o));
        }
        int count = same.Values.Sum() + other.Count;
        if (count < MinDuplicateEvents)
            return;
        var parts = new List<string>();
        foreach (var (s, n) in same.OrderBy(kv => kv.Key))
            parts.Add($"{n} request(s) to slave {s} were answered twice by address {s}");
        foreach (var g in other.GroupBy(x => x).OrderBy(g => g.Key.Asked))
            parts.Add($"{g.Count()} request(s) to slave {g.Key.Asked} were also answered by address {g.Key.Answered}");
        hints.Add(new BusHint("duplicate", "More than one answer to one request",
            "two devices set to the same slave address (their answers collide, so also look for checksum errors), " +
            "or a device answering to an address that isn't its own",
            string.Join("; ", parts)));
    }

    // ---------- §7 row 7: exception 02 / 03 repeatedly from one slave ----------

    private static void CheckAddressExceptions(List<BusHint> hints, IReadOnlyList<BusFrame> frames)
    {
        var bySlave = frames
            .Where(f => f.Kind == BusFrameKind.Frame && f.Direction == BusDirection.Response && f.Function is >= 0x80 && f.Slave is not null)
            .Select(f => (f, code: ExceptionCode(f)))
            .Where(x => x.code is 2 or 3)
            .GroupBy(x => x.f.Slave!.Value)
            .OrderBy(g => g.Key);
        foreach (var g in bySlave)
        {
            var list = g.ToList();
            if (list.Count < MinAddressExceptions)
                continue;
            int c2 = list.Count(x => x.code == 2), c3 = list.Count(x => x.code == 3);
            var counts = new List<string>();
            if (c2 > 0) counts.Add($"{c2}× 02 Illegal Data Address");
            if (c3 > 0) counts.Add($"{c3}× 03 Illegal Data Value");
            var asked = list.Select(x => x.f.AnsweredRequest).OfType<ModbusRequestInfo>().Distinct().Take(3)
                .Select(r => $"FC{r.Function:D2} at {r.Address}, quantity {r.Quantity}").ToList();
            string examples = asked.Count > 0 ? $", e.g. to {string.Join("; ", asked)}" : "";
            hints.Add(new BusHint($"exceptions-{g.Key}", $"Slave {g.Key} keeps refusing addresses or quantities",
                "the master's register map or quantity doesn't match this device (an offset of one, a 40001-style address sent as is, " +
                "or a read longer than the device allows)",
                $"slave {g.Key} answered {string.Join(" and ", counts)}{examples}"));
        }
    }

    /// <summary>The exception code of an exception response (RTU or ASCII).</summary>
    public static byte? ExceptionCode(BusFrame f)
    {
        var d = f.Data;
        if (d.Length > 0 && d[0] == (byte)':')
            return d.Length >= 7 && byte.TryParse(System.Text.Encoding.ASCII.GetString(d, 5, 2), NumberStyles.HexNumber, null, out var c) ? c : null;
        return d.Length >= 3 ? d[2] : null;
    }

    // ---------- helpers ----------

    private static void Inc(Dictionary<byte, int> d, byte key) => d[key] = d.GetValueOrDefault(key) + 1;

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private static double Median(IEnumerable<double> values)
    {
        var v = values.Order().ToList();
        if (v.Count == 0)
            return 0;
        return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2;
    }

    private static string F(double ms) => ms.ToString("0.#", CultureInfo.InvariantCulture);

    private static string Pct(int part, int whole) => (100.0 * part / whole).ToString("0.#", CultureInfo.InvariantCulture) + " %";

    private static string SlaveList(IReadOnlyList<byte> slaves) =>
        (slaves.Count == 1 ? "slave " : "slaves ") + string.Join(", ", slaves);
}
