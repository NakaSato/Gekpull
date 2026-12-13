using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.IO.Ports;
using System.Threading;
using System.Threading.Tasks;
using Gekpull.Models;

namespace Gekpull.Services;

/// <summary>How a monitor session is wired (spec 14 MON-1).</summary>
public enum BusTapMode
{
    /// <summary>One port in parallel on the bus: both directions mixed, direction inferred (CAP-1).</summary>
    Bus,
    /// <summary>Two ports, one per signal direction: A hears the master (requests), B the slaves (responses) (CAP-2).</summary>
    TwoPort,
}

/// <summary>
/// The port(s) a monitor listens on: serial settings and RTU or ASCII framing (spec 14 MON-3). With <see cref="PortB"/>
/// set it is a two-port tap (CAP-2): <see cref="PortName"/> is port A (master → slave), <see cref="PortB"/> port B
/// (slave → master); both use the same serial settings.
/// </summary>
public sealed record BusMonitorSettings(string PortName, int BaudRate = 9600, Parity Parity = Parity.None, int DataBits = 8,
    StopBits StopBits = StopBits.One, FrameProtocol Framing = FrameProtocol.Rtu, string? PortB = null)
{
    public double BitsPerChar => SerialTiming.BitsPerChar(DataBits, Parity, StopBits);

    public bool IsTwoPort => PortB is not null;

    public string Describe() =>
        $"{(Framing == FrameProtocol.Ascii ? "ASCII" : "RTU")} {(IsTwoPort ? $"A={PortName} B={PortB}" : PortName)} {BaudRate} {new ConnectionSettings(ConnectionKind.RtuSerial, DataBits: DataBits, Parity: Parity, StopBits: StopBits).SerialFormat}";

    /// <summary>The settings of one port alone (what a port factory is given): port B's name for <see cref="BusPort.B"/>.</summary>
    public BusMonitorSettings ForPort(BusPort port) => port == BusPort.B ? this with { PortName = PortB ?? "", PortB = null } : this with { PortB = null };
}

/// <summary>Where monitored bytes come from. Read blocks briefly and returns 0 when nothing arrived (a fake in tests).</summary>
public interface IBusSource : IDisposable
{
    int Read(byte[] buffer);

    /// <summary>
    /// The input control lines now (spec 14 V-4), read only, never set; null when the source can't report them. Called on
    /// the thread that reads. <see cref="ControlLineLevels.Rings"/> counts ring indications since the source opened.
    /// </summary>
    ControlLineLevels? ReadControlLines() => null;
}

/// <summary>The input control lines of a serial port (spec 14 V-4).</summary>
public enum ControlLine { Cts, Dsr, Dcd, Ri }

/// <summary>
/// The levels of CTS, DSR and DCD (true = asserted) and how many ring indications (RI) arrived since the port opened:
/// RI has no level a port can read, only a pulse event.
/// </summary>
public readonly record struct ControlLineLevels(bool Cts, bool Dsr, bool Dcd, int Rings = 0);

/// <summary>
/// One control-line event on a capture port, on the frames' Stopwatch clock. <see cref="Initial"/> marks the levels read
/// when the port opened (not a change); a ring (RI) is a pulse: <see cref="State"/> true, never followed by an "off".
/// </summary>
public readonly record struct ControlLineEvent(long Ticks, BusPort Port, ControlLine Line, bool State, bool Initial = false);

/// <summary>
/// Polls one source's control lines at most every <see cref="IntervalMs"/> (on its reading thread) and reports only
/// changes, after the initial levels. A source that returns null or throws is not asked again this session.
/// </summary>
internal sealed class ControlLineWatcher(BusPort port)
{
    public const double IntervalMs = 20;
    private static readonly long IntervalTicks = (long)(IntervalMs * Stopwatch.Frequency / 1000);
    private long _next;
    private ControlLineLevels? _last;
    private bool _off;

