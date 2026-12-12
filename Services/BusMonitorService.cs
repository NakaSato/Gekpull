using System;
using System.Collections.Generic;
using System.Diagnostics;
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

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
