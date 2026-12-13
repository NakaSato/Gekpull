using System;
using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using System.Threading;
using System.Threading.Tasks;
using Gekpull.Models;

namespace Gekpull.Services;

/// <summary>
/// The serial pass-through's settings (spec 14 CAP-3): the device's real port with its serial settings and RS-485 RTS
/// option, and the application side: null for a pseudo-terminal Gekpull creates (macOS/Linux), else the name of
/// Gekpull's end of a virtual pair (com0com on Windows).
/// </summary>
public sealed record SerialPassSettings(string DevicePort, int BaudRate = 9600, Parity Parity = Parity.None, int DataBits = 8,
    StopBits StopBits = StopBits.One, FrameProtocol Framing = FrameProtocol.Rtu, RtsControl Rts = RtsControl.Off,
    string? ApplicationPort = null)
{
    public double BitsPerChar => SerialTiming.BitsPerChar(DataBits, Parity, StopBits);

    public bool UsesPty => ApplicationPort is null;

    public string SerialFormat => new ConnectionSettings(ConnectionKind.RtuSerial, DataBits: DataBits, Parity: Parity, StopBits: StopBits).SerialFormat;

    public string Describe() =>
        $"{(Framing == FrameProtocol.Ascii ? "ASCII" : "RTU")} {DevicePort} {BaudRate} {SerialFormat}{ConnectionSettings.RtsText(Rts)}";
}

/// <summary>The device's port as the relay uses it: Read returns 0 when nothing came within a short timeout (a fake in tests).</summary>
public interface IPassDevice : IDisposable
{
    int Read(byte[] buffer);
    void Write(byte[] data);
}

/// <summary>The device's real serial port, with writes under RS-485 RTS direction control when chosen (spec 14 MT-4).</summary>
public sealed class SerialPassDevice : IPassDevice
{
    private readonly SerialPort _port;
    private readonly SerialLine _line;
    private readonly RtsControl _rts;
    private readonly double _bitsPerChar;
    private readonly int _baud;

    public SerialPassDevice(SerialPassSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.DevicePort))
            throw new ArgumentException("No device port selected.");
        _port = new SerialPort(s.DevicePort, s.BaudRate, s.Parity, s.DataBits, s.StopBits)
        {
            ReadTimeout = ReadTimeoutMs, // short, so the loop sees Stop and never closes the port under a pending Read (macOS)
            WriteTimeout = 2000,
            ReadBufferSize = 64 * 1024,
            Handshake = Handshake.None,
        };
        try
        {
            _port.Open();
            RtsDirection.SetIdle(_port, s.Rts);
        }
        catch
        {
            _port.Dispose();
            throw;
        }
        _line = new SerialLine(_port);
        _rts = s.Rts;
        _bitsPerChar = s.BitsPerChar;
        _baud = s.BaudRate;
    }

    /// <summary>50 ms: shorter costs CPU for nothing (each .NET serial read call on macOS/Linux has overhead).</summary>
    public const int ReadTimeoutMs = 50;
    private long _nextPresenceCheck;

    public int Read(byte[] buffer)
    {
        // an unplugged USB adapter (or a closed pty) removes the device file, but .NET's Read on macOS/Linux just keeps
        // timing out: check once a second that the port still exists, so MON-4's reopen can start
        if (!OperatingSystem.IsWindows() && Stopwatch.GetTimestamp() >= _nextPresenceCheck)
        {
            _nextPresenceCheck = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
            if (!File.Exists(_port.PortName))
                throw new IOException("the port is gone (unplugged?)");
        }
        try
        {
            return _port.Read(buffer, 0, buffer.Length);
        }
        catch (TimeoutException)
        {
            return 0;
        }
    }

    public void Write(byte[] data) => RtsDirection.Send(_line, _rts, data, 0, data.Length, _bitsPerChar, _baud);

    public void Dispose() => _port.Dispose();
}

/// <summary>Which sides are up: the application (null when the pair can't tell) and the device port (with its last error).</summary>
public sealed record SerialPassState(bool? ApplicationConnected, bool DeviceOpen, string? DeviceError);

