using System.IO;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.Ports;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Gekpull.Models;
using NModbus;
using NModbus.Serial;

namespace Gekpull.Services;

/// <summary>
/// Outcome of <see cref="ModbusConnection.ExchangePdu"/>: the response PDU (function code first; an exception
/// response is turned into <see cref="Error"/>), or the error.
/// </summary>
public sealed record PduExchangeResult(byte[]? Response, TimeSpan Elapsed, string? Error)
{
    public bool Ok => Error is null && Response is not null;
}

/// <summary>Outcome of a raw request sent with <see cref="ModbusConnection.ExchangeRaw"/>.</summary>
public sealed record RawExchangeResult(byte[] Sent, byte[]? Response, TimeSpan Elapsed, string? Error)
{
    public bool Ok => Error is null && Response is { Length: > 0 };
}

/// <summary>
/// One open master connection, independent of any view model: the transport (serial, TCP or UDP) wrapped in a
/// <see cref="TrafficStreamResource"/> for raw frame capture, plus an NModbus master with the matching framing
/// (RTU, ASCII or TCP/MBAP). Not thread-safe: use it from a single thread (the polling loop).
/// </summary>
public sealed class ModbusConnection : IDisposable
{
    private readonly TrafficStreamResource _stream;
    private readonly IModbusMaster _master;
    private readonly Action<TrafficEntry> _sink;

    private ModbusConnection(ConnectionSettings settings, TrafficStreamResource stream, IModbusMaster master, Action<TrafficEntry> sink)
    {
        Settings = settings;
        _stream = stream;
        _master = master;
        _sink = sink;
    }

    public ConnectionSettings Settings { get; }
    public FrameProtocol Framing => Settings.Framing;

    /// <summary>True when a TCP connection was closed or reset; the owner should reopen it.</summary>
    public bool IsBroken => _stream.Inner is TcpStreamResource { IsBroken: true };

