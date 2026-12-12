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

/// <summary>How the simulator is reached. Names are saved in workspaces: don't rename them.</summary>
public enum SimTransport { Tcp, Rtu, Ascii, Udp, RtuOverTcp, RtuOverUdp }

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
    /// <summary>RS-485 direction control by RTS on serial transports.</summary>
    public RtsControl Rts { get; init; } = RtsControl.Off;
    public IReadOnlyList<SimSlave> Slaves { get; init; } = [];

    public bool IsSerial => IsSerialTransport(Transport);

    public static bool IsSerialTransport(SimTransport t) => t is SimTransport.Rtu or SimTransport.Ascii;

    /// <summary>The framing on the wire: MBAP for Modbus TCP/UDP, RTU for RTU and RTU over TCP/UDP, ASCII.</summary>
    public FrameProtocol Framing => Transport switch
    {
        SimTransport.Tcp or SimTransport.Udp => FrameProtocol.Tcp,
        SimTransport.Ascii => FrameProtocol.Ascii,
        _ => FrameProtocol.Rtu,
    };

    public string Describe() => Transport switch
    {
        SimTransport.Tcp => $"TCP {BindAddress}:{TcpPort}",
        SimTransport.Udp => $"UDP {BindAddress}:{TcpPort}",
        SimTransport.RtuOverTcp => $"RTU over TCP {BindAddress}:{TcpPort}",
        SimTransport.RtuOverUdp => $"RTU over UDP {BindAddress}:{TcpPort}",
        _ => $"{(Transport == SimTransport.Ascii ? "ASCII" : "RTU")} {PortName} {BaudRate} {DataBits}{Parity.ToString()[0]}" +
             (StopBits == StopBits.OnePointFive ? "1.5" : ((int)StopBits).ToString()) + ConnectionSettings.RtsText(Rts),
    };
}