/// <summary>
/// A transparent serial relay (spec 14 CAP-3): Gekpull holds the device's real port and one end of a virtual serial pair;
/// the monitored application (SCADA, HMI, another master) opens the other end. Every byte is forwarded unchanged, both
/// ways, and reported with its side, so the direction is known for certain (from the application = request).
///
/// Two threads: one reads the application side and writes to the device, the other reads the device (and owns its port:
/// opens, reopens and closes it, so a port is never closed under a pending Read) and writes to the application.
/// MON-4: the application closing its end doesn't close the device port, and a device port that can't be opened or
/// fails doesn't close the application side; it is opened again every 2 s and at once on the next request.
/// Gekpull never adds bytes of its own: it writes to the device only what the application sent.
/// </summary>
public sealed class SerialPassThroughService : IAsyncDisposable
{
    public const int ReopenMs = 2000;

    private readonly Func<SerialPassSettings, IApplicationSide> _openApp;
    private readonly Func<SerialPassSettings, IPassDevice> _openDevice;
    private readonly object _gate = new();       // timestamps and Relayed are raised under it, so chunks keep their order
    private readonly object _deviceGate = new(); // the device as the application thread writes to it
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private IPassDevice? _device;
    private volatile bool _deviceBroken, _wantDevice;
    private bool? _appConnected;
    private string? _deviceError;

    public SerialPassThroughService(Func<SerialPassSettings, IApplicationSide>? openApp = null, Func<SerialPassSettings, IPassDevice>? openDevice = null)
    {
        _openApp = openApp ?? OpenApplicationSide;
        _openDevice = openDevice ?? (s => new SerialPassDevice(s));
    }

    /// <summary>A pty on macOS/Linux, else the named port of a virtual pair.</summary>
    public static IApplicationSide OpenApplicationSide(SerialPassSettings s) =>
        s.ApplicationPort is null
            ? PseudoTerminal.Create()
            : new SerialApplicationSide(s.ApplicationPort, s.BaudRate, s.Parity, s.DataBits, s.StopBits);

    public bool IsRunning => _loop is { IsCompleted: false };

    /// <summary>The path the application opens while running (the pty's slave, or Gekpull's end of the pair).</summary>
    public string? ApplicationPath { get; private set; }

    /// <summary>Bytes relayed (on a relay thread, in time order across both sides). <see cref="PassChunk.Client"/> is always 1.</summary>
    public event Action<PassChunk>? Relayed;
    /// <summary>Something worth a line in the log: sides opening and closing, errors (on a relay thread).</summary>
    public event Action<string>? Note;
    /// <summary>The application or device side changed (on a relay thread).</summary>
    public event Action<SerialPassState>? StateChanged;
    /// <summary>Stopped: null, or the error that stopped it (the application side failing).</summary>
    public event Action<Exception?>? Stopped;

    /// <summary>A Stopwatch timestamp taken under the same lock as the relayed chunks': no chunk stamped earlier is still on its way.</summary>
    public long Timestamp()
    {
        lock (_gate)
            return Stopwatch.GetTimestamp();
    }

