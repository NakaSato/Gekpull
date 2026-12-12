using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.IO.Ports;
using System.Threading;
using System.Threading.Tasks;
using Gekpull.Models;

namespace Gekpull.Services;

/// <summary>The port a monitor listens on: serial settings and RTU or ASCII framing (spec 14 MON-3).</summary>
public sealed record BusMonitorSettings(string PortName, int BaudRate = 9600, Parity Parity = Parity.None, int DataBits = 8,
    StopBits StopBits = StopBits.One, FrameProtocol Framing = FrameProtocol.Rtu)
{
    public double BitsPerChar => SerialTiming.BitsPerChar(DataBits, Parity, StopBits);

    public string Describe() =>
        $"{(Framing == FrameProtocol.Ascii ? "ASCII" : "RTU")} {PortName} {BaudRate} {new ConnectionSettings(ConnectionKind.RtuSerial, DataBits: DataBits, Parity: Parity, StopBits: StopBits).SerialFormat}";
}

/// <summary>Where monitored bytes come from. Read blocks briefly and returns 0 when nothing arrived (a fake in tests).</summary>
public interface IBusSource : IDisposable
{
    int Read(byte[] buffer);
}

/// <summary>
/// A serial port opened receive-only (MON-2): this class has no write path at all, and RTS/DTR stay off, so a bus tap
/// never drives the line. A short read timeout lets the loop notice silence and Stop.
/// </summary>
public sealed class SerialBusSource : IBusSource
{
    private readonly SerialPort _port;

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
    /// <summary>Every chunk as received, with its Stopwatch timestamp (on the monitor's task), for capture files.</summary>
    public event Action<byte[], long>? ChunkReceived;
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
        Exception? fatal = null;
        try
        {
            using var source = _open(s);
            Listening?.Invoke();
            double silenceMs = BusFrameSplitter.SilenceMs(s.BaudRate, s.BitsPerChar, SilenceFloorMs);
            var splitter = new BusFrameSplitter(s.Framing, (long)(silenceMs * Stopwatch.Frequency / 1000));
            splitter.NoResponse += slave => NoResponse?.Invoke(slave);
            var buf = new byte[4096];
            while (!ct.IsCancellationRequested)
            {
                int n = source.Read(buf);
                long now = Stopwatch.GetTimestamp();
                if (n > 0)
                    ChunkReceived?.Invoke(buf[..n], now);
                var frames = n > 0 ? splitter.Add(buf.AsSpan(0, n), now) : splitter.Idle(now);
                if (frames.Count > 0)
                    FramesCaptured?.Invoke(frames);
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