    public void Poll(IBusSource source, long now, Action<ControlLineEvent>? raise)
    {
        if (_off || now < _next)
            return;
        _next = now + IntervalTicks;
        ControlLineLevels? read;
        try
        {
            read = source.ReadControlLines();
        }
        catch (Exception)
        {
            read = null; // e.g. a pseudo-terminal without modem lines: frames go on, lines stay unknown
        }
        if (read is not { } cur)
        {
            _off = true;
            return;
        }
        if (_last is not { } prev)
        {
            raise?.Invoke(new(now, port, ControlLine.Cts, cur.Cts, true));
            raise?.Invoke(new(now, port, ControlLine.Dsr, cur.Dsr, true));
            raise?.Invoke(new(now, port, ControlLine.Dcd, cur.Dcd, true));
        }
        else
        {
            if (cur.Cts != prev.Cts) raise?.Invoke(new(now, port, ControlLine.Cts, cur.Cts));
            if (cur.Dsr != prev.Dsr) raise?.Invoke(new(now, port, ControlLine.Dsr, cur.Dsr));
            if (cur.Dcd != prev.Dcd) raise?.Invoke(new(now, port, ControlLine.Dcd, cur.Dcd));
            for (int i = prev.Rings; i < cur.Rings; i++)
                raise?.Invoke(new(now, port, ControlLine.Ri, true));
        }
        _last = cur;
    }
}

/// <summary>
/// A serial port opened receive-only (MON-2): this class has no write path at all, and RTS/DTR stay off, so a bus tap
/// never drives the line. A short read timeout lets the loop notice silence and Stop. Control lines (V-4) are only read:
/// CTS, DSR and DCD by their holding properties, RI by counting <see cref="SerialPinChange.Ring"/> events (Windows
/// raises them; .NET on macOS and Linux may not, so RI can stay silent there).
/// </summary>
public sealed class SerialBusSource : IBusSource
{
    private readonly SerialPort _port;
    private int _rings;

    public SerialBusSource(BusMonitorSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.PortName))
            throw new ArgumentException("No serial port selected.");
        _port = new SerialPort(s.PortName, s.BaudRate, s.Parity, s.DataBits, s.StopBits)
        {
            ReadTimeout = 10,
            ReadBufferSize = 64 * 1024,
            Handshake = Handshake.None,
            DtrEnable = false,
            RtsEnable = false,
        };
        _port.PinChanged += (_, e) =>
        {
            if (e.EventType == SerialPinChange.Ring)
                Interlocked.Increment(ref _rings);
        };
        try
        {
            _port.Open();
        }
        catch
        {
            _port.Dispose();
            throw;
        }
    }

    public int Read(byte[] buffer)
    {
        try
        {
            return _port.Read(buffer, 0, buffer.Length);
        }
        catch (TimeoutException)
        {
            return 0;
        }
    }

    public ControlLineLevels? ReadControlLines() =>
        new(_port.CtsHolding, _port.DsrHolding, _port.CDHolding, Volatile.Read(ref _rings));

    public void Dispose() => _port.Dispose();
}

/// <summary>
/// Listens on a line it doesn't own and splits what it hears into frames with <see cref="BusFrameSplitter"/>
/// (spec 14, CAP-1 bus tap). One background task per session; frames are raised on that task in batches.
/// Separate from master connections (MON-5): it can run beside them, on another port.
/// </summary>
public sealed class BusMonitorService : IAsyncDisposable
{
    /// <summary>The OS can't time serial reads finer than this, so silence shorter than it is not used to end frames.</summary>
    public const double SilenceFloorMs = 20;

    private readonly Func<BusMonitorSettings, IBusSource> _open;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public BusMonitorService(Func<BusMonitorSettings, IBusSource>? open = null) =>
        _open = open ?? (s => new SerialBusSource(s));

    public bool IsRunning => _loop is { IsCompleted: false };

    /// <summary>Frames completed since the last batch (on the monitor's task).</summary>
    public event Action<IReadOnlyList<BusFrame>>? FramesCaptured;
    /// <summary>Every chunk as received, with its Stopwatch timestamp and port (on a monitor task), for capture files.</summary>
    public event Action<byte[], long, BusPort>? ChunkReceived;
    /// <summary>A control line's initial level or change on a capture port (on a monitor task; spec 14 V-4).</summary>
    public event Action<ControlLineEvent>? ControlLineChanged;
    /// <summary>A request that got no response before the next request, by slave (on the monitor's task).</summary>
    public event Action<byte>? NoResponse;
    /// <summary>The port is open and listening.</summary>
    public event Action? Listening;
    /// <summary>The session ended: null when stopped, or the error that ended it.</summary>
    public event Action<Exception?>? Stopped;

