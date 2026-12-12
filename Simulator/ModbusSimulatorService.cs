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
using NModbus;
using NModbus.Serial;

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
/// Runs an NModbus slave network (TCP or serial RTU) serving several simulated slaves, on a background
/// task (Task.Run), like <see cref="ModbusPollingService"/>. NModbus reads/writes the <see cref="SlaveDataStore"/>s
/// on its own threads. Events are raised on background threads, except <see cref="Started"/>,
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
            var factory = new ModbusFactory(logger: new TrafficLogger(m => Log(TrafficKind.Info, m)));
            if (s.Transport == SimTransport.Tcp)
                await RunTcpAsync(factory, s, ct).ConfigureAwait(false);
            else
                await RunRtuAsync(factory, s, ct).ConfigureAwait(false);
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

    private async Task RunTcpAsync(ModbusFactory factory, SimulatorSettings s, CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.Parse(s.BindAddress), s.TcpPort);
        using var network = factory.CreateSlaveNetwork(listener);
        foreach (var slave in s.Slaves)
            network.AddSlave(new LoggingSlave(factory.CreateSlave(slave.UnitId, slave.Store), e => Traffic?.Invoke(this, e)));

        listener.Start(); // bind now so a busy port fails here, not inside ListenAsync
        Log(TrafficKind.Info, $"Simulator listening on {s.Describe()}, unit IDs {UnitList(s)}");
        Listening?.Invoke(this, EventArgs.Empty);

        // NModbus gets its own token: its cancel callback touches the network, so it must run
        // before the network is disposed (not later, from our caller's Cancel()). Stopping the listener
        // ends the pending accept; disposing the network closes the master connections.
        using var listenCts = new CancellationTokenSource();
        var listen = network.ListenAsync(listenCts.Token);
        try
        {
            await listen.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            Quietly(listenCts.Cancel);
            Quietly(listener.Stop);
            Observe(listen);
        }
    }

    private async Task RunRtuAsync(ModbusFactory factory, SimulatorSettings s, CancellationToken ct)
    {
        using var port = new SerialPort(s.PortName, s.BaudRate, s.Parity, s.DataBits, s.StopBits)
        {
            ReadTimeout = 500,
            WriteTimeout = 500,
        };
        port.Open();
        // Rx bytes collect until the slave writes its response (Write flushes them first) or the buffer is discarded.
        var stream = new TrafficStreamResource(new SerialPortAdapter(port), FrameProtocol.Rtu, e => Traffic?.Invoke(this, e));
        var transport = factory.CreateRtuTransport(stream);
        using var network = factory.CreateSlaveNetwork(transport);
        foreach (var slave in s.Slaves)
            network.AddSlave(factory.CreateSlave(slave.UnitId, slave.Store));

        Log(TrafficKind.Info, $"Simulator serving {s.Describe()}, unit IDs {UnitList(s)}");
        Listening?.Invoke(this, EventArgs.Empty);

        // The serial listen loop blocks on reads (500 ms timeout) and checks the token between frames;
        // closing the port on stop ends a pending read at once.
        using var listenCts = new CancellationTokenSource();
        var listen = Task.Run(() => network.ListenAsync(listenCts.Token), CancellationToken.None);
        try
        {
            await listen.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            Quietly(listenCts.Cancel);
            Quietly(port.Close);
            Observe(listen);
        }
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

    /// <summary>
    /// TCP connections are handled inside NModbus with no stream hook, so this decorator logs each request
    /// (Rx) and response (Tx) as a Modbus TCP ADU: MBAP header (transaction, protocol 0, length, unit) + PDU.
    /// </summary>
    private sealed class LoggingSlave(IModbusSlave inner, Action<TrafficEntry> sink) : IModbusSlave
    {
        public byte UnitId => inner.UnitId;
        public ISlaveDataStore DataStore => inner.DataStore;

        public IModbusMessage ApplyRequest(IModbusMessage request)
        {
            sink(new TrafficEntry(DateTime.Now, TrafficKind.Rx, Adu(request.TransactionId, request.SlaveAddress, request.ProtocolDataUnit)));
            var response = inner.ApplyRequest(request);
            if (response is not null)
                sink(new TrafficEntry(DateTime.Now, TrafficKind.Tx, Adu(request.TransactionId, response.SlaveAddress, response.ProtocolDataUnit)));
            return response!;
        }

        private static byte[] Adu(ushort transactionId, byte unit, byte[] pdu)
        {
            var adu = new byte[7 + pdu.Length];
            adu[0] = (byte)(transactionId >> 8);
            adu[1] = (byte)transactionId;
            int len = pdu.Length + 1;
            adu[4] = (byte)(len >> 8);
            adu[5] = (byte)len;
            adu[6] = unit;
            pdu.CopyTo(adu, 7);
            return adu;
        }
    }

    /// <summary>
    /// Forwards NModbus's own Information+ messages (e.g. master connected/closed) to the traffic log.
    /// Its "TX to Master ..." / "RX from ..." lines repeat the frames already logged, so they're dropped.
    /// </summary>
    private sealed class TrafficLogger(Action<string> sink) : IModbusLogger
    {
        public bool ShouldLog(LoggingLevel level) => level >= LoggingLevel.Information;

        public void Log(LoggingLevel level, string message)
        {
            if (ShouldLog(level) && !message.StartsWith("TX ", StringComparison.Ordinal) && !message.StartsWith("RX ", StringComparison.Ordinal))
                sink(message);
        }
    }
}
