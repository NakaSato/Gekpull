using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using NModbus.IO;

namespace Gekpull.Services;

/// <summary>
/// IStreamResource over a connected TcpClient. Used for Modbus TCP (MBAP) and RTU over TCP alike:
/// the framing is decided by the NModbus transport on top. Read timeouts surface as TimeoutException
/// (like SerialPort), and a closed or reset connection sets <see cref="IsBroken"/>.
/// </summary>
internal sealed class TcpStreamResource(TcpClient client) : IStreamResource
{
    private readonly NetworkStream _stream = client.GetStream();

    public bool IsBroken { get; private set; }

    public int InfiniteTimeout => Timeout.Infinite;
    // On a socket the peer has closed, setting a timeout throws (EINVAL on macOS): that means the connection is gone.
    public int ReadTimeout { get => _stream.ReadTimeout; set => SetTimeout(() => _stream.ReadTimeout = value); }
    public int WriteTimeout { get => _stream.WriteTimeout; set => SetTimeout(() => _stream.WriteTimeout = value); }

    private void SetTimeout(Action set)
    {
        try
        {
            set();
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
        {
            IsBroken = true;
        }
    }

    public void DiscardInBuffer()
    {
        var buf = new byte[256];
        try
        {
            while (client.Available > 0)
                if (_stream.Read(buf, 0, Math.Min(buf.Length, client.Available)) == 0)
                    break;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            IsBroken = true;
        }
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        int n;
        try
        {
            n = _stream.Read(buffer, offset, count);
        }
        catch (IOException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.TimedOut or SocketError.WouldBlock })
        {
            throw new TimeoutException("The read timed out.", ex);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            IsBroken = true;
            throw new IOException($"Connection lost: {ex.Message}", ex);
        }
        if (n == 0)
        {
            IsBroken = true;
            throw new IOException("Connection closed by the remote host.");
        }
        return n;
    }

    public void Write(byte[] buffer, int offset, int count)
    {
        try
        {
            _stream.Write(buffer, offset, count);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            IsBroken = true;
            throw new IOException($"Connection lost: {ex.Message}", ex);
        }
    }

    public void Dispose()
    {
        _stream.Dispose();
        client.Dispose();
    }
}

/// <summary>
/// IStreamResource over a connected UdpClient (Modbus UDP and RTU over UDP). Each Write is one datagram; Read serves the bytes of
/// received datagrams in order, so NModbus can read a frame in several small calls.
/// </summary>
internal sealed class UdpStreamResource(UdpClient client) : IStreamResource
{
    private byte[] _buffer = [];
    private int _pos;

    public int InfiniteTimeout => Timeout.Infinite;
    public int ReadTimeout { get => client.Client.ReceiveTimeout; set => client.Client.ReceiveTimeout = value <= 0 ? 0 : value; }
    public int WriteTimeout { get => client.Client.SendTimeout; set => client.Client.SendTimeout = value <= 0 ? 0 : value; }

    public void DiscardInBuffer()
    {
        _buffer = [];
        _pos = 0;
        IPEndPoint? ep = null;
        while (client.Available > 0)
            client.Receive(ref ep);
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        if (_pos >= _buffer.Length)
        {
            IPEndPoint? ep = null;
            try
            {
                _buffer = client.Receive(ref ep);
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.TimedOut or SocketError.WouldBlock)
            {
                throw new TimeoutException("The read timed out.", ex);
            }
            catch (SocketException ex)
            {
                // e.g. ICMP port unreachable: report it, the next datagram may still arrive.
                throw new IOException(ex.Message, ex);
            }
            _pos = 0;
        }
        int n = Math.Min(count, _buffer.Length - _pos);
        Array.Copy(_buffer, _pos, buffer, offset, n);
        _pos += n;
        return n;
    }

    public void Write(byte[] buffer, int offset, int count) => client.Send(buffer.AsSpan(offset, count));

    public void Dispose() => client.Dispose();
}
