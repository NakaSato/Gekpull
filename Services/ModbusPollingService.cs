using System;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Gekpull.Models;
using NModbus;

namespace Gekpull.Services;

/// <summary>
/// Polls a Modbus slave in a background loop (Task.Run + PeriodicTimer), so port and socket I/O never blocks
/// the UI thread. The transport (RTU/ASCII serial, Modbus TCP, RTU over TCP/UDP) lives in <see cref="ModbusConnection"/>.
/// Between poll cycles the loop also serves raw requests queued with <see cref="SendRawAsync"/> (packet builder),
/// so all I/O on the connection stays on the polling thread.
/// Events are raised on the background thread: subscribers must marshal to the UI
/// themselves (Dispatcher.UIThread.Post).
/// </summary>
public sealed class ModbusPollingService : IAsyncDisposable
{
    private sealed record RawRequest(byte[] Wire, int TimeoutMs, TaskCompletionSource<RawExchangeResult> Done);

    private CancellationTokenSource? _cts;
    private Task? _loop;
    private volatile Channel<RawRequest>? _raw;
    private volatile PollSettings? _active;

    /// <summary>Raised by Start(), on the caller's (UI) thread, before the first read.</summary>
    public event EventHandler<PollSettings>? Started;

    /// <summary>Raised after each successful read. Raised on a background thread.</summary>
    public event EventHandler<PollResult>? DataReceived;

    /// <summary>Raised when a read fails (timeout, CRC, slave exception). Polling continues.</summary>
    public event EventHandler<Exception>? PollFailed;

    /// <summary>Raw Tx/Rx frames and connection messages. Raised on the background thread.</summary>
    public event EventHandler<TrafficEntry>? Traffic;

    /// <summary>Raised once when the loop ends: stopped, or a fatal error such as the port failing to open.</summary>
    public event EventHandler<Exception?>? Stopped;

    public bool IsRunning => _loop is { IsCompleted: false };

    /// <summary>Settings of the running session, or null when stopped.</summary>
    public PollSettings? ActiveSettings => _active;

    public void Start(PollSettings settings)
    {
        if (IsRunning)
            throw new InvalidOperationException("Polling is already running.");

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _active = settings;
        _raw = Channel.CreateUnbounded<RawRequest>(new UnboundedChannelOptions { SingleReader = true });
        Started?.Invoke(this, settings);
        _loop = Task.Run(() => RunAsync(settings, token), token);
    }

    public async Task StopAsync()
    {
        if (_cts is null || _loop is null)
            return;

        _cts.Cancel();
        try
        {
            // NModbus reads take no CancellationToken, so stopping can wait
            // for up to one TimeoutMs while an in-flight read finishes.
            await _loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            _loop = null;
        }
    }

