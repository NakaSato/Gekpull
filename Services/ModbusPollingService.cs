using System.Diagnostics;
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
    /// <summary>Work queued for the loop between polls.</summary>
    private abstract record LoopRequest
    {
        public abstract void Fail(string error);
    }

    private sealed record RawRequest(byte[] Wire, int TimeoutMs, TaskCompletionSource<RawExchangeResult> Done) : LoopRequest
    {
        public override void Fail(string error) => Done.TrySetResult(new RawExchangeResult(Wire, null, TimeSpan.Zero, error));
    }

    private sealed record ProbeJob(byte SlaveId, PollFunction Function, ushort Address, int TimeoutMs, TaskCompletionSource<ProbeResult?> Done) : LoopRequest
    {
        public override void Fail(string error) => Done.TrySetResult(null);
    }

    private sealed record ReadJob(byte SlaveId, PollFunction Function, ushort Address, ushort Count, TaskCompletionSource<ushort[]> Done) : LoopRequest
    {
        public override void Fail(string error) => Done.TrySetException(new IOException(error));
    }

    private sealed record PduJob(byte SlaveId, byte[] Pdu, bool ChangesDevice, bool NoResponse, TaskCompletionSource<PduExchangeResult> Done) : LoopRequest
    {
        public override void Fail(string message) => Done.TrySetResult(new PduExchangeResult(null, TimeSpan.Zero, message));
    }

    private sealed record WriteJob(WriteRequest Request, TaskCompletionSource<string?> Done) : LoopRequest
    {
        public override void Fail(string error) => Done.TrySetResult(error);
    }

    private readonly SemaphoreSlim _wake = new(0);
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private volatile Channel<LoopRequest>? _raw;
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

    /// <summary>
    /// Raised when a device write finished or was refused: FC05/06/15/16, writing PDUs (FC21/22/23, state-changing
    /// FC08) and raw Send Packet frames. Any thread. Feeds the write audit log.
    /// </summary>
    public event EventHandler<WriteAttempt>? WriteAttempted;

    /// <summary>
    /// <paramref name="task"/>, completing only after <see cref="WriteAttempted"/> was raised for it, so whoever awaits
    /// a write finds it already logged (and log lines keep the order of the writes).
    /// </summary>
    private async Task<T> Audited<T>(Task<T> task, string origin, byte? slave, string function, string request,
        Func<T, (bool Ok, string Result)> outcome)
    {
        string endpoint = _settings.Describe();
        var r = await task.ConfigureAwait(false);
        if (WriteAttempted is { } handler)
        {
            var (ok, result) = outcome(r);
            handler(this, new WriteAttempt(DateTimeOffset.Now, endpoint, origin, slave, function, request, result, ok));
        }
        return r;
    }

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

    private int _timeoutMs = 1000;
    private ConnectionSettings _settings = new(ConnectionKind.Tcp);
    private long _lastIoEnd; // Stopwatch timestamp of the end of the last transaction (inter-frame delay)

    /// <summary>Turnaround after a broadcast before the next request (serial spec: 100-200 ms).</summary>
    public const int BroadcastTurnaroundMs = 100;

    /// <summary>
    /// When set, every device write is refused before it is queued: FC05/06/15/16, FC22/23, FC21, state-changing
    /// FC08 and raw Send Packet frames. Reads and polls go on. Any thread; may change while connected.
    /// </summary>
    public bool IsReadOnly { get; set; }

    public const string ReadOnlyError = "This connection is read-only: writes are blocked (Connection settings).";

    public void Start(ConnectionSettings settings, int timeoutMs)
    {
        _timeoutMs = timeoutMs;
        _settings = settings;
        if (IsRunning)
            throw new InvalidOperationException("The connection is already open.");

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _active = settings;
        _raw = Channel.CreateUnbounded<LoopRequest>(new UnboundedChannelOptions { SingleReader = true });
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
    public Task<RawExchangeResult> SendRawAsync(byte[] wire, int timeoutMs = 1000, string origin = "Send Packet")
    {
        var tcs = new TaskCompletionSource<RawExchangeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (IsReadOnly)
            tcs.SetResult(new RawExchangeResult(wire, null, TimeSpan.Zero, ReadOnlyError));
        else if (_raw is not { } channel || !IsRunning || !channel.Writer.TryWrite(new RawRequest(wire, Math.Clamp(timeoutMs, 10, 60_000), tcs)))
            tcs.SetResult(new RawExchangeResult(wire, null, TimeSpan.Zero, "Not connected: connect first."));
        else
            Wake();
        return Audited(tcs.Task, origin, null, "raw frame", WriteAuditLog.Hex(wire), r =>
            (r.Ok, r.Error ?? (r.Response is { Length: > 0 } resp ? $"OK (response {WriteAuditLog.Hex(resp, 32)})" : "no response")));
    }

    /// <summary>
    /// Queues a write (FC05/06/15/16) to the open connection; the loop runs it before the next poll and then
    /// re-reads every poll at once so the tables show the result. Completes with null on success, else the error
    /// (timeout, slave exception, not connected). Any thread.
    /// </summary>
    public Task<string?> WriteAsync(WriteRequest w, string origin = "")
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (IsReadOnly)
            tcs.SetResult(ReadOnlyError);
        else if (_raw is not { } channel || !IsRunning || !channel.Writer.TryWrite(new WriteJob(w, tcs)))
            tcs.SetResult("Not connected: connect first.");
        else
            Wake();
        return Audited(tcs.Task, origin, w.SlaveId, $"FC{w.FunctionCode:D2}", WriteAuditLog.DescribeValues(w.Coils, w.Address, w.Values),
            error => (error is null, error ?? (_settings.IsBroadcast(w.SlaveId) ? "OK (broadcast, no response)" : "OK")));
    }

    /// <summary>
    /// Queues one request PDU (FC08, FC11, FC17, FC22, FC23, FC43…) and completes with the response PDU or an
    /// error. <paramref name="changesDevice"/> marks writes (FC22/23, state-changing FC08): afterwards every poll is
    /// re-read. <paramref name="noResponse"/>: the request gets no answer by design (FC08/04). Any thread.
    /// </summary>
    public Task<PduExchangeResult> ExchangePduAsync(byte slaveId, byte[] pdu, bool changesDevice, bool noResponse = false, string origin = "")
    {
        var tcs = new TaskCompletionSource<PduExchangeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (changesDevice && IsReadOnly)
            tcs.SetResult(new PduExchangeResult(null, TimeSpan.Zero, ReadOnlyError));
        else if (_settings.IsBroadcast(slaveId) && !changesDevice)
            tcs.SetResult(new PduExchangeResult(null, TimeSpan.Zero, BroadcastReadError));
        else if (_raw is not { } channel || !IsRunning || !channel.Writer.TryWrite(new PduJob(slaveId, pdu, changesDevice, noResponse, tcs)))
            tcs.SetResult(new PduExchangeResult(null, TimeSpan.Zero, "Not connected: connect first."));
        else
            Wake();
        return !changesDevice || pdu.Length == 0 ? tcs.Task
            : Audited(tcs.Task, origin, slaveId, $"FC{pdu[0]:D2}", WriteAuditLog.Hex(pdu), r =>
                (r.Error is null, r.Error ?? (r.Response is null ? "OK (no response expected)" : "OK")));
    }

    public const string BroadcastReadError = "Slave 0 is the broadcast address on a serial line: reads get no response.";

    /// <summary>
    /// Queues a one-off read (scripts). Completes with the values, or fails with an IOException carrying a one-line
    /// error (timeout, slave exception, not connected). Any thread.
    /// </summary>
    public Task<ushort[]> ReadOnceAsync(byte slaveId, PollFunction function, ushort address, ushort count)
    {
        var tcs = new TaskCompletionSource<ushort[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_settings.IsBroadcast(slaveId))
            tcs.SetException(new IOException(BroadcastReadError));
        else if (_raw is not { } channel || !IsRunning || !channel.Writer.TryWrite(new ReadJob(slaveId, function, address, count, tcs)))
            tcs.SetException(new IOException("Not connected: connect first."));
        else
            Wake();
        return tcs.Task;
    }

    /// <summary>
    /// Queues one bus-scan probe (a single read with a short timeout). Completes with null when the connection
    /// is closed or down. Polls keep running between probes. Any thread.
    /// </summary>
    public Task<ProbeResult?> ProbeAsync(byte slaveId, PollFunction function, ushort address, int timeoutMs)
    {
        var tcs = new TaskCompletionSource<ProbeResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_raw is not { } channel || !IsRunning
            || !channel.Writer.TryWrite(new ProbeJob(slaveId, function, address, Math.Clamp(timeoutMs, 20, 5000), tcs)))
            tcs.SetResult(null);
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
                // queued work (Send Packet, writes, scans, scripts) reconnects a dropped connection too:
                // while scanning there are no polls to do it
                if (raw.Reader.TryPeek(out _) && conn is null or { IsBroken: true })
                    conn = await EnsureConnectedAsync(conn, null, s, timeoutMs, ct).ConfigureAwait(false);
                if (await ServeRequestsAsync(conn, raw.Reader).ConfigureAwait(false))
                    next.Clear(); // something was written: re-read every poll now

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
                r.Fail("Connection closed.");
            conn?.Dispose();
            Log(TrafficKind.Info, "Closed");
            Stopped?.Invoke(this, fatal);
        }
    }

    /// <summary>One read. Returns the connection to use next (reopened after a lost TCP connection, or null while it is down).</summary>
    private async Task<ModbusConnection?> PollOnceAsync(ModbusConnection? conn, PollRequest p, ConnectionSettings s, int timeoutMs, CancellationToken ct)
    {
        conn = await EnsureConnectedAsync(conn, p.Id, s, timeoutMs, ct).ConfigureAwait(false);
        if (conn is null)
            return null;
        if (s.IsBroadcast(p.SlaveId))
        {
            PollFailed?.Invoke(this, new PollFailure(p.Id, new InvalidOperationException(BroadcastReadError)));
            return conn;
        }
        await GapAsync(ct).ConfigureAwait(false);
        long started = Stopwatch.GetTimestamp();
        try
        {
            ushort[] values = await conn.ReadAsync(p.Function, p.SlaveId, p.StartAddress, p.Count).ConfigureAwait(false);
            var elapsed = Stopwatch.GetElapsedTime(started);
            conn.Flush();
            DataReceived?.Invoke(this, new PollResult(p.Id, DateTime.Now, p.StartAddress, values, elapsed));
        }
        catch (Exception ex) when (IsCommError(ex))
        {
            conn.Flush(); // log partial/garbled responses before the error line
            Log(TrafficKind.Error, ex is TimeoutException ? $"Timeout: no (complete) response ({p.Describe()})" : $"{ModbusFrameDecoder.ErrorText(ex)} ({p.Describe()})");
            conn.DiscardInBuffer(); // late bytes would spoil the next request
            PollFailed?.Invoke(this, new PollFailure(p.Id, ex));
        }
        finally
        {
            _lastIoEnd = Stopwatch.GetTimestamp();
        }
        return conn;
    }

    /// <summary>Waits until the connection's inter-frame delay has passed since the last transaction ended.</summary>
    private async Task GapAsync(CancellationToken ct)
    {
        int gap = _settings.InterFrameDelayMs;
        if (gap <= 0 || _lastIoEnd == 0)
            return;
        var wait = TimeSpan.FromMilliseconds(gap) - Stopwatch.GetElapsedTime(_lastIoEnd);
        if (wait > TimeSpan.Zero)
            await Task.Delay(wait, ct).ConfigureAwait(false);
    }

    /// <summary>Returns <paramref name="conn"/> if it is usable, else tries to reopen it (null when that fails).</summary>
    private async Task<ModbusConnection?> EnsureConnectedAsync(ModbusConnection? conn, Guid? pollId, ConnectionSettings s, int timeoutMs, CancellationToken ct)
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
            PollFailed?.Invoke(this, new PollFailure(pollId, ex));
            return null;
        }
    }

    /// <summary>Serves queued raw packets and writes. Returns true when a write succeeded.</summary>
    private async Task<bool> ServeRequestsAsync(ModbusConnection? conn, ChannelReader<LoopRequest> reader)
    {
        bool wrote = false;
        while (reader.TryRead(out var request))
        {
            if (conn is null or { IsBroken: true })
            {
                request.Fail("Connection is down.");
                continue;
            }
            try
            {
                await GapAsync(_cts?.Token ?? CancellationToken.None).ConfigureAwait(false);
                wrote |= await ServeOneAsync(conn, request).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsCommError(ex) || ex is ObjectDisposedException)
            {
                // never leave a caller waiting: whatever went wrong, the request completes
                conn.Flush();
                Log(TrafficKind.Error, ModbusFrameDecoder.ErrorText(ex));
                conn.DiscardInBuffer();
                request.Fail(ModbusFrameDecoder.ErrorText(ex));
            }
            finally
            {
                _lastIoEnd = Stopwatch.GetTimestamp();
            }
        }
        return wrote;
    }

    /// <summary>Serves one queued request. Returns true when it was a successful write.</summary>
    private async Task<bool> ServeOneAsync(ModbusConnection conn, LoopRequest request)
    {
        bool wrote = false;
        switch (request)
        {
            case RawRequest r:
                try
                {
                    Log(TrafficKind.Info, $"Send Packet: {r.Wire.Length} bytes");
                    r.Done.TrySetResult(conn.ExchangeRaw(r.Wire, r.TimeoutMs));
                }
                catch (Exception ex) when (IsCommError(ex))
                {
                    conn.Flush();
                    Log(TrafficKind.Error, $"Send Packet: {ex.Message}");
                    r.Fail(ex.Message);
                }
                break;

            case ProbeJob p:
                var result = await conn.ProbeAsync(p.SlaveId, p.Function, p.Address, p.TimeoutMs).ConfigureAwait(false);
                if (result.Outcome is ProbeOutcome.Timeout or ProbeOutcome.Garbled)
                    conn.DiscardInBuffer(); // a late reply would spoil the next probe
                p.Done.TrySetResult(result);
                break;

            case ReadJob rd:
                try
                {
                    var values = await conn.ReadAsync(rd.Function, rd.SlaveId, rd.Address, rd.Count).ConfigureAwait(false);
                    conn.Flush();
                    rd.Done.TrySetResult(values);
                }
                catch (Exception ex) when (IsCommError(ex))
                {
                    conn.Flush();
                    conn.DiscardInBuffer();
                    rd.Fail(ex is TimeoutException ? "Timeout: no response" : ModbusFrameDecoder.ErrorText(ex));
                }
                break;

            case PduJob j:
                try
                {
                    bool broadcast = _settings.IsBroadcast(j.SlaveId);
                    var res = broadcast
                        ? Broadcast(conn, j.Pdu)
                        : conn.ExchangePdu(j.SlaveId, j.Pdu, _timeoutMs, j.NoResponse);
                    if (!res.Ok)
                        conn.DiscardInBuffer();
                    else if (j.ChangesDevice)
                        wrote = true;
                    j.Done.TrySetResult(res);
                }
                catch (Exception ex) when (IsCommError(ex))
                {
                    conn.Flush();
                    Log(TrafficKind.Error, $"FC{j.Pdu[0]:D2}: {ex.Message}");
                    j.Fail(ex.Message);
                }
                break;

            case WriteJob w:
                try
                {
                    Log(TrafficKind.Info, $"Write {w.Request.Describe()}");
                    if (_settings.IsBroadcast(w.Request.SlaveId))
                    {
                        var r = w.Request;
                        var pdu = ModbusFrameBuilder.BuildPdu(r.FunctionCode, r.Address, (ushort)r.Values.Length, r.Values);
                        var res = Broadcast(conn, pdu);
                        w.Done.TrySetResult(res.Error);
                        wrote = res.Ok;
                        break;
                    }
                    await conn.WriteAsync(w.Request).ConfigureAwait(false);
                    conn.Flush();
                    w.Done.TrySetResult(null);
                    wrote = true;
                }
                catch (Exception ex) when (IsCommError(ex))
                {
                    conn.Flush();
                    var message = ex is TimeoutException ? "Timeout: no response to the write" : ModbusFrameDecoder.ErrorText(ex);
                    Log(TrafficKind.Error, $"Write failed: {message}");
                    conn.DiscardInBuffer();
                    w.Fail(message);
                }
                break;
        }
        return wrote;
    }

    /// <summary>
    /// Sends a write to slave 0 and waits the turnaround (or the inter-frame delay, if longer) instead of a response.
    /// A reply means some device misread the broadcast: reported as an error.
    /// </summary>
    private PduExchangeResult Broadcast(ModbusConnection conn, byte[] pdu)
    {
        Log(TrafficKind.Info, $"Broadcast FC{pdu[0]:D2} to all slaves (no response expected)");
        var res = conn.ExchangePdu(0, pdu, Math.Max(BroadcastTurnaroundMs, _settings.InterFrameDelayMs), noResponse: true);
        if (!res.Ok)
            conn.DiscardInBuffer();
        return res.Ok ? res : res with { Error = $"Broadcast: {res.Error}" };
    }

    private static bool IsCommError(Exception ex) =>
        ex is TimeoutException or IOException or SlaveException or InvalidOperationException or FormatException
            or NotImplementedException or System.Net.Sockets.SocketException;

    private void Emit(TrafficEntry e) => Traffic?.Invoke(this, e);

    private void Log(TrafficKind kind, string message) =>
        Traffic?.Invoke(this, new TrafficEntry(DateTime.Now, kind, Message: message));

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
