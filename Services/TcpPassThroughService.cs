using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Gekpull.Services;

/// <summary>Where the pass-through listens and where it forwards to (spec 14 CAP-4).</summary>
public sealed record PassThroughSettings(string BindAddress, int ListenPort, string TargetHost, int TargetPort)
{
    public string Describe() => $"{BindAddress}:{ListenPort} → {TargetHost}:{TargetPort}";
}

/// <summary>Bytes that went through, with their side: from the application (requests) or from the device.</summary>
public sealed record PassChunk(long Ticks, int Client, bool FromApplication, byte[] Data);

/// <summary>
/// A transparent TCP relay for Modbus TCP, RTU over TCP and serial-to-Ethernet gateways (spec 14 CAP-4): the
/// application connects here instead of to the device, and every byte is forwarded unchanged and reported.
/// Each application connection gets its own device connection. When the application drops, its device connection is
/// kept for the next application connection (MON-4: one side going away doesn't close the other); when the device
/// drops, the application stays connected and the device is dialled again on its next request.
/// Gekpull never adds bytes of its own: it only relays.
/// </summary>
public sealed class TcpPassThroughService : IAsyncDisposable
{
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private TcpListener? _listener;
    private readonly ConcurrentBag<TcpClient> _idleDevices = [];
    private int _clients, _nextClient;
    private int _devices;

    public bool IsRunning => _loop is { IsCompleted: false };

    /// <summary>Bytes relayed (on a relay task).</summary>
    public event Action<PassChunk>? Relayed;
    /// <summary>Something worth a line in the log: connections opening and closing, errors (on a relay task).</summary>
    public event Action<string>? Note;
    /// <summary>Connected application and device counts changed (on a relay task).</summary>
    public event Action<int, int>? ConnectionsChanged;
    /// <summary>Listening started.</summary>
    public event Action? Listening;
    /// <summary>Stopped: null, or the error that stopped it.</summary>
    public event Action<Exception?>? Stopped;

    public void Start(PassThroughSettings s)
    {
        if (IsRunning)
            throw new InvalidOperationException("The pass-through is already running.");
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _listener = new TcpListener(IPAddress.Parse(s.BindAddress), s.ListenPort);
        _listener.Start(); // throws here (port in use) so the caller sees it at once
        _loop = Task.Run(() => AcceptAsync(_listener, s, ct), CancellationToken.None);
        Listening?.Invoke();
    }

    public async Task StopAsync()
    {
        if (_cts is null || _loop is null)
            return;
        _cts.Cancel();
        try { _listener?.Stop(); } catch { /* already stopped */ }
        await _loop.ConfigureAwait(false);
    }