    /// <summary>
    /// Opens the transport. Serial ports open synchronously; TCP connects with a timeout of max(timeoutMs, 3 s).
    /// Every raw frame is passed to <paramref name="sink"/> on the calling thread.
    /// </summary>
    public static async Task<ModbusConnection> OpenAsync(ConnectionSettings s, int timeoutMs, Action<TrafficEntry> sink, CancellationToken ct)
    {
        NModbus.IO.IStreamResource raw;
        switch (s.Kind)
        {
            case ConnectionKind.RtuSerial or ConnectionKind.AsciiSerial:
            {
                if (string.IsNullOrWhiteSpace(s.PortName))
                    throw new ArgumentException("No serial port selected.");
                var port = new SerialPort(s.PortName, s.BaudRate, s.Parity, s.DataBits, s.StopBits);
                try
                {
                    port.Open();
                    raw = s.Rts == RtsControl.Off ? new SerialPortAdapter(port) : new RtsSerialResource(port, s.Rts);
                }
                catch
                {
                    port.Dispose();
                    throw;
                }
                break;
            }
            case ConnectionKind.Tcp or ConnectionKind.RtuOverTcp:
            {
                if (string.IsNullOrWhiteSpace(s.Host))
                    throw new ArgumentException("No host given.");
                var client = new TcpClient { NoDelay = true };
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(Math.Max(timeoutMs, 3000));
                try
                {
                    await client.ConnectAsync(s.Host, s.TcpPort, connectCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    client.Dispose();
                    throw new TimeoutException($"Connecting to {s.Host}:{s.TcpPort} timed out.");
                }
                catch
                {
                    client.Dispose();
                    throw;
                }
                raw = new TcpStreamResource(client);
                break;
            }
            case ConnectionKind.Udp or ConnectionKind.RtuOverUdp:
            {
                if (string.IsNullOrWhiteSpace(s.Host))
                    throw new ArgumentException("No host given.");
                var udp = new UdpClient();
                try
                {
                    udp.Connect(s.Host, s.TcpPort);
                }
                catch
                {
                    udp.Dispose();
                    throw;
                }
                raw = new UdpStreamResource(udp);
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(s), s.Kind, "Unknown connection kind");
        }

        var stream = new TrafficStreamResource(raw, s.Framing, sink);
        var factory = new ModbusFactory();
        IModbusMaster master = s.Framing switch
        {
            FrameProtocol.Ascii => factory.CreateAsciiMaster(stream),
            FrameProtocol.Tcp => factory.CreateIpMaster(stream),
            _ => factory.CreateRtuMaster(stream),
        };
        master.Transport.ReadTimeout = timeoutMs;
        master.Transport.WriteTimeout = timeoutMs;
        master.Transport.Retries = 0; // the next poll is the retry
        // NModbus retries "slave busy" (exception 06) forever unless told to count it as a retry: a device that stays
        // busy would hang the loop. With 0 retries the exception is reported like any other.
        master.Transport.SlaveBusyUsesRetryCount = true;
        return new ModbusConnection(s, stream, master, sink);
    }

    /// <summary>Reads Count values with the given function. Coils/inputs come back as 0 or 1 per address.</summary>
    public async Task<ushort[]> ReadAsync(PollFunction function, byte slave, ushort start, ushort count)
    {
        switch (function)
        {
            case PollFunction.Coils:
                return ToWords(await _master.ReadCoilsAsync(slave, start, count).ConfigureAwait(false));
            case PollFunction.DiscreteInputs:
                return ToWords(await _master.ReadInputsAsync(slave, start, count).ConfigureAwait(false));
            case PollFunction.InputRegisters:
                return await _master.ReadInputRegistersAsync(slave, start, count).ConfigureAwait(false);
            default:
                return await _master.ReadHoldingRegistersAsync(slave, start, count).ConfigureAwait(false);
        }

        static ushort[] ToWords(bool[] bits) => bits.Select(b => b ? (ushort)1 : (ushort)0).ToArray();
    }

    /// <summary>Writes registers or coils with FC05/06/15/16 (see <see cref="WriteRequest.FunctionCode"/>).</summary>
    public Task WriteAsync(WriteRequest w) => w.FunctionCode switch
    {
        5 => _master.WriteSingleCoilAsync(w.SlaveId, w.Address, w.Values[0] != 0),
        15 => _master.WriteMultipleCoilsAsync(w.SlaveId, w.Address, w.Values.Select(v => v != 0).ToArray()),
        6 => _master.WriteSingleRegisterAsync(w.SlaveId, w.Address, w.Values[0]),
        _ => _master.WriteMultipleRegistersAsync(w.SlaveId, w.Address, w.Values),
    };

    /// <summary>
    /// Reads one value from <paramref name="slave"/> with a short timeout, to see whether anything answers there
    /// (bus scan). The connection's normal timeout is restored afterwards.
    /// </summary>
    public async Task<ProbeResult> ProbeAsync(byte slave, PollFunction function, ushort address, int timeoutMs)
    {
        int normal = _master.Transport.ReadTimeout;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            _master.Transport.ReadTimeout = timeoutMs;
            var values = await ReadAsync(function, slave, address, 1).ConfigureAwait(false);
            return new ProbeResult(slave, ProbeOutcome.Response, $"value {values[0]} (0x{values[0]:X4}) at {address}", sw.Elapsed, values);
        }
        catch (SlaveException ex)
        {
            return new ProbeResult(slave, ProbeOutcome.Exception, ModbusFrameDecoder.ErrorText(ex), sw.Elapsed);
        }
        catch (TimeoutException)
        {
            return new ProbeResult(slave, ProbeOutcome.Timeout, "no response", sw.Elapsed);
        }
        catch (IOException) when (IsBroken)
        {
            throw; // the connection dropped: not an answer from this ID (the loop reconnects)
        }
        catch (Exception ex) when (ex is IOException or FormatException or InvalidOperationException)
        {
            // a reply with a bad CRC, a reply from another ID, or a collision of several devices
            return new ProbeResult(slave, ProbeOutcome.Garbled, ModbusFrameDecoder.ErrorText(ex), sw.Elapsed);
        }
        finally
        {
            Flush();
            try { _master.Transport.ReadTimeout = normal; } catch (Exception e) when (e is ObjectDisposedException or InvalidOperationException or IOException or SocketException) { }
        }
    }

    /// <summary>Emit the collected Rx bytes as one Traffic entry.</summary>
    public void Flush() => _stream.Flush();

    /// <summary>Logs pending Rx bytes, then drops whatever is still buffered (after errors, so late bytes don't spoil the next request).</summary>
    public void DiscardInBuffer()
    {
        try
        {
            _stream.DiscardInBuffer();
        }
        catch (Exception ex) when (ex is System.IO.IOException or InvalidOperationException or SocketException)
        {
        }
    }