    public void Start(BusMonitorSettings settings)
    {
        if (IsRunning)
            throw new InvalidOperationException("The monitor is already running.");
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _loop = Task.Run(() => Run(settings, ct), CancellationToken.None);
    }

    public async Task StopAsync()
    {
        if (_cts is null || _loop is null)
            return;
        _cts.Cancel();
        await _loop.ConfigureAwait(false);
    }

    private void Run(BusMonitorSettings s, CancellationToken ct)
    {
        if (s.IsTwoPort)
        {
            RunTwoPort(s, ct);
            return;
        }
        Exception? fatal = null;
        try
        {
            using var source = _open(s);
            Listening?.Invoke();
            double silenceMs = BusFrameSplitter.SilenceMs(s.BaudRate, s.BitsPerChar, SilenceFloorMs);
            var splitter = new BusFrameSplitter(s.Framing, (long)(silenceMs * Stopwatch.Frequency / 1000));
            splitter.NoResponse += slave => NoResponse?.Invoke(slave);
            var buf = new byte[4096];
            var lines = new ControlLineWatcher(BusPort.Bus);
            lines.Poll(source, Stopwatch.GetTimestamp(), ControlLineChanged);
            while (!ct.IsCancellationRequested)
            {
                int n = source.Read(buf);
                long now = Stopwatch.GetTimestamp();
                if (n > 0)
                    ChunkReceived?.Invoke(buf[..n], now, BusPort.Bus);
                var frames = n > 0 ? splitter.Add(buf.AsSpan(0, n), now) : splitter.Idle(now);
                if (frames.Count > 0)
                    FramesCaptured?.Invoke(frames);
                lines.Poll(source, now, ControlLineChanged);
            }
            var rest = splitter.Flush();
            if (rest.Count > 0)
                FramesCaptured?.Invoke(rest);
        }
        catch (Exception ex)
        {
            fatal = ex;
        }
        Stopped?.Invoke(fatal);
    }