    private async Task AcceptAsync(TcpListener listener, PassThroughSettings s, CancellationToken ct)
    {
        Exception? fatal = null;
        var sessions = new System.Collections.Generic.List<Task>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var app = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                app.NoDelay = true;
                int id = Interlocked.Increment(ref _nextClient);
                sessions.Add(Task.Run(() => SessionAsync(app, id, s, ct), CancellationToken.None));
                sessions.RemoveAll(t => t.IsCompleted);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is SocketException or ObjectDisposedException) { }
        catch (Exception ex)
        {
            fatal = ex;
        }
        try { listener.Stop(); } catch { }
        try { await Task.WhenAll(sessions).ConfigureAwait(false); } catch { }
        while (_idleDevices.TryTake(out var d))
        {
            d.Dispose();
            Interlocked.Decrement(ref _devices);
        }
        ConnectionsChanged?.Invoke(0, 0);
        Stopped?.Invoke(fatal);
    }

    private void Changed() => ConnectionsChanged?.Invoke(Volatile.Read(ref _clients), Volatile.Read(ref _devices));

    /// <summary>One application connection: relays both ways until it closes or the relay stops.</summary>
    private async Task SessionAsync(TcpClient app, int id, PassThroughSettings s, CancellationToken ct)
    {
        Interlocked.Increment(ref _clients);
        Note?.Invoke($"Application #{id} connected from {app.Client.RemoteEndPoint}");
        Changed();
        TcpClient? device = null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var reg = stop.Token.Register(() => { try { app.Close(); } catch { } });
        try
        {
            var appStream = app.GetStream();
            var buf = new byte[4096];
            Task? fromDevice = null;
            while (!stop.Token.IsCancellationRequested)
            {
                int n = await appStream.ReadAsync(buf, stop.Token).ConfigureAwait(false);
                if (n == 0)
                    break; // the application closed
                var data = buf[..n];
                Relayed?.Invoke(new PassChunk(Stopwatch.GetTimestamp(), id, true, data));
                if (device is null || !device.Connected || fromDevice is { IsCompleted: true })
                {
                    if (device is not null)
                        DropDevice(ref device, id, "lost");
                    device = await DeviceAsync(s, id, stop.Token).ConfigureAwait(false);
                    if (device is null)
                        continue; // couldn't reach it: the request is lost, as it would be on a dead link
                    var dev = device;
                    fromDevice = Task.Run(() => PumpDeviceAsync(dev, appStream, id, stop.Token), CancellationToken.None);
                }
                try
                {
                    await device.GetStream().WriteAsync(data, stop.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
                {
                    Note?.Invoke($"Device link of #{id} failed while sending: {ex.Message}");
                    DropDevice(ref device, id, "failed");
                }
            }
            // the application left: keep its device connection for the next one (MON-4)
            if (device is { Connected: true } && !ct.IsCancellationRequested)
            {
                stop.Cancel(); // ends the device pump for this application
                if (fromDevice is not null)
                    await fromDevice.ConfigureAwait(false);
                if (device.Connected)
                {
                    _idleDevices.Add(device);
                    device = null;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException) { }
        finally
        {
            if (device is not null)
                DropDevice(ref device, id, "closed");
            app.Dispose();
            Interlocked.Decrement(ref _clients);
            Note?.Invoke($"Application #{id} disconnected");
            Changed();
        }
    }

    private void DropDevice(ref TcpClient? device, int id, string why)
    {
        device?.Dispose();
        device = null;
        Interlocked.Decrement(ref _devices);
        Note?.Invoke($"Device connection of #{id} {why}");
        Changed();
    }

    /// <summary>An idle device connection left by an earlier application, or a new one.</summary>
    private async Task<TcpClient?> DeviceAsync(PassThroughSettings s, int id, CancellationToken ct)
    {
        while (_idleDevices.TryTake(out var idle))
        {
            if (idle.Connected && !(idle.Client.Poll(0, SelectMode.SelectRead) && idle.Client.Available == 0))
            {
                Note?.Invoke($"Application #{id} uses the open device connection");
                return idle;
            }
            idle.Dispose();
            Interlocked.Decrement(ref _devices);
        }
        var c = new TcpClient { NoDelay = true };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(3000);
        try
        {
            await c.ConnectAsync(s.TargetHost, s.TargetPort, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            c.Dispose();
            Note?.Invoke($"Can't reach the device {s.TargetHost}:{s.TargetPort} for #{id}: {(ex is OperationCanceledException ? "timed out" : ex.Message)}");
            return null;
        }
        Interlocked.Increment(ref _devices);
        Note?.Invoke($"Device connection for #{id} open ({s.TargetHost}:{s.TargetPort})");
        Changed();
        return c;
    }

    /// <summary>Device → application, until the device closes or this application's session ends.</summary>
    private async Task PumpDeviceAsync(TcpClient device, NetworkStream app, int id, CancellationToken ct)
    {
        var buf = new byte[4096];
        var stream = device.GetStream();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var read = stream.ReadAsync(buf, ct).AsTask();
                int n = await read.ConfigureAwait(false);
                if (n == 0)
                {
                    Note?.Invoke($"The device closed the connection of #{id}");
                    device.Close();
                    return;
                }
                var data = buf[..n];
                Relayed?.Invoke(new PassChunk(Stopwatch.GetTimestamp(), id, false, data));
                await app.WriteAsync(data, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}

/// <summary>
/// Splits one side of a relayed TCP stream into frames: Modbus TCP by the MBAP length field, RTU over TCP with
/// <see cref="BusFrameSplitter"/>. The side gives the direction for certain (application = request).
/// </summary>
public sealed class PassFrameSplitter
{
    private readonly Gekpull.Models.FrameProtocol _framing;
    private readonly bool _fromApplication;
    private readonly BusFrameSplitter? _rtu;
    private readonly System.Collections.Generic.List<byte> _buf = [];
    private long _firstTicks, _lastTicks;

    public PassFrameSplitter(Gekpull.Models.FrameProtocol framing, bool fromApplication)
    {
        _framing = framing;
        _fromApplication = fromApplication;
        if (framing != Gekpull.Models.FrameProtocol.Tcp)
            _rtu = new BusFrameSplitter(framing, Stopwatch.Frequency / 20); // 50 ms ends a frame of unknown length
    }

    private BusDirection Side => _fromApplication ? BusDirection.Request : BusDirection.Response;

    public System.Collections.Generic.List<BusFrame> Add(byte[] data, long ticks)
    {
        if (_rtu is not null)
            return [.. _rtu.Add(data, ticks).ConvertAll(f => f.Kind == BusFrameKind.Garbage ? f : f with { Direction = Side, ResponseMs = null, AnsweredRequest = null })];
        var output = new System.Collections.Generic.List<BusFrame>();
        if (_buf.Count == 0)
            _firstTicks = ticks;
        _buf.AddRange(data);
        _lastTicks = ticks;
        while (_buf.Count >= 6)
        {
            int len = 6 + (_buf[4] << 8 | _buf[5]);
            bool plausible = _buf[2] == 0 && _buf[3] == 0 && len is >= 8 and <= 260;
            if (!plausible)
            {
                // not MBAP (wrong framing chosen, or garbage): show what is buffered as such and start over
                output.Add(new BusFrame(_firstTicks, _lastTicks, [.. _buf], BusFrameKind.Garbage, BusDirection.Unknown));
                _buf.Clear();
                break;
            }
            if (_buf.Count < len)
                break;
            var frame = _buf.GetRange(0, len).ToArray();
            _buf.RemoveRange(0, len);
            output.Add(new BusFrame(_firstTicks, ticks, frame, BusFrameKind.Frame, Side) { Slave = frame[6], Function = frame[7] });
            _firstTicks = ticks;
        }
        return output;
    }

    public System.Collections.Generic.List<BusFrame> Idle(long nowTicks) =>
        _rtu is not null
            ? [.. _rtu.Idle(nowTicks).ConvertAll(f => f.Kind == BusFrameKind.Garbage ? f : f with { Direction = Side, ResponseMs = null, AnsweredRequest = null })]
            : [];

    /// <summary>The end of the stream: whatever is left becomes frames (RTU) or, a cut-off MBAP frame, garbage.</summary>
    public System.Collections.Generic.List<BusFrame> Flush()
    {
        if (_rtu is not null)
            return [.. _rtu.Flush().ConvertAll(f => f.Kind == BusFrameKind.Garbage ? f : f with { Direction = Side, ResponseMs = null, AnsweredRequest = null })];
        if (_buf.Count == 0)
            return [];
        var rest = new BusFrame(_firstTicks, _lastTicks, [.. _buf], BusFrameKind.Garbage, BusDirection.Unknown);
        _buf.Clear();
        return [rest];
    }
}