    /// <summary>
    /// Sends <paramref name="wire"/> exactly as given (no checksum added, for error injection) and reads the reply:
    /// until a complete frame for this connection's framing has arrived, or the line goes quiet after some bytes,
    /// or <paramref name="timeoutMs"/> passes with no bytes. Tx/Rx are logged to Traffic like any other frame.
    /// </summary>
    public RawExchangeResult ExchangeRaw(byte[] wire, int timeoutMs, string label = "Send Packet")
    {
        DiscardInBuffer();
        var sw = Stopwatch.StartNew();
        _stream.Write(wire, 0, wire.Length);

        var rx = new List<byte>();
        var buf = new byte[512];
        int oldTimeout = _stream.ReadTimeout;
        int gapMs = Settings.IsSerial ? 50 : 150; // silence after the first bytes = end of an unknown frame
        string? error = null;
        try
        {
            while (true)
            {
                int remaining = timeoutMs - (int)sw.ElapsedMilliseconds;
                if (rx.Count == 0 && remaining <= 0)
                    break;
                _stream.ReadTimeout = rx.Count == 0 ? Math.Max(1, remaining) : gapMs;
                int n;
                try
                {
                    n = _stream.Read(buf, 0, buf.Length);
                }
                catch (TimeoutException)
                {
                    break;
                }
                if (n == 0)
                    break;
                rx.AddRange(buf.AsSpan(0, n));
                if (ModbusFrameDecoder.ExpectedResponseLength(Framing, CollectionsMarshal.AsSpan(rx)) is { } len && rx.Count >= len)
                    break;
            }
        }
        catch (Exception ex) when (ex is System.IO.IOException or InvalidOperationException or SocketException)
        {
            error = ex.Message;
        }
        finally
        {
            try { _stream.ReadTimeout = oldTimeout; } catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { }
        }
        sw.Stop();
        _stream.Flush();

        if (error is null && rx.Count == 0)
            error = $"Timeout: no response within {timeoutMs} ms";
        if (error is not null)
            _sink(new TrafficEntry(DateTime.Now, TrafficKind.Error, Message: $"{label}: {error}"));
        return new RawExchangeResult(wire, rx.Count > 0 ? [.. rx] : null, sw.Elapsed, error);
    }

    private ushort _transactionId;

    /// <summary>
    /// Sends one request PDU to <paramref name="slave"/> in this connection's framing and returns the response PDU
    /// after checking its CRC/LRC/MBAP, slave and function code. For functions NModbus doesn't support
    /// (FC08, FC11, FC17, FC22, FC43…). With <paramref name="noResponse"/>, success is the silence after sending.
    /// </summary>
    public PduExchangeResult ExchangePdu(byte slave, byte[] pdu, int timeoutMs, bool noResponse = false)
    {
        var frame = ModbusFrameBuilder.Frame(Framing, slave, pdu, ++_transactionId);
        string label = $"FC{pdu[0]:D2}";
        var raw = ExchangeRaw(ModbusFrameBuilder.ToWire(Framing, frame), noResponse ? Math.Min(timeoutMs, 300) : timeoutMs, label);
        if (noResponse)
            return raw.Response is null
                ? new PduExchangeResult([], raw.Elapsed, null)
                : new PduExchangeResult(null, raw.Elapsed, "The device answered, but this request expects no response.");
        if (raw.Response is not { } rx)
            return new PduExchangeResult(null, raw.Elapsed, raw.Error ?? "No response");
        if (!ModbusFrameDecoder.TryUnwrap(Framing, rx, out byte from, out byte[] reply, out string check, out bool bad, out ushort? tid) || bad)
            return new PduExchangeResult(null, raw.Elapsed, $"Bad response: {check}");
        if (from != slave)
            return new PduExchangeResult(null, raw.Elapsed, $"Response from slave {from}, not {slave}");
        if (Framing == FrameProtocol.Tcp && tid != _transactionId)
            return new PduExchangeResult(null, raw.Elapsed, $"Response has transaction ID {tid}, expected {_transactionId}");
        if (reply.Length == 0 || (reply[0] & 0x7F) != pdu[0])
            return new PduExchangeResult(null, raw.Elapsed, $"Response is for FC{(reply.Length > 0 ? reply[0] & 0x7F : 0):D2}, not FC{pdu[0]:D2}");
        if ((reply[0] & 0x80) != 0)
        {
            byte code = reply.Length > 1 ? reply[1] : (byte)0;
            return new PduExchangeResult(null, raw.Elapsed, $"Slave exception {code}: {ModbusFrameDecoder.ExceptionName(code)}");
        }
        return new PduExchangeResult(reply, raw.Elapsed, null);
    }

    public void Dispose()
    {
        _master.Dispose(); // disposes the transport and normally the stream resource too
        _stream.Dispose(); // in case it didn't; disposing twice is harmless for ports and sockets
    }
}