    /// <summary>
    /// The two-port tap (CAP-2): both ports open receive-only, one reader per port, and one <see cref="BusTapMerger"/>
    /// fed under a lock. The timestamp is taken inside the lock, so chunks reach the merger in the order of their times
    /// across both ports. If either port fails, both stop.
    /// </summary>
    private void RunTwoPort(BusMonitorSettings s, CancellationToken ct)
    {
        Exception? fatal = null;
        IBusSource? a = null, b = null;
        try
        {
            if (string.Equals(s.PortName, s.PortB, StringComparison.Ordinal))
                throw new ArgumentException("Ports A and B must be different ports.");
            a = Open(s, BusPort.A);
            b = Open(s, BusPort.B);
            Listening?.Invoke();
            double silenceMs = BusFrameSplitter.SilenceMs(s.BaudRate, s.BitsPerChar, SilenceFloorMs);
            var merger = new BusTapMerger(s.Framing, (long)(silenceMs * Stopwatch.Frequency / 1000));
            merger.NoResponse += slave => NoResponse?.Invoke(slave);
            var gate = new object();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Exception? failed = null;
            void Read(IBusSource source, BusPort port)
            {
                try
                {
                    var buf = new byte[4096];
                    var lines = new ControlLineWatcher(port);
                    lock (gate)
                        lines.Poll(source, Stopwatch.GetTimestamp(), ControlLineChanged);
                    while (!stop.IsCancellationRequested)
                    {
                        int n = source.Read(buf);
                        lock (gate)
                        {
                            long now = Stopwatch.GetTimestamp();
                            if (n > 0)
                                ChunkReceived?.Invoke(buf[..n], now, port);
                            var frames = n > 0 ? merger.Add(port, buf.AsSpan(0, n), now) : merger.Idle(port, now);
                            if (frames.Count > 0)
                                FramesCaptured?.Invoke(frames);
                            lines.Poll(source, now, ControlLineChanged);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref failed, new Exception($"Port {port} ({(port == BusPort.A ? s.PortName : s.PortB)}): {ex.Message}", ex), null);
                    stop.Cancel();
                }
            }
            var readerB = Task.Run(() => Read(b, BusPort.B), CancellationToken.None);
            Read(a, BusPort.A);
            readerB.Wait(CancellationToken.None);
            lock (gate)
            {
                var rest = merger.Flush();
                if (rest.Count > 0)
                    FramesCaptured?.Invoke(rest);
            }
            fatal = failed;
        }
        catch (Exception ex)
        {
            fatal = ex;
        }
        finally
        {
            a?.Dispose();
            b?.Dispose();
        }
        Stopped?.Invoke(fatal);
    }

    private IBusSource Open(BusMonitorSettings s, BusPort port)
    {
        try
        {
            return _open(s.ForPort(port));
        }
        catch (Exception ex)
        {
            throw new Exception($"Port {port} ({(port == BusPort.A ? s.PortName : s.PortB)}): {ex.Message}", ex);
        }
    }

    // ---------- auto-detect (MON-3) ----------

    /// <summary>The settings auto-detect tries: common baud rates × 8N1 / 8E1 / 8N2 for RTU, and 7E1 for ASCII.</summary>
    public static IReadOnlyList<BusMonitorSettings> DetectCandidates(string port)
    {
        var list = new List<BusMonitorSettings>();
        foreach (int baud in (int[])[9600, 19200, 38400, 115200, 4800, 57600])
        {
            list.Add(new(port, baud, Parity.None, 8, StopBits.One));
            list.Add(new(port, baud, Parity.Even, 8, StopBits.One));
            list.Add(new(port, baud, Parity.None, 8, StopBits.Two));
        }
        list.Add(new(port, 9600, Parity.Even, 7, StopBits.One, FrameProtocol.Ascii));
        list.Add(new(port, 19200, Parity.Even, 7, StopBits.One, FrameProtocol.Ascii));
        return list;
    }

    /// <summary>
    /// Listens with each candidate for <paramref name="each"/> and counts what decodes (receive-only, like a session).
    /// The best is the one with the most valid frames, then the fewest bad frames and garbage bytes. Stops early once a
    /// candidate has 10 valid frames and nothing bad. Can't run while a session is open on the port.
    /// </summary>
    public Task<List<DetectResult>> DetectAsync(IReadOnlyList<BusMonitorSettings> candidates, TimeSpan each,
        IProgress<(int Index, BusMonitorSettings Settings)>? progress, CancellationToken ct)
    {
        if (IsRunning)
            throw new InvalidOperationException("Stop the monitor before auto-detecting.");
        return Task.Run(() =>
        {
            var results = new List<DetectResult>();
            for (int i = 0; i < candidates.Count && !ct.IsCancellationRequested; i++)
            {
                var s = candidates[i];
                progress?.Report((i, s));
                var r = Listen(s, each, ct);
                results.Add(r);
                if (r.ValidFrames >= 10 && r.BadFrames == 0 && r.GarbageBytes == 0)
                    break; // clearly right: no need to try the rest
            }
            return results.OrderByDescending(r => r.Score).ToList();
        }, CancellationToken.None);
    }

    private DetectResult Listen(BusMonitorSettings s, TimeSpan each, CancellationToken ct)
    {
        int valid = 0, bad = 0, garbage = 0;
        using var source = _open(s);
        double silenceMs = BusFrameSplitter.SilenceMs(s.BaudRate, s.BitsPerChar, SilenceFloorMs);
        var splitter = new BusFrameSplitter(s.Framing, (long)(silenceMs * Stopwatch.Frequency / 1000));
        var buf = new byte[4096];
        var sw = Stopwatch.StartNew();
        void Tally(List<BusFrame> frames)
        {
            foreach (var f in frames)
            {
                if (f.Kind == BusFrameKind.Frame) valid++;
                else if (f.Kind == BusFrameKind.BadChecksum) bad++;
                else garbage += f.Data.Length;
            }
        }
        while (sw.Elapsed < each && !ct.IsCancellationRequested)
        {
            int n = source.Read(buf);
            long now = Stopwatch.GetTimestamp();
            Tally(n > 0 ? splitter.Add(buf.AsSpan(0, n), now) : splitter.Idle(now));
        }
        Tally(splitter.Flush());
        return new DetectResult(s, valid, bad, garbage);
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}

/// <summary>What one auto-detect candidate heard.</summary>
public sealed record DetectResult(BusMonitorSettings Settings, int ValidFrames, int BadFrames, int GarbageBytes)
{
    /// <summary>Valid frames count most; bad frames and garbage count against (a wrong baud rate makes plenty of both).</summary>
    public double Score => ValidFrames * 10 - BadFrames * 3 - GarbageBytes / 4.0;
}