    /// <summary>
    /// Queues raw wire bytes (sent exactly as given) to the running connection. The polling loop sends them between
    /// poll cycles and completes the task with the response or an error. Tx/Rx and timeouts also appear in Traffic.
    /// Any thread.
    /// </summary>
    public Task<RawExchangeResult> SendRawAsync(byte[] wire, int timeoutMs = 1000)
    {
        var tcs = new TaskCompletionSource<RawExchangeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_raw is not { } channel || !IsRunning || !channel.Writer.TryWrite(new RawRequest(wire, Math.Clamp(timeoutMs, 10, 60_000), tcs)))
            tcs.SetResult(new RawExchangeResult(wire, null, TimeSpan.Zero, "Not connected: start polling first."));
        return tcs.Task;
    }

    private async Task RunAsync(PollSettings s, CancellationToken ct)
    {
        Exception? fatal = null;
        ModbusConnection? conn = null;
        var raw = _raw!;
        try
        {
            conn = await ModbusConnection.OpenAsync(s.Connection, s.TimeoutMs, Emit, ct).ConfigureAwait(false);
            Log(TrafficKind.Info, $"Opened {s.Connection.Describe()}, slave {s.SlaveId}, FC{(byte)s.Function:D2} @{s.StartAddress} x{s.Count}");

            using var timer = new PeriodicTimer(s.Interval);
            Task<bool>? tick = null;
            Task<bool>? request = null;
            conn = await PollOnceAsync(conn, s, ct).ConfigureAwait(false);
            while (true)
            {
                conn = ServeRawRequests(conn, raw.Reader);

                // Wait for the next tick or a queued raw request, whichever comes first. Pending waits are kept
                // across iterations (PeriodicTimer allows only one outstanding wait).
                tick ??= timer.WaitForNextTickAsync(ct).AsTask();
                request ??= raw.Reader.WaitToReadAsync(ct).AsTask();
                var done = await Task.WhenAny(tick, request).ConfigureAwait(false);
                if (done == tick)
                {
                    if (!await tick.ConfigureAwait(false))
                        break;
                    tick = null;
                    // If a read takes longer than Interval, PeriodicTimer skips the missed ticks instead of piling them up.
                    conn = await PollOnceAsync(conn, s, ct).ConfigureAwait(false);
                }
                else
                {
                    await request.ConfigureAwait(false);
                    request = null;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            fatal = ex; // e.g. port missing or already in use, host unreachable
            Log(TrafficKind.Error, ex.Message);
        }
        finally
        {
            _raw = null;
            _active = null;
            raw.Writer.TryComplete();
            while (raw.Reader.TryRead(out var r))
                r.Done.TrySetResult(new RawExchangeResult(r.Wire, null, TimeSpan.Zero, "Connection closed."));
            conn?.Dispose();
            Log(TrafficKind.Info, "Stopped");
            Stopped?.Invoke(this, fatal);
        }
    }

    /// <summary>One poll. Returns the connection to use next (reopened after a lost TCP connection, or null while it is down).</summary>
    private async Task<ModbusConnection?> PollOnceAsync(ModbusConnection? conn, PollSettings s, CancellationToken ct)
    {
        conn = await EnsureConnectedAsync(conn, s, ct).ConfigureAwait(false);
        if (conn is null)
            return null;
        try
        {
            ushort[] values = await conn.ReadAsync(s.Function, s.SlaveId, s.StartAddress, s.Count).ConfigureAwait(false);
            conn.Flush();
            DataReceived?.Invoke(this, new PollResult(DateTime.Now, s.StartAddress, values));
        }
        catch (Exception ex) when (IsCommError(ex))
        {
            conn.Flush(); // log partial/garbled responses before the error line
            Log(TrafficKind.Error, ex is TimeoutException ? "Timeout: no (complete) response" : ex.Message);
            conn.DiscardInBuffer(); // late bytes would spoil the next request
            PollFailed?.Invoke(this, ex);
        }
        return conn;
    }

    private async Task<ModbusConnection?> EnsureConnectedAsync(ModbusConnection? conn, PollSettings s, CancellationToken ct)
    {
        if (conn is { IsBroken: false })
            return conn;
        if (conn is not null)
        {
            conn.Dispose();
            Log(TrafficKind.Error, "Connection lost, reconnecting on each poll");
        }
        try
        {
            var reopened = await ModbusConnection.OpenAsync(s.Connection, s.TimeoutMs, Emit, ct).ConfigureAwait(false);
            Log(TrafficKind.Info, $"Reconnected {s.Connection.Describe()}");
            return reopened;
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or TimeoutException)
        {
            Log(TrafficKind.Error, $"Reconnect failed: {ex.Message}");
            PollFailed?.Invoke(this, ex);
            return null;
        }
    }

    private ModbusConnection? ServeRawRequests(ModbusConnection? conn, ChannelReader<RawRequest> reader)
    {
        while (reader.TryRead(out var r))
        {
            if (conn is null or { IsBroken: true })
            {
                r.Done.TrySetResult(new RawExchangeResult(r.Wire, null, TimeSpan.Zero, "Connection is down."));
                continue;
            }
            try
            {
                Log(TrafficKind.Info, $"Send Packet: {r.Wire.Length} bytes");
                r.Done.TrySetResult(conn.ExchangeRaw(r.Wire, r.TimeoutMs));
            }
            catch (Exception ex) when (IsCommError(ex))
            {
                conn.Flush();
                Log(TrafficKind.Error, $"Send Packet: {ex.Message}");
                r.Done.TrySetResult(new RawExchangeResult(r.Wire, null, TimeSpan.Zero, ex.Message));
            }
        }
        return conn;
    }

    private static bool IsCommError(Exception ex) =>
        ex is TimeoutException or IOException or SlaveException or InvalidOperationException or FormatException
            or NotImplementedException or System.Net.Sockets.SocketException;

    private void Emit(TrafficEntry e) => Traffic?.Invoke(this, e);

    private void Log(TrafficKind kind, string message) =>
        Traffic?.Invoke(this, new TrafficEntry(DateTime.Now, kind, Message: message));

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
