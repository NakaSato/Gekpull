using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Gekpull.Models;
using NModbus;

namespace Gekpull.Services;

/// <summary>
/// Runs one master connection in a background loop (Task.Run), so port and socket I/O never blocks the UI thread.
/// The transport (RTU/ASCII serial, Modbus TCP, RTU over TCP/UDP) lives in <see cref="ModbusConnection"/>.
///
/// The loop serves several <see cref="PollRequest"/>s on the same connection, one at a time (RS-485 is
/// half-duplex): each poll has its own interval, and the loop always runs the poll that is most overdue.
/// <see cref="SetPolls"/> may be called at any time, from any thread; changes apply at the next cycle.
/// Between polls the loop also serves raw requests queued with <see cref="SendRawAsync"/> (packet builder),
/// so all I/O on the connection stays on the loop's thread.
///
/// Events are raised on the background thread, except <see cref="Started"/>: subscribers must marshal to the UI
/// themselves (Dispatcher.UIThread.Post).
/// </summary>
public sealed class ModbusPollingService : IAsyncDisposable
{
    private sealed record RawRequest(byte[] Wire, int TimeoutMs, TaskCompletionSource<RawExchangeResult> Done);

    private readonly SemaphoreSlim _wake = new(0);
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private volatile Channel<RawRequest>? _raw;
    private volatile ConnectionSettings? _active;
    private volatile PollRequest[] _polls = [];

    /// <summary>Raised by Start(), on the caller's (UI) thread, before the connection opens.</summary>
    public event EventHandler<ConnectionSettings>? Started;

    /// <summary>Raised after each successful read. Raised on a background thread.</summary>
    public event EventHandler<PollResult>? DataReceived;

    /// <summary>Raised when a read fails (timeout, CRC, slave exception) or a reconnect fails. Polling continues.</summary>
    public event EventHandler<PollFailure>? PollFailed;

    /// <summary>Raw Tx/Rx frames and connection messages. Raised on the background thread.</summary>
    public event EventHandler<TrafficEntry>? Traffic;

    /// <summary>Raised once when the loop ends: stopped, or a fatal error such as the port failing to open.</summary>
    public event EventHandler<Exception?>? Stopped;

    public bool IsRunning => _loop is { IsCompleted: false };

    /// <summary>Settings of the open connection, or null when stopped.</summary>
    public ConnectionSettings? ActiveConnection => _active;

    /// <summary>Replaces the set of polls served by the loop (any thread). Polls keep their schedule by Id.</summary>
    public void SetPolls(IEnumerable<PollRequest> polls)
    {
        _polls = polls.ToArray();
        Wake();
    }

    public void Start(ConnectionSettings settings, int timeoutMs)
    {
        if (IsRunning)
            throw new InvalidOperationException("The connection is already open.");

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _active = settings;
        _raw = Channel.CreateUnbounded<RawRequest>(new UnboundedChannelOptions { SingleReader = true });
        Started?.Invoke(this, settings);
        _loop = Task.Run(() => RunAsync(settings, timeoutMs, token), token);
    }