/// <summary>
/// Serves several simulated slaves over Modbus TCP/UDP, RTU over TCP/UDP or serial RTU/ASCII, on a background task (Task.Run), like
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
            switch (s.Transport)
            {
                case SimTransport.Tcp or SimTransport.RtuOverTcp:
                    await RunTcpAsync(slaves, s, ct).ConfigureAwait(false);
                    break;
                case SimTransport.Udp or SimTransport.RtuOverUdp:
                    await RunUdpAsync(slaves, s, ct).ConfigureAwait(false);
                    break;
                default:
                    await Task.Run(() => RunSerial(slaves, s, ct), CancellationToken.None).ConfigureAwait(false);
                    break;
            }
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
                    clients.Add((client, s.Transport == SimTransport.Tcp
                        ? ServeTcpClientAsync(client, slaves, ct)
                        : ServeRtuStreamAsync(client, slaves, ct)));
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
                await AnswerAsync(FrameProtocol.Tcp, adu, slaves, async r => await stream.WriteAsync(r, ct), ct).ConfigureAwait(false);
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

    /// <summary>
    /// RTU over TCP (a transparent serial gateway): RTU frames back to back on the stream. A frame ends when its function
    /// code says it is complete, or when nothing more arrives for 50 ms (unknown functions, garbage).
    /// </summary>
    private async Task ServeRtuStreamAsync(TcpClient client, Dictionary<byte, SlaveDataStore> slaves, CancellationToken ct)
    {
        string who = client.Client.RemoteEndPoint?.ToString() ?? "master";
        Log(TrafficKind.Info, $"Master {who} connected");
        try
        {
            var stream = client.GetStream();
            var rx = new List<byte>();
            var buf = new byte[512];
            while (!ct.IsCancellationRequested)
            {
                int n;
                if (rx.Count == 0)
                {
                    n = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
                }
                else
                {
                    using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    quiet.CancelAfter(50);
                    try
                    {
                        n = await stream.ReadAsync(buf, quiet.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        await AnswerAsync(FrameProtocol.Rtu, [.. rx], slaves, async r => await stream.WriteAsync(r, ct), ct).ConfigureAwait(false);
                        rx.Clear();
                        continue;
                    }
                }
                if (n == 0)
                    break;
                rx.AddRange(buf.AsSpan(0, n));
                while (ModbusFrameDecoder.ExpectedRequestLength(CollectionsMarshal.AsSpan(rx)) is { } len && rx.Count >= len)
                {
                    var frame = rx.GetRange(0, len).ToArray();
                    rx.RemoveRange(0, len);
                    await AnswerAsync(FrameProtocol.Rtu, frame, slaves, async r => await stream.WriteAsync(r, ct), ct).ConfigureAwait(false);
                }
                if (rx.Count > 512)
                    rx.Clear();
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

    // ---------- Modbus UDP / RTU over UDP ----------

    /// <summary>One request per datagram (MBAP or RTU frame); the answer goes back to the sender.</summary>
    private async Task RunUdpAsync(Dictionary<byte, SlaveDataStore> slaves, SimulatorSettings s, CancellationToken ct)
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Parse(s.BindAddress), s.TcpPort));
        Log(TrafficKind.Info, $"Simulator listening on {s.Describe()}, unit IDs {UnitList(s)}");
        Listening?.Invoke(this, EventArgs.Empty);
        while (true)
        {
            var d = await udp.ReceiveAsync(ct).ConfigureAwait(false);
            try
            {
                await AnswerAsync(s.Framing, d.Buffer, slaves, async r => await udp.SendAsync(r, d.RemoteEndPoint, ct), ct).ConfigureAwait(false);
            }
            catch (SocketException)
            {
                // the master's port went away (ICMP unreachable): keep serving others
            }
        }
    }

    /// <summary>
    /// Checks one request frame as it came off the wire (CRC, LRC or MBAP header), runs it on the engine and sends the
    /// answer in the same framing. A frame that fails its check counts as a communication error and gets no answer.
    /// </summary>
    private async Task AnswerAsync(FrameProtocol p, byte[] wire, Dictionary<byte, SlaveDataStore> slaves,
        Func<byte[], Task> send, CancellationToken ct)
    {
        var (reply, delay) = Answer(p, wire, slaves);
        if (reply is not null)
        {
            if (delay > 0)
                await Task.Delay(delay, ct).ConfigureAwait(false);
            await send(reply).ConfigureAwait(false);
            Traffic?.Invoke(this, new TrafficEntry(DateTime.Now, TrafficKind.Tx, reply, Protocol: p));
        }
    }

    /// <summary>
    /// The reply bytes for a request frame, or null when there is no answer (bad frame, broadcast, unknown unit, a
    /// dropped request), and how long to wait before sending it (the slave's delay fault).
    /// </summary>
    private (byte[]? Reply, int DelayMs) Answer(FrameProtocol p, byte[] wire, Dictionary<byte, SlaveDataStore> slaves)
    {
        Traffic?.Invoke(this, new TrafficEntry(DateTime.Now, TrafficKind.Rx, wire, Protocol: p));
        if (!ModbusFrameDecoder.TryUnwrap(p, wire, out byte unit, out byte[] pdu, out string check, out bool problem, out ushort? tid)
            || problem || pdu.Length == 0)
        {
            if (p != FrameProtocol.Tcp)
                foreach (var each in slaves.Values)
                    each.Counters.CommError();
            else
                Log(TrafficKind.Error, $"Bad MBAP frame ({check}); ignored");
            return (null, 0);
        }
        SlaveDataStore? store = unit != 0 ? slaves.GetValueOrDefault(unit) : null;
        var faults = store is { Faults.IsActive: true } ? store.Faults : null;
        if (faults is not null && store!.DropThisRequest())
        {
            Log(TrafficKind.Info, $"[fault] unit {unit}: request dropped");
            return (null, 0);
        }
        byte[]? response;
        if (faults is not null && faults.ForcesException(pdu) && !store!.Counters.ListenOnly)
        {
            store.Counters.Message();
            response = [(byte)(pdu[0] | 0x80), faults.ExceptionCode];
            Log(TrafficKind.Info, $"[fault] unit {unit}: forced exception {faults.ExceptionCode:X2}");
        }
        else
        {
            response = ModbusSlaveEngine.Dispatch(slaves, unit, pdu);
        }
        if (response is null)
            return (null, 0);
        var frame = ModbusFrameBuilder.Frame(p, unit, response, tid ?? 1);
        if (faults is { CorruptChecksum: true })
            frame = ModbusFrameBuilder.CorruptChecksum(p, frame);
        return (ModbusFrameBuilder.ToWire(p, frame), faults?.DelayMs ?? 0);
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

    // ---------- Modbus RTU / ASCII (serial) ----------

    /// <summary>
    /// Reads requests off the serial line on this (background) thread. An RTU frame ends when its function code says
    /// it is complete, or when the line goes quiet (unknown functions, garbage); an ASCII frame runs from ':' to CRLF.
    /// Frames with a bad CRC/LRC count as communication errors and get no answer, as on a real bus.
    /// </summary>
    private void RunSerial(Dictionary<byte, SlaveDataStore> slaves, SimulatorSettings s, CancellationToken ct)
    {
        using var port = new SerialPort(s.PortName, s.BaudRate, s.Parity, s.DataBits, s.StopBits)
        {
            ReadTimeout = s.Transport == SimTransport.Ascii ? 50 : SilenceMs(s.BaudRate),
            WriteTimeout = 1000,
        };
        port.Open();
        RtsDirection.SetIdle(port, s.Rts); // listen until we answer
        var line = new SerialLine(port);
        double bitsPerChar = SerialTiming.BitsPerChar(s.DataBits, s.Parity, s.StopBits);
        void Send(byte[] reply) => RtsDirection.Send(line, s.Rts, reply, 0, reply.Length, bitsPerChar, s.BaudRate);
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
                // RTU silence: whatever is buffered is one frame (of unknown length), or the remains of a broken one.
                // ASCII frames only end at CRLF (the 1 s inter-character timeout is not enforced).
                if (rx.Count > 0 && s.Framing == FrameProtocol.Rtu)
                {
                    ServeSerialFrame(Send, FrameProtocol.Rtu, slaves, [.. rx], ct);
                    rx.Clear();
                }
                continue;
            }
            rx.AddRange(buf.AsSpan(0, n));
            while (NextSerialFrame(s.Framing, rx) is { } len)
            {
                var frame = rx.GetRange(0, len).ToArray();
                rx.RemoveRange(0, len);
                ServeSerialFrame(Send, s.Framing, slaves, frame, ct);
            }
            if (rx.Count > 1024)
                rx.Clear(); // noise
        }
    }

    /// <summary>The length of the complete frame at the start of <paramref name="rx"/>, if there is one.</summary>
    private static int? NextSerialFrame(FrameProtocol p, List<byte> rx)
    {
        if (p == FrameProtocol.Rtu)
            return ModbusFrameDecoder.ExpectedRequestLength(CollectionsMarshal.AsSpan(rx)) is { } len && rx.Count >= len ? len : null;
        // ASCII: drop anything before ':' (a new ':' also restarts a frame), then up to CRLF
        int colon = rx.LastIndexOf((byte)':');
        if (colon > 0)
        {
            int crlfBefore = rx.FindIndex(b => b == '\n');
            if (crlfBefore < 0 || crlfBefore > colon)
                rx.RemoveRange(0, colon);
        }
        else if (colon < 0)
        {
            rx.Clear();
            return null;
        }
        return ModbusFrameDecoder.ExpectedResponseLength(FrameProtocol.Ascii, CollectionsMarshal.AsSpan(rx));
    }

    /// <summary>3.5 characters of silence end a frame; at least 20 ms, since OS serial timeouts are coarse.</summary>
    private static int SilenceMs(int baud) => Math.Max(20, (int)Math.Ceiling(3.5 * 11 * 1000.0 / Math.Max(baud, 300)));

    private void ServeSerialFrame(Action<byte[]> send, FrameProtocol p, Dictionary<byte, SlaveDataStore> slaves, byte[] frame,
        CancellationToken ct)
    {
        var (reply, delay) = Answer(p, frame, slaves);
        if (reply is null)
            return;
        if (delay > 0 && ct.WaitHandle.WaitOne(delay))
            return; // stopping
        send(reply);
        Traffic?.Invoke(this, new TrafficEntry(DateTime.Now, TrafficKind.Tx, reply, Protocol: p));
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
