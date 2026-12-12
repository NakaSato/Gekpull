using System;
using System.Collections.Generic;
using System.IO.Ports;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Gekpull.Models;
using Gekpull.Services;
using System.IO;
using System.Runtime.InteropServices;

namespace Gekpull.Simulator;

public enum SimTransport { Tcp, Rtu }

/// <summary>A slave to serve: its unit ID and its data.</summary>
public sealed record SimSlave(byte UnitId, SlaveDataStore Store);

public sealed record SimulatorSettings
{
    public SimTransport Transport { get; init; } = SimTransport.Tcp;
    public string BindAddress { get; init; } = "127.0.0.1";
    public int TcpPort { get; init; } = 1502;
    public string PortName { get; init; } = "";
    public int BaudRate { get; init; } = 9600;
    public Parity Parity { get; init; } = Parity.None;
    public int DataBits { get; init; } = 8;
    public StopBits StopBits { get; init; } = StopBits.One;
    public IReadOnlyList<SimSlave> Slaves { get; init; } = [];

    public string Describe() => Transport == SimTransport.Tcp
        ? $"TCP {BindAddress}:{TcpPort}"
        : $"RTU {PortName} {BaudRate} {DataBits}{Parity.ToString()[0]}{(StopBits == StopBits.OnePointFive ? "1.5" : ((int)StopBits).ToString())}";
}

/// <summary>
/// Serves several simulated slaves over Modbus TCP or serial RTU, on a background task (Task.Run), like
/// <see cref="ModbusPollingService"/>. The slave logic is <see cref="ModbusSlaveEngine"/> (NModbus's slave can't
/// serve FC11/FC17: it rejects PDUs without data); this class only frames requests and responses.
/// Each TCP master gets its own task; they share the thread-safe <see cref="SlaveDataStore"/>s. Events are raised on background threads, except <see cref="Started"/>,
/// which Start() raises on the caller's (UI) thread.
/// </summary>
public sealed class ModbusSimulatorService : IAsyncDisposable
{
    private CancellationTokenSource? _cts;
    private Task? _loop;

    /// <summary>Raised by Start(), on the caller's (UI) thread.</summary>
    public event EventHandler<SimulatorSettings>? Started;

    /// <summary>Raised when the network is bound and serving (TCP listening / serial port open). Background thread.</summary>
    public event EventHandler? Listening;

    /// <summary>Raw frames and messages. For TCP, frames are rebuilt from the request/response (MBAP + PDU). Background thread.</summary>
    public event EventHandler<TrafficEntry>? Traffic;

    /// <summary>Raised once when the network ends: stopped, or a fatal error such as a busy port.</summary>
    public event EventHandler<Exception?>? Stopped;

    public bool IsRunning => _loop is { IsCompleted: false };