    /// <summary>Creates or opens the application side (throws if it can't), then relays on background threads.</summary>
    public void Start(SerialPassSettings s)
    {
        if (IsRunning)
            throw new InvalidOperationException("The pass-through is already running.");
        var app = _openApp(s);
        ApplicationPath = app.Path;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _device = null;
        _deviceBroken = false;
        _wantDevice = true;
        _appConnected = app.CanTellConnection ? false : null;
        _deviceError = null;
        _loop = Task.Factory.StartNew(() => Run(app, s, ct), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public async Task StopAsync()
    {
        if (_cts is null || _loop is null)
            return;
        _cts.Cancel();
        await _loop.ConfigureAwait(false);
    }

    private void Changed() => StateChanged?.Invoke(new SerialPassState(_appConnected, Volatile.Read(ref _device) is not null, _deviceError));

    private void Run(IApplicationSide app, SerialPassSettings s, CancellationToken ct)
    {
        Exception? fatal = null;
        Note?.Invoke(app.CanTellConnection
            ? $"Virtual port {app.Path} ready: the application opens it as its serial port"
            : $"Opened {app.Path}, Gekpull's end of the virtual pair");
        Changed();
        var device = Task.Factory.StartNew(() => DeviceLoop(app, s, ct), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            ApplicationLoop(app, s, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            fatal = ex;
            _cts?.Cancel(); // the device loop ends too
        }
        catch (Exception) { }
        try { device.Wait(CancellationToken.None); } catch { /* reported by the loop */ }
        app.Dispose();
        _appConnected = app.CanTellConnection ? false : null;
        Changed();
        Stopped?.Invoke(fatal);
    }

    /// <summary>Application → device. Also follows whether the application has its end open.</summary>
    private void ApplicationLoop(IApplicationSide app, SerialPassSettings s, CancellationToken ct)
    {
        var buf = new byte[4096];
        bool dropNoted = false;
        while (!ct.IsCancellationRequested)
        {
            int n = app.Read(buf, 50);
            if (n < 0)
            {
                if (_appConnected != false)
                {
                    _appConnected = false;
                    Note?.Invoke($"The application closed {app.Path} (the device port stays open)");
                    Changed();
                }
                ct.WaitHandle.WaitOne(50); // a closed pty reports the hang-up at once: don't spin
                continue;
            }
            if (app.CanTellConnection && _appConnected != true)
            {
                app.ApplicationOpened(); // raw mode again (macOS) and no stale device bytes
                _appConnected = true;
                Note?.Invoke($"The application opened {app.Path}");
                Changed();
            }
            if (n == 0)
                continue;
            var data = buf[..n];
            lock (_gate)
                Relayed?.Invoke(new PassChunk(Stopwatch.GetTimestamp(), 1, true, data));
            bool sent = false;
            lock (_deviceGate)
            {
                if (_device is { } dev && !_deviceBroken)
                {
                    try
                    {
                        dev.Write(data);
                        sent = true;
                    }
                    catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException)
                    {
                        _deviceBroken = true; // the device thread closes and reopens it
                        Note?.Invoke($"The device port failed while sending: {ex.Message}");
                    }
                }
            }
            if (sent)
                dropNoted = false;
            else
            {
                _wantDevice = true;
                if (!dropNoted)
                    Note?.Invoke($"Request lost: the device port {s.DevicePort} isn't open (as on a dead line)");
                dropNoted = true;
            }
        }
    }

    /// <summary>Device → application; owns the device port (opens it, reopens it after a failure, closes it).</summary>
    private void DeviceLoop(IApplicationSide app, SerialPassSettings s, CancellationToken ct)
    {
        var buf = new byte[4096];
        long nextTry = 0;
        string? lastError = null;
        bool dropNoted = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var dev = Volatile.Read(ref _device);
                if (dev is null)
                {
                    if (!_wantDevice && Stopwatch.GetTimestamp() < nextTry)
                    {
                        ct.WaitHandle.WaitOne(20);
                        continue;
                    }
                    _wantDevice = false;
                    try
                    {
                        dev = _openDevice(s);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
                    {
                        nextTry = Stopwatch.GetTimestamp() + Stopwatch.Frequency * ReopenMs / 1000;
                        if (ex.Message != lastError)
                        {
                            lastError = ex.Message;
                            _deviceError = ex.Message;
                            Note?.Invoke($"Can't open the device port {s.DevicePort}: {ex.Message} (trying again every {ReopenMs / 1000} s; the application side stays open)");
                            Changed();
                        }
                        continue;
                    }
                    lock (_deviceGate)
                    {
                        _device = dev;
                        _deviceBroken = false;
                    }
                    lastError = _deviceError = null;
                    Note?.Invoke($"Device port {s.Describe()} open");
                    Changed();
                }
                int n;
                try
                {
                    if (_deviceBroken)
                        throw new IOException("it failed while sending");
                    n = dev.Read(buf);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or ObjectDisposedException)
                {
                    DropDevice(ex.Message);
                    nextTry = Stopwatch.GetTimestamp() + Stopwatch.Frequency * ReopenMs / 1000;
                    continue;
                }
                if (n <= 0)
                    continue;
                var data = buf[..n];
                lock (_gate)
                    Relayed?.Invoke(new PassChunk(Stopwatch.GetTimestamp(), 1, false, data));
                if (app.Write(data))
                    dropNoted = false;
                else if (!dropNoted)
                {
                    dropNoted = true;
                    Note?.Invoke("Response lost: the application doesn't have its port open");
                }
            }
        }
        finally
        {
            if (Volatile.Read(ref _device) is not null)
            {
                IPassDevice? d;
                lock (_deviceGate)
                {
                    d = _device;
                    _device = null;
                }
                d?.Dispose();
                Note?.Invoke($"Device port {s.DevicePort} closed");
            }
        }
    }

    private void DropDevice(string why)
    {
        IPassDevice? d;
        lock (_deviceGate)
        {
            d = _device;
            _device = null;
            _deviceBroken = false;
        }
        _deviceError = why;
        Note?.Invoke($"The device port failed: {why} (reopening; the application side stays open)");
        Changed();
        try { d?.Dispose(); } catch { /* already gone (unplugged) */ }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