    public async Task StopAsync()
    {
        if (_cts is null || _loop is null)
            return;

        _cts.Cancel();
        try
        {
            // NModbus reads take no CancellationToken, so stopping can wait
            // for up to one timeout while an in-flight read finishes.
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
    /// Queues raw wire bytes (sent exactly as given) to the open connection. The loop sends them between polls
    /// and completes the task with the response or an error. Tx/Rx and timeouts also appear in Traffic. Any thread.
    /// </summary>
    public Task<RawExchangeResult> SendRawAsync(byte[] wire, int timeoutMs = 1000)
    {
        var tcs = new TaskCompletionSource<RawExchangeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_raw is not { } channel || !IsRunning || !channel.Writer.TryWrite(new RawRequest(wire, Math.Clamp(timeoutMs, 10, 60_000), tcs)))
            tcs.SetResult(new RawExchangeResult(wire, null, TimeSpan.Zero, "Not connected: connect first."));
        else
            Wake();
        return tcs.Task;
    }

    private void Wake()
    {
        if (_wake.CurrentCount == 0)
            _wake.Release();
    }

    private async Task RunAsync(ConnectionSettings s, int timeoutMs, CancellationToken ct)
    {
        Exception? fatal = null;
        ModbusConnection? conn = null;
        var raw = _raw!;
        var next = new Dictionary<Guid, DateTime>(); // when each poll is due (UTC)
        try
        {
            conn = await ModbusConnection.OpenAsync(s, timeoutMs, Emit, ct).ConfigureAwait(false);
            Log(TrafficKind.Info, $"Opened {s.Describe()}");

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                conn = ServeRawRequests(conn, raw.Reader);

                // Pick the poll that is most overdue. New polls are due immediately.
                var polls = _polls;
                var now = DateTime.UtcNow;
                PollRequest? due = null;
                var dueAt = DateTime.MaxValue;
                foreach (var p in polls)
                {
                    if (!next.TryGetValue(p.Id, out var t))
                        next[p.Id] = t = now;
                    if (t < dueAt)
                        (due, dueAt) = (p, t);
                }
                if (next.Count > polls.Length + 16)
                    foreach (var id in next.Keys.Except(polls.Select(p => p.Id)).ToList())
                        next.Remove(id);

                if (due is not null && dueAt <= now)
                {
                    conn = await PollOnceAsync(conn, due, s, timeoutMs, ct).ConfigureAwait(false);
                    // Next slot is one interval later; if we're behind, run again as soon as it's this poll's turn
                    // (missed slots are skipped, not piled up).
                    var after = DateTime.UtcNow;
                    var slot = dueAt + due.Interval;
                    next[due.Id] = slot < after ? after : slot;
                    continue;
                }

                // Sleep until the next poll is due, or until polls change / a raw request arrives.
                var wait = due is null ? Timeout.InfiniteTimeSpan : dueAt - now;
                await _wake.WaitAsync(wait, ct).ConfigureAwait(false);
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
            Log(TrafficKind.Info, "Closed");
            Stopped?.Invoke(this, fatal);
        }
    }

    /// <summary>One read. Returns the connection to use next (reopened after a lost TCP connection, or null while it is down).</summary>
    private async Task<ModbusConnection?> PollOnceAsync(ModbusConnection? conn, PollRequest p, ConnectionSettings s, int timeoutMs, CancellationToken ct)
    {
        conn = await EnsureConnectedAsync(conn, p, s, timeoutMs, ct).ConfigureAwait(false);
        if (conn is null)
            return null;
        try
        {
            ushort[] values = await conn.ReadAsync(p.Function, p.SlaveId, p.StartAddress, p.Count).ConfigureAwait(false);
            conn.Flush();
            DataReceived?.Invoke(this, new PollResult(p.Id, DateTime.Now, p.StartAddress, values));
        }
        catch (Exception ex) when (IsCommError(ex))
        {
            conn.Flush(); // log partial/garbled responses before the error line
            Log(TrafficKind.Error, ex is TimeoutException ? $"Timeout: no (complete) response ({p.Describe()})" : ex.Message);
            conn.DiscardInBuffer(); // late bytes would spoil the next request
            PollFailed?.Invoke(this, new PollFailure(p.Id, ex));
        }
        return conn;
    }

    private async Task<ModbusConnection?> EnsureConnectedAsync(ModbusConnection? conn, PollRequest p, ConnectionSettings s, int timeoutMs, CancellationToken ct)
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
            var reopened = await ModbusConnection.OpenAsync(s, timeoutMs, Emit, ct).ConfigureAwait(false);
            Log(TrafficKind.Info, $"Reconnected {s.Describe()}");
            return reopened;
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or TimeoutException)
        {
            Log(TrafficKind.Error, $"Reconnect failed: {ex.Message}");
            PollFailed?.Invoke(this, new PollFailure(p.Id, ex));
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