    public void Start(SimulatorSettings settings)
    {
        if (IsRunning)
            throw new InvalidOperationException("The simulator is already running.");
        if (settings.Slaves.Count == 0)
            throw new InvalidOperationException("Add at least one slave.");
        if (settings.Slaves.Select(s => s.UnitId).Distinct().Count() != settings.Slaves.Count)
            throw new InvalidOperationException("Unit IDs must be unique.");

        _cts?.Dispose(); // left over if the previous run ended on its own (fatal error)
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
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

    private async Task RunAsync(SimulatorSettings s, CancellationToken ct)
    {
        Exception? fatal = null;
        try
        {
            var slaves = s.Slaves.ToDictionary(x => x.UnitId, x => x.Store);
            if (s.Transport == SimTransport.Tcp)
                await RunTcpAsync(slaves, s, ct).ConfigureAwait(false);
            else
                await Task.Run(() => RunRtu(slaves, s, ct), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // Stopping closes the listener/port under a pending accept or read: that's the normal way out.
        }
        catch (Exception ex)
        {
            fatal = ex; // e.g. port in use, serial port missing
            Log(TrafficKind.Error, ex.Message);
        }
        finally
        {
            Log(TrafficKind.Info, "Simulator stopped");
            Stopped?.Invoke(this, fatal);
        }
    }

    // ---------- Modbus TCP ----------

    private async Task RunTcpAsync(Dictionary<byte, SlaveDataStore> slaves, SimulatorSettings s, CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.Parse(s.BindAddress), s.TcpPort);
        listener.Start(); // bind now so a busy port fails here
        Log(TrafficKind.Info, $"Simulator listening on {s.Describe()}, unit IDs {UnitList(s)}");
        Listening?.Invoke(this, EventArgs.Empty);

        var clients = new List<(TcpClient Client, Task Task)>();
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                client.NoDelay = true;
                lock (clients)
                {
                    clients.RemoveAll(c => c.Task.IsCompleted);
                    clients.Add((client, ServeTcpClientAsync(client, slaves, ct)));
                }
            }
        }
        finally
        {
            Quietly(listener.Stop);
            List<(TcpClient Client, Task Task)> open;
            lock (clients)
                open = [.. clients];
            foreach (var c in open)
                Quietly(c.Client.Dispose); // ends their pending reads
            foreach (var c in open)
                Observe(c.Task);
        }
    }

    /// <summary>One master connection: MBAP header + PDU in, the engine's answer out with the same transaction ID.</summary>
    private async Task ServeTcpClientAsync(TcpClient client, Dictionary<byte, SlaveDataStore> slaves, CancellationToken ct)
    {
        string who = client.Client.RemoteEndPoint?.ToString() ?? "master";
        Log(TrafficKind.Info, $"Master {who} connected");
        try
        {
            var stream = client.GetStream();
            var header = new byte[7];
            while (!ct.IsCancellationRequested)
            {
                if (!await ReadFullyAsync(stream, header, ct).ConfigureAwait(false))
                    break; // closed by the master
                int len = header[4] << 8 | header[5];
                if (header[2] != 0 || header[3] != 0 || len is < 2 or > 254)
                {
                    Traffic?.Invoke(this, new TrafficEntry(DateTime.Now, TrafficKind.Rx, header, Protocol: FrameProtocol.Tcp));
                    Log(TrafficKind.Error, $"Bad MBAP header from {who} (protocol {header[2] << 8 | header[3]}, length {len}); closing");
                    break;
                }
                var adu = new byte[6 + len];
                header.CopyTo(adu, 0);
                if (!await ReadFullyAsync(stream, adu.AsMemory(7), ct).ConfigureAwait(false))
                    break;
                Traffic?.Invoke(this, new TrafficEntry(DateTime.Now, TrafficKind.Rx, adu, Protocol: FrameProtocol.Tcp));

                var response = ModbusSlaveEngine.Dispatch(slaves, adu[6], adu[7..]);
                if (response is null)
                    continue;
                var reply = ModbusFrameBuilder.Frame(FrameProtocol.Tcp, adu[6], response, (ushort)(adu[0] << 8 | adu[1]));
                await stream.WriteAsync(reply, ct).ConfigureAwait(false);
                Traffic?.Invoke(this, new TrafficEntry(DateTime.Now, TrafficKind.Tx, reply, Protocol: FrameProtocol.Tcp));
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
        }
        finally
        {
            client.Dispose();
            if (!ct.IsCancellationRequested)
                Log(TrafficKind.Info, $"Master {who} disconnected");
        }
    }

    private static async Task<bool> ReadFullyAsync(NetworkStream s, Memory<byte> buffer, CancellationToken ct)
    {
        int got = 0;
        while (got < buffer.Length)
        {
            int n = await s.ReadAsync(buffer[got..], ct).ConfigureAwait(false);
            if (n == 0)
                return false;
            got += n;
        }
        return true;
    }

    // ---------- Modbus RTU (serial) ----------

    /// <summary>
    /// Reads requests off the serial line on this (background) thread. A frame ends when its function code says it
    /// is complete, or when the line goes quiet (unknown functions, garbage). Frames with a bad CRC count as
    /// communication errors and get no answer, as on a real bus.
    /// </summary>
    private void RunRtu(Dictionary<byte, SlaveDataStore> slaves, SimulatorSettings s, CancellationToken ct)
    {
        using var port = new SerialPort(s.PortName, s.BaudRate, s.Parity, s.DataBits, s.StopBits)
        {
            ReadTimeout = SilenceMs(s.BaudRate),
            WriteTimeout = 1000,
        };
        port.Open();
        // No ct.Register(port.Close): closing a SerialPort from another thread while Read is pending can block
        // (macOS), and Cancel() would block with it. The short ReadTimeout lets this loop see the token instead.
        Log(TrafficKind.Info, $"Simulator serving {s.Describe()}, unit IDs {UnitList(s)}");
        Listening?.Invoke(this, EventArgs.Empty);

        var rx = new List<byte>();
        var buf = new byte[512];
        while (!ct.IsCancellationRequested)
        {
            int n;
            try
            {
                n = port.Read(buf, 0, buf.Length);
            }
            catch (TimeoutException)
            {
                // silence: whatever is buffered is one frame (of unknown length), or the remains of a broken one
                if (rx.Count > 0)
                {
                    ServeRtuFrame(port, slaves, [.. rx]);
                    rx.Clear();
                }
                continue;
            }
            rx.AddRange(buf.AsSpan(0, n));
            while (ModbusFrameDecoder.ExpectedRequestLength(CollectionsMarshal.AsSpan(rx)) is { } len && rx.Count >= len)
            {
                var frame = rx.GetRange(0, len).ToArray();
                rx.RemoveRange(0, len);
                ServeRtuFrame(port, slaves, frame);
            }
            if (rx.Count > 512)
                rx.Clear(); // noise
        }
    }

    /// <summary>3.5 characters of silence end a frame; at least 20 ms, since OS serial timeouts are coarse.</summary>
    private static int SilenceMs(int baud) => Math.Max(20, (int)Math.Ceiling(3.5 * 11 * 1000.0 / Math.Max(baud, 300)));

    private void ServeRtuFrame(SerialPort port, Dictionary<byte, SlaveDataStore> slaves, byte[] frame)
    {
        Traffic?.Invoke(this, new TrafficEntry(DateTime.Now, TrafficKind.Rx, frame, Protocol: FrameProtocol.Rtu));
        if (frame.Length < 4 || ModbusFrameDecoder.Crc16(frame.AsSpan(0, frame.Length - 2)) != (ushort)(frame[^2] | frame[^1] << 8))
        {
            foreach (var store in slaves.Values)
                store.Counters.CommError();
            return;
        }
        var response = ModbusSlaveEngine.Dispatch(slaves, frame[0], frame[1..^2]);
        if (response is null)
            return;
        var reply = ModbusFrameBuilder.Frame(FrameProtocol.Rtu, frame[0], response);
        port.Write(reply, 0, reply.Length);
        Traffic?.Invoke(this, new TrafficEntry(DateTime.Now, TrafficKind.Tx, reply, Protocol: FrameProtocol.Rtu));
    }

    private static void Quietly(Action a)
    {
        try { a(); } catch { /* already stopped/closed */ }
    }

    /// <summary>The listen task faults when its listener/port is closed under it; that's expected, don't leave it unobserved.</summary>
    private static void Observe(Task t) =>
        t.ContinueWith(x => _ = x.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    private static string UnitList(SimulatorSettings s) => string.Join(", ", s.Slaves.Select(x => x.UnitId));

    private void Log(TrafficKind kind, string message) =>
        Traffic?.Invoke(this, new TrafficEntry(DateTime.Now, kind, Message: message));

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
